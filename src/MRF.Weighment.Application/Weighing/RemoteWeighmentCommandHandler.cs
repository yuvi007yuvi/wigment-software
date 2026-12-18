using System.Globalization;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Application.Weighing;

/// <summary>
/// A change to one slip, ordered by an authorised client user on the web portal.
/// </summary>
/// <param name="CommandId">The request id; it is written into the audit entry so a request is never applied twice.</param>
/// <param name="Kind"><see cref="RemoteWeighmentCommandHandler.EditKind"/> or <see cref="RemoteWeighmentCommandHandler.DeleteKind"/>.</param>
/// <param name="WeighmentId">The slip.</param>
/// <param name="ExpectedRevision">The revision the web user was looking at. A different revision on the PC refuses the change.</param>
/// <param name="Reason">Why (required).</param>
/// <param name="RequestedBy">The portal username, kept in the audit trail.</param>
/// <param name="Changes">
/// For an edit, the fields to change: vehicleNumber, materialId, partyId, sourceId, destinationId, driverName,
/// driverMobile, remarks, grossKg, tareKg. A field that is present with a null value is cleared (where it may be).
/// </param>
public sealed record RemoteWeighmentCommand(
    Guid CommandId,
    string Kind,
    Guid WeighmentId,
    int ExpectedRevision,
    string Reason,
    string RequestedBy,
    IReadOnlyDictionary<string, string?> Changes);

/// <summary>
/// Applies slip corrections and removals that arrive through cloud sync. The PC stays the owner of the data:
/// the change is validated here with the PC's own rules, audited (with the web user and the reason), and the
/// new version goes back to the cloud through the normal outbox. There is no signed-in person on the PC, so
/// the audit entry is made as the cloud sync service.
/// </summary>
/// <remarks>
/// Deleting is the one deliberate exception to "weighments are never deleted". It only happens for a request
/// from a portal user the Super Admin or Client Admin gave the Full access role. The slip and its print
/// records are removed; the audit entry, which holds the whole slip as it was, stays.
/// </remarks>
public sealed class RemoteWeighmentCommandHandler
{
    public const string EditKind = "edit_weighment";
    public const string DeleteKind = "delete_weighment";

    private static readonly HashSet<string> EditableFields = new(StringComparer.Ordinal)
    {
        "vehicleNumber", "materialId", "partyId", "sourceId", "destinationId", "driverName", "driverMobile", "remarks", "grossKg", "tareKg",
    };

    private readonly IWeighmentRepository _weighments;
    private readonly IMasterRepository _masters;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IAuditLog _audit;
    private readonly ISyncOutbox _outbox;
    private readonly IClock _clock;

    public RemoteWeighmentCommandHandler(
        IWeighmentRepository weighments,
        IMasterRepository masters,
        IUnitOfWork unitOfWork,
        IAuditLog audit,
        ISyncOutbox outbox,
        IClock clock)
    {
        _weighments = weighments;
        _masters = masters;
        _unitOfWork = unitOfWork;
        _audit = audit;
        _outbox = outbox;
        _clock = clock;
    }

    /// <summary>The start of the audit reason of a request; the sync engine looks for it to avoid applying a request twice.</summary>
    public static string ReasonFor(Guid commandId) => RemoteUserCommandHandler.ReasonFor(commandId);

    /// <summary>Returns a short result for the web user. Throws <see cref="DomainException"/> with a message when the request cannot be applied.</summary>
    public async Task<string> ApplyAsync(Guid clientId, Guid siteId, Guid installationId, RemoteWeighmentCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Kind is not (EditKind or DeleteKind))
        {
            throw new DomainException("remote.unknown_kind", string.Create(CultureInfo.InvariantCulture, $"Unknown request type '{command.Kind}'."));
        }

        if (string.IsNullOrWhiteSpace(command.Reason))
        {
            throw new DomainException("remote.reason_required", "A reason is required.");
        }

        var transaction = await _weighments.FindAsync(clientId, siteId, command.WeighmentId, cancellationToken).ConfigureAwait(false)
            ?? throw new DomainException("remote.slip_not_found", "That slip is not on this PC any more.");
        if (transaction.Revision != command.ExpectedRevision)
        {
            throw new DomainException(
                "remote.slip_changed",
                string.Create(CultureInfo.InvariantCulture, $"Slip {transaction.SlipNumber} changed on the PC after you opened it (now revision {transaction.Revision}). Reload the list and try again."));
        }

