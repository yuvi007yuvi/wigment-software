using System.Text.Json;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Application.Weighing;

/// <summary>
/// Weighment use cases. Each operation validates permissions and site rules, changes the
/// aggregate, and records the audit entry and sync outbox item in the same local commit,
/// so a weighment never depends on cloud availability and is never lost from the sync queue.
/// </summary>
public sealed class WeighmentService
{
    public const string EntityType = "weighment_transaction";

    private static readonly JsonSerializerOptions SnapshotJson = new() { WriteIndented = false };

    private readonly ISessionContext _session;
    private readonly IWeighmentRepository _repository;
    private readonly ISlipNumberAllocator _slipNumbers;
    private readonly ISiteRulesProvider _rules;
    private readonly IAuditLog _audit;
    private readonly ISyncOutbox _outbox;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IClock _clock;

    public WeighmentService(
        ISessionContext session,
        IWeighmentRepository repository,
        ISlipNumberAllocator slipNumbers,
        ISiteRulesProvider rules,
        IAuditLog audit,
        ISyncOutbox outbox,
        IUnitOfWork unitOfWork,
        IClock clock)
    {
        _session = session;
        _repository = repository;
        _slipNumbers = slipNumbers;
        _rules = rules;
        _audit = audit;
        _outbox = outbox;
        _unitOfWork = unitOfWork;
        _clock = clock;
    }

    public async Task<WeighmentSummary> StartAsync(StartWeighmentCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        Require(Permission.CreateWeighment);
        RequireCapturePermission(command.FirstWeight.Mode);

        var rules = await _rules.GetWeighmentRulesAsync(_session.ClientId, _session.SiteId, cancellationToken).ConfigureAwait(false);
        rules.EnsureDirectionAllowed(command.Direction);
        var sequence = rules.ResolveSequence(command.Sequence);
        rules.EnsureRequiredFields(command.PartyId, command.DriverName, command.DriverMobile, command.Remarks);

        var vehicle = VehicleNumber.Parse(command.VehicleNumber);
        var now = _clock.UtcNow;
        var reading = ToReading(command.FirstWeight, now);
        rules.EnsureReadingAcceptable(reading);

        if (rules.DuplicateVehicleRule == Domain.Configuration.DuplicateVehicleRule.BlockWhileOpen
            && await _repository.HasOpenWeighmentAsync(_session.ClientId, _session.SiteId, vehicle, cancellationToken).ConfigureAwait(false))
        {
            throw new DomainException("weighment.vehicle_open", $"Vehicle {vehicle} already has an open weighment at this site. Complete or cancel it first.");
        }

        var slipNumber = await _slipNumbers
            .AllocateAsync(_session.SiteId, _rules.ToSiteLocalDate(_session.SiteId, now), cancellationToken)
            .ConfigureAwait(false);

        var transaction = WeighmentTransaction.Start(
            Entity.NewId(),
            new WeighmentStart(
                _session.ClientId,
                _session.SiteId,
                _session.InstallationId,
                slipNumber,
                command.Direction,
                sequence,
                vehicle,
                command.MaterialId,
                command.PartyId,
                command.DriverName,
                command.DriverMobile,
                command.Remarks,
                reading));

        _repository.Add(transaction);
        Record(AuditAction.WeighmentCreated, transaction, previous: null, reason: null, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return WeighmentSummary.From(transaction);
    }

    public async Task<WeighmentSummary> CompleteAsync(CompleteWeighmentCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        RequireCapturePermission(command.SecondWeight.Mode);

        var transaction = await LoadAsync(command.TransactionId, command.ExpectedRevision, cancellationToken).ConfigureAwait(false);
        var rules = await _rules.GetWeighmentRulesAsync(_session.ClientId, _session.SiteId, cancellationToken).ConfigureAwait(false);

        var now = _clock.UtcNow;
        var reading = ToReading(command.SecondWeight, now);
        rules.EnsureReadingAcceptable(reading);

        var previous = Snapshot(transaction);
        transaction.CaptureSecondReading(reading);

        Record(AuditAction.WeighmentCompleted, transaction, previous, reason: null, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return WeighmentSummary.From(transaction);
    }

    public async Task<WeighmentSummary> CancelAsync(CancelWeighmentCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        Require(Permission.CancelTransaction);

        var transaction = await LoadAsync(command.TransactionId, command.ExpectedRevision, cancellationToken).ConfigureAwait(false);
        var now = _clock.UtcNow;
        var previous = Snapshot(transaction);
        transaction.Cancel(_session.UserId, command.Reason, now);

        Record(AuditAction.WeighmentCancelled, transaction, previous, command.Reason, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return WeighmentSummary.From(transaction);
    }

    private async Task<WeighmentTransaction> LoadAsync(Guid id, int expectedRevision, CancellationToken cancellationToken)
    {
        var transaction = await _repository.FindAsync(_session.ClientId, _session.SiteId, id, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("Weighment", id);

        if (transaction.Revision != expectedRevision)
        {
            throw new ConcurrencyException("Weighment", id, expectedRevision, transaction.Revision);
        }

        return transaction;
    }

    private WeightReading ToReading(CapturedWeight captured, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(captured);

        // Manual entries are never treated as indicator-stable readings.
        var stable = captured.Mode == WeightCaptureMode.Automatic && captured.WasStable;
        return new WeightReading(Weight.FromKilograms(captured.Kilograms), now, captured.Mode, _session.UserId, stable);
    }

    private void RequireCapturePermission(WeightCaptureMode mode) =>
        Require(mode == WeightCaptureMode.Manual ? Permission.EnterManualWeight : Permission.CaptureAutomaticWeight);

    private void Require(Permission permission)
    {
        if (!_session.Permissions.Contains(permission))
        {
            throw new AccessDeniedException(permission);
        }
    }

    private void Record(AuditAction action, WeighmentTransaction transaction, string? previous, string? reason, DateTimeOffset now)
    {
        _audit.Add(new AuditEntry(
            Entity.NewId(),
            transaction.ClientId,
            transaction.SiteId,
            _session.UserId,
            now,
            action,
            EntityType,
            transaction.Id,
            previous,
            Snapshot(transaction),
            reason));

        _outbox.Enqueue(new SyncOutboxItem(
            Entity.NewId(),
            transaction.ClientId,
            EntityType,
            transaction.Id,
            transaction.Revision,
            SyncOperation.Upsert,
            now));
    }

    private static string Snapshot(WeighmentTransaction t) =>
        JsonSerializer.Serialize(WeighmentSummary.From(t), SnapshotJson);
}
