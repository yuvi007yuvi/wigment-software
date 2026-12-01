using System.Globalization;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;

namespace MRF.Weighment.Application.Masters;

/// <summary>A master record (vehicle, waste type, ...) sent by the Super Admin from the cloud.</summary>
/// <param name="Entity">"vehicle", "material", "vehicle_type", "source" or "destination".</param>
/// <param name="Fields">Text values by name: number, type, driver, mobile, owner, tareKg, code, name, category, location, isDefault, defaultTareKg.</param>
public sealed record RemoteMasterCommand(string Entity, IReadOnlyDictionary<string, string> Fields);

/// <summary>
/// Applies master data sent by the Super Admin (project-wise vehicles, waste types, vehicle types,
/// sources, destinations). It runs the very same import rules as the Project Data page: the same
/// validation, duplicate skipping, code generation, audit entries and cloud sync, only with the
/// cloud sync service as the acting user because nobody is signed in. Sending the same record twice
/// is harmless: an existing one is reported as already there.
/// </summary>
public sealed class RemoteMasterCommandHandler
{
    private readonly IMasterRepository _masters;
    private readonly ISiteRepository _sites;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IAuditLog _audit;
    private readonly ISyncOutbox _outbox;
    private readonly IClock _clock;

    public RemoteMasterCommandHandler(IMasterRepository masters, ISiteRepository sites, IUnitOfWork unitOfWork, IAuditLog audit, ISyncOutbox outbox, IClock clock)
    {
        _masters = masters;
        _sites = sites;
        _unitOfWork = unitOfWork;
        _audit = audit;
        _outbox = outbox;
        _clock = clock;
    }

    /// <summary>Returns a short result for the Super Admin. Throws <see cref="DomainException"/> when the record is invalid.</summary>
    public async Task<string> ApplyAsync(Guid clientId, Guid siteId, Guid installationId, RemoteMasterCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var (kind, headers, values) = Map(command);

        var session = new CloudSyncSession(clientId, siteId, installationId);
        var recorder = new ChangeRecorder(session, _audit, _outbox, _clock);
        var fleet = new FleetService(session, _masters, _unitOfWork, recorder);
        var materials = new MasterDataService(session, _masters, _sites, _unitOfWork, recorder);
        var import = new ProjectDataImportService(fleet, materials);

        var result = await import.ImportAsync(kind, [headers, values], cancellationToken).ConfigureAwait(false);
        if (result.Failed > 0)
        {
            var message = result.Messages.Count > 0 ? result.Messages[0] : "The record could not be added.";
            throw new DomainException("remote.master_failed", message.StartsWith("Row ", StringComparison.Ordinal) ? message[(message.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim() : message);
        }

        return result.Added > 0 ? "Added." : "Already on this PC.";
    }

    private static (ImportKind Kind, string[] Headers, string[] Values) Map(RemoteMasterCommand command)
    {
        string F(string key) => command.Fields.TryGetValue(key, out var v) ? v.Trim() : string.Empty;
        return command.Entity switch
        {
            "vehicle" => (ImportKind.Vehicles, ["Vehicle No", "Vehicle Type", "Driver", "Mobile", "Owner", "Tare (kg)"], [F("number"), F("type"), F("driver"), F("mobile"), F("owner"), F("tareKg")]),
            "material" => (ImportKind.WasteTypes, ["Code", "Waste Type", "Category"], [F("code"), F("name"), F("category")]),
            "vehicle_type" => (ImportKind.VehicleTypes, ["Code", "Vehicle Type", "Default Tare (kg)"], [F("code"), F("name"), F("defaultTareKg")]),
            "source" => (ImportKind.Sources, ["Code", "Name", "Location"], [F("code"), F("name"), F("location")]),
            "destination" => (ImportKind.Destinations, ["Code", "Name", "Location", "Default"], [F("code"), F("name"), F("location"), F("isDefault")]),
            _ => throw new DomainException("remote.unknown_entity", string.Create(CultureInfo.InvariantCulture, $"Unknown record type '{command.Entity}'.")),
        };
    }

    /// <summary>The acting identity for changes that arrive from the cloud: the sync service, allowed to manage masters only.</summary>
    private sealed class CloudSyncSession(Guid clientId, Guid siteId, Guid installationId) : ISessionContext
    {
        public Guid UserId => WellKnownUsers.CloudSync;

        public Guid ClientId => clientId;

        public Guid SiteId => siteId;

        public Guid InstallationId => installationId;

        public UserRole Role => UserRole.ClientAdmin;

        public IReadOnlySet<Permission> Permissions { get; } = new HashSet<Permission> { Permission.ManageMasters };
    }
}