        var recorder = new ChangeRecorder(new CloudSyncSession(clientId, siteId, installationId), _audit, _outbox, _clock);
        var reason = string.Create(CultureInfo.InvariantCulture, $"{ReasonFor(command.CommandId)} web user {command.RequestedBy}: {command.Reason.Trim()}");

        return command.Kind == EditKind
            ? await EditAsync(recorder, transaction, command.Changes, reason, cancellationToken).ConfigureAwait(false)
            : await DeleteAsync(recorder, transaction, reason, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> EditAsync(
        ChangeRecorder recorder, WeighmentTransaction transaction, IReadOnlyDictionary<string, string?> changes, string reason, CancellationToken cancellationToken)
    {
        // Everything is checked before the slip is touched, so a refused request leaves nothing half-changed.
        var amendment = await BuildAmendmentAsync(transaction, changes, cancellationToken).ConfigureAwait(false);

        var now = recorder.Now;
        var previous = Snapshot(transaction);
        transaction.Amend(amendment, WellKnownUsers.CloudSync, now);
        recorder.RecordAs(
            WellKnownUsers.CloudSync, AuditAction.WeighmentAmended, transaction.ClientId, transaction.SiteId,
            WeighmentService.EntityType, transaction.Id, transaction.Revision, previous, Snapshot(transaction), reason, now);

        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return string.Create(CultureInfo.InvariantCulture, $"Slip {transaction.SlipNumber} updated.");
    }

    private async Task<string> DeleteAsync(ChangeRecorder recorder, WeighmentTransaction transaction, string reason, CancellationToken cancellationToken)
    {
        var slip = transaction.SlipNumber;

        // The audit entry keeps the whole slip as it was. It is not queued for upload as a slip (there is none
        // left to send); the audit trail itself syncs like every other audit entry.
        recorder.RecordAs(
            WellKnownUsers.CloudSync, AuditAction.WeighmentDeleted, transaction.ClientId, transaction.SiteId,
            WeighmentService.EntityType, transaction.Id, transaction.Revision, Snapshot(transaction), null, reason, recorder.Now, enqueueSync: false);

        await _weighments.PurgeAsync(transaction, cancellationToken).ConfigureAwait(false);
        return string.Create(CultureInfo.InvariantCulture, $"Slip {slip} deleted.");
    }

    private async Task<WeighmentAmendment> BuildAmendmentAsync(
        WeighmentTransaction transaction, IReadOnlyDictionary<string, string?> changes, CancellationToken cancellationToken)
    {
        if (changes.Count == 0)
        {
            throw new DomainException("remote.nothing_to_change", "The request has no changes.");
        }

        var unknown = changes.Keys.FirstOrDefault(k => !EditableFields.Contains(k));
        if (unknown is not null)
        {
            throw new DomainException("remote.field_unknown", string.Create(CultureInfo.InvariantCulture, $"'{unknown}' cannot be changed."));
        }

        var clientId = transaction.ClientId;
        var siteId = transaction.SiteId;

        // A vehicle number that matches a registered vehicle is linked to it; any other number is kept as typed.
        var number = transaction.VehicleNumber;
        var vehicleId = transaction.VehicleId;
        if (changes.TryGetValue("vehicleNumber", out var typedNumber))
        {
            var parsed = VehicleNumber.Parse(typedNumber);
            if (parsed != transaction.VehicleNumber)
            {
                number = parsed;
                var registered = await _masters.FindVehicleByNumberAsync(clientId, parsed, cancellationToken).ConfigureAwait(false);
                vehicleId = registered is not null && registered.IsAvailableAt(siteId) ? registered.Id : null;
            }
        }

        var materialId = transaction.MaterialId;
        if (changes.TryGetValue("materialId", out var typedMaterial))
        {
            var id = ParseId(typedMaterial, "waste type") ?? throw new DomainException("remote.material_required", "The waste type cannot be empty.");
            if (id != transaction.MaterialId)
            {
                var material = await _masters.FindMaterialAsync(clientId, id, cancellationToken).ConfigureAwait(false);
                if (material is null || !material.IsAvailableAt(siteId))
                {
                    throw new DomainException("weighment.material_unavailable", "The selected waste type is not available at this site.");
                }

                materialId = id;
            }
        }

        var partyId = transaction.PartyId;
        if (changes.TryGetValue("partyId", out var typedParty))
        {
            partyId = ParseId(typedParty, "supplier/customer");
            if (partyId is { } wanted && wanted != transaction.PartyId)
            {
                var party = await _masters.FindPartyAsync(clientId, wanted, cancellationToken).ConfigureAwait(false);
                if (party is null || !party.IsAvailableAt(siteId))
                {
                    throw new DomainException("weighment.party_unavailable", "The selected supplier/customer is not available at this site.");
                }

                if (!party.CanBeUsedFor(transaction.Direction))
                {
                    var needed = transaction.Direction == WeighmentDirection.Inward ? "a supplier" : "a customer";
                    throw new DomainException("weighment.party_role", $"{party.Name} is not registered as {needed}.");
                }
            }
        }

        var sourceId = transaction.SourceId;
        if (changes.TryGetValue("sourceId", out var typedSource))
        {
            sourceId = ParseId(typedSource, "source");
            if (sourceId is { } wanted && wanted != transaction.SourceId
                && (await _masters.FindSourceAsync(clientId, wanted, cancellationToken).ConfigureAwait(false))?.IsAvailableAt(siteId) != true)
            {
                throw new DomainException("weighment.source_unavailable", "The selected source is not available at this site.");
            }
        }

        var destinationId = transaction.DestinationId;
        if (changes.TryGetValue("destinationId", out var typedDestination))
        {
            destinationId = ParseId(typedDestination, "destination");
            if (destinationId is { } wanted && wanted != transaction.DestinationId
                && (await _masters.FindDestinationAsync(clientId, wanted, cancellationToken).ConfigureAwait(false))?.IsAvailableAt(siteId) != true)
            {
                throw new DomainException("weighment.destination_unavailable", "The selected destination is not available at this site.");
            }
        }

        return new WeighmentAmendment(
            number,
            vehicleId,
            materialId,
            partyId,
            sourceId,
            destinationId,
            changes.TryGetValue("driverName", out var driver) ? driver : transaction.DriverName,
            changes.TryGetValue("driverMobile", out var mobile) ? mobile : transaction.DriverMobile,
            changes.TryGetValue("remarks", out var remarks) ? remarks : transaction.Remarks,
            changes.TryGetValue("grossKg", out var gross) ? ParseWeight(gross, "gross") : null,
            changes.TryGetValue("tareKg", out var tare) ? ParseWeight(tare, "tare") : null);
    }

    private static Guid? ParseId(string? value, string what)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return Guid.TryParse(value, out var id)
            ? id
            : throw new DomainException("remote.id_invalid", string.Create(CultureInfo.InvariantCulture, $"The {what} is not valid."));
    }

