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
    private readonly IMasterRepository _masters;
    private readonly ISlipNumberAllocator _slipNumbers;
    private readonly ISiteRulesProvider _rules;
    private readonly IAuditLog _audit;
    private readonly ISyncOutbox _outbox;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IClock _clock;

    public WeighmentService(
        ISessionContext session,
        IWeighmentRepository repository,
        IMasterRepository masters,
        ISlipNumberAllocator slipNumbers,
        ISiteRulesProvider rules,
        IAuditLog audit,
        ISyncOutbox outbox,
        IUnitOfWork unitOfWork,
        IClock clock)
    {
        _session = session;
        _repository = repository;
        _masters = masters;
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

        var site = await _rules.GetAsync(_session.ClientId, _session.SiteId, cancellationToken).ConfigureAwait(false);
        var rules = site.Rules;
        if (rules.Method != WeighmentMethod.TwoPass)
        {
            throw new DomainException("rules.method", "This site weighs in a single pass using the vehicle's stored tare.");
        }

        rules.EnsureDirectionAllowed(command.Direction);
        var sequence = rules.ResolveSequence(command.Sequence);
        rules.EnsureRequiredFields(command.PartyId, command.DriverName, command.DriverMobile, command.Remarks, command.VehicleId, command.SourceId, command.DestinationId);

        var now = _clock.UtcNow;
        var reading = ToReading(command.FirstWeight, now);
        rules.EnsureReadingAcceptable(reading);
        var registered = await EnsureMastersUsableAsync(command.Direction, command.MaterialId, command.PartyId, command.VehicleId, command.SourceId, command.DestinationId, cancellationToken).ConfigureAwait(false);

        // A registered vehicle's number comes from the master, never from free text.
        var vehicle = registered?.Number ?? VehicleNumber.Parse(command.VehicleNumber);

        if (rules.DuplicateVehicleRule == Domain.Configuration.DuplicateVehicleRule.BlockWhileOpen
            && await _repository.HasOpenWeighmentAsync(_session.ClientId, _session.SiteId, vehicle, cancellationToken).ConfigureAwait(false))
        {
            throw new DomainException("weighment.vehicle_open", $"Vehicle {vehicle} already has an open weighment at this site. Complete or cancel it first.");
        }

        var slipNumber = await _slipNumbers
            .AllocateAsync(_session.SiteId, site.LocalDate(now), cancellationToken)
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
                command.DriverName ?? registered?.DriverName,
                command.DriverMobile ?? registered?.DriverMobile,
                command.Remarks,
                reading)
            {
                VehicleId = registered?.Id,
                SourceId = command.SourceId,
                DestinationId = command.DestinationId,
                Method = WeighmentMethod.TwoPass,
            });

        _repository.Add(transaction);
        Record(AuditAction.WeighmentCreated, transaction, previous: null, reason: null, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return WeighmentSummary.From(transaction);
    }

    /// <summary>
    /// Single-pass weighing: gross from the bridge (or manual), tare from the vehicle master
    /// (or an authorised override). Creates a completed weighment in one step.
    /// </summary>
    public async Task<WeighmentSummary> RecordSinglePassAsync(SinglePassCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        Require(Permission.CreateWeighment);
        RequireCapturePermission(command.Gross.Mode);

        var site = await _rules.GetAsync(_session.ClientId, _session.SiteId, cancellationToken).ConfigureAwait(false);
        var rules = site.Rules;
        if (rules.Method != WeighmentMethod.SinglePassStoredTare)
        {
            throw new DomainException("rules.method", "This site weighs vehicles twice (first and second weight).");
        }

        rules.EnsureDirectionAllowed(command.Direction);
        rules.EnsureRequiredFields(command.PartyId, command.DriverName, command.DriverMobile, command.Remarks, command.VehicleId, command.SourceId, command.DestinationId);

        var now = _clock.UtcNow;
        var gross = ToReading(command.Gross, now);
        rules.EnsureReadingAcceptable(gross);
        var vehicle = await EnsureMastersUsableAsync(command.Direction, command.MaterialId, command.PartyId, command.VehicleId, command.SourceId, command.DestinationId, cancellationToken).ConfigureAwait(false)
            ?? throw new DomainException("weighment.vehicle_required", "Select a registered vehicle.");

        WeightReading tare;
        if (command.TareOverrideKg is { } overrideKg)
        {
            if (!rules.AllowTareOverride)
            {
                throw new DomainException("rules.tare_override", "Overriding the stored tare is not allowed at this site.");
            }

            Require(Permission.EnterManualWeight);
            tare = new WeightReading(Weight.FromKilograms(overrideKg), now, WeightCaptureMode.Manual, _session.UserId, WasStable: false);
        }
        else
        {
            var type = await _masters.FindVehicleTypeAsync(_session.ClientId, vehicle.VehicleTypeId, cancellationToken).ConfigureAwait(false);
            var stored = vehicle.EffectiveTare(type)
                ?? throw new DomainException("weighment.no_stored_tare", $"Vehicle {vehicle.Number} has no tare weight. Record it in Vehicles (or on its vehicle type) before weighing.");
            tare = new WeightReading(stored, vehicle.TareRecordedAtUtc ?? vehicle.UpdatedAtUtc, WeightCaptureMode.StoredTare, _session.UserId, WasStable: false);
        }

        var slipNumber = await _slipNumbers.AllocateAsync(_session.SiteId, site.LocalDate(now), cancellationToken).ConfigureAwait(false);
        var transaction = WeighmentTransaction.Start(
            Entity.NewId(),
            new WeighmentStart(
                _session.ClientId,
                _session.SiteId,
                _session.InstallationId,
                slipNumber,
                command.Direction,
                WeighmentSequence.GrossFirst,
                vehicle.Number,
                command.MaterialId,
                command.PartyId,
                command.DriverName ?? vehicle.DriverName,
                command.DriverMobile ?? vehicle.DriverMobile,
                command.Remarks,
                gross)
            {
                VehicleId = vehicle.Id,
                SourceId = command.SourceId,
                DestinationId = command.DestinationId,
                Method = WeighmentMethod.SinglePassStoredTare,
            });
        transaction.CaptureSecondReading(tare);

        _repository.Add(transaction);
        Record(AuditAction.WeighmentCompleted, transaction, previous: null, reason: command.TareOverrideKg is null ? "Single pass, stored tare" : "Single pass, tare overridden", now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return WeighmentSummary.From(transaction);
    }

    public async Task<WeighmentSummary> CompleteAsync(CompleteWeighmentCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        RequireCapturePermission(command.SecondWeight.Mode);

        var transaction = await LoadAsync(command.TransactionId, command.ExpectedRevision, cancellationToken).ConfigureAwait(false);
        var site = await _rules.GetAsync(_session.ClientId, _session.SiteId, cancellationToken).ConfigureAwait(false);

        var now = _clock.UtcNow;

        // If the PC clock was set back after the first weight was taken (or the first weight came from a
        // machine whose clock ran ahead), "now" is earlier than the first reading and the domain would
        // refuse the second weight, leaving the vehicle stuck in Pending. Never stamp the second reading
        // before the first; the audit entry below still records the real clock time.
        var capturedAt = now < transaction.FirstReading.CapturedAtUtc ? transaction.FirstReading.CapturedAtUtc : now;
        var reading = ToReading(command.SecondWeight, capturedAt);
        site.Rules.EnsureReadingAcceptable(reading);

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

    /// <summary>Validates every referenced master; returns the registered vehicle if one was given.</summary>
    private async Task<Domain.Masters.Vehicle?> EnsureMastersUsableAsync(
        WeighmentDirection direction,
        Guid materialId,
        Guid? partyId,
        Guid? vehicleId,
        Guid? sourceId,
        Guid? destinationId,
        CancellationToken cancellationToken)
    {
        var material = await _masters.FindMaterialAsync(_session.ClientId, materialId, cancellationToken).ConfigureAwait(false);
        if (material is null || !material.IsAvailableAt(_session.SiteId))
        {
            throw new DomainException("weighment.material_unavailable", "The selected material is not available at this site.");
        }

        if (partyId is { } pid)
        {
            var party = await _masters.FindPartyAsync(_session.ClientId, pid, cancellationToken).ConfigureAwait(false);
            if (party is null || !party.IsAvailableAt(_session.SiteId))
            {
                throw new DomainException("weighment.party_unavailable", "The selected supplier/customer is not available at this site.");
            }

            if (!party.CanBeUsedFor(direction))
            {
                var needed = direction == WeighmentDirection.Inward ? "a supplier" : "a customer";
                throw new DomainException("weighment.party_role", $"{party.Name} is not registered as {needed}.");
            }
        }

        if (sourceId is { } sid
            && (await _masters.FindSourceAsync(_session.ClientId, sid, cancellationToken).ConfigureAwait(false))?.IsAvailableAt(_session.SiteId) != true)
        {
            throw new DomainException("weighment.source_unavailable", "The selected source is not available at this site.");
        }

        if (destinationId is { } did
            && (await _masters.FindDestinationAsync(_session.ClientId, did, cancellationToken).ConfigureAwait(false))?.IsAvailableAt(_session.SiteId) != true)
        {
            throw new DomainException("weighment.destination_unavailable", "The selected destination is not available at this site.");
        }

        if (vehicleId is not { } vid)
        {
            return null;
        }

        var vehicle = await _masters.FindVehicleAsync(_session.ClientId, vid, cancellationToken).ConfigureAwait(false);
        if (vehicle is null || !vehicle.IsAvailableAt(_session.SiteId))
        {
            throw new DomainException("weighment.vehicle_unavailable", "The selected vehicle is not active at this site.");
        }

        return vehicle;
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