    private static Weight ParseWeight(string? value, string what) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var kilograms)
            ? Weight.FromKilograms(kilograms)
            : throw new DomainException("remote.weight_invalid", string.Create(CultureInfo.InvariantCulture, $"The {what} weight is not a number."));

    /// <summary>Everything about the slip that can be edited, so the audit trail shows exactly what was there before and after.</summary>
    private static string Snapshot(WeighmentTransaction t) =>
        ChangeRecorder.Snapshot(new
        {
            t.SlipNumber,
            Status = t.Status.ToString(),
            Direction = t.Direction.ToString(),
            VehicleNumber = t.VehicleNumber.Value,
            t.VehicleId,
            t.MaterialId,
            t.PartyId,
            t.SourceId,
            t.DestinationId,
            t.DriverName,
            t.DriverMobile,
            t.Remarks,
            GrossKg = t.GrossReading?.Weight.Kilograms,
            TareKg = t.TareReading?.Weight.Kilograms,
            NetKg = t.NetWeight?.Kilograms,
            t.Revision,
        });

    /// <summary>The acting identity for changes that arrive from the cloud: the sync service. It holds no permissions of its own.</summary>
    private sealed class CloudSyncSession(Guid clientId, Guid siteId, Guid installationId) : ISessionContext
    {
        public Guid UserId => WellKnownUsers.CloudSync;

        public Guid ClientId => clientId;

        public Guid SiteId => siteId;

        public Guid InstallationId => installationId;

        public UserRole Role => UserRole.ClientAdmin;

        public IReadOnlySet<Permission> Permissions { get; } = new HashSet<Permission>();
    }
}
