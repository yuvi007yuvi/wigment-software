using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Tenancy;
using MRF.Weighment.Domain.Configuration;
using MRF.Weighment.Domain.Masters;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Slips;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Application.Abstractions;

/// <summary>Time source. Always UTC; local display conversion happens in the UI.</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

/// <summary>
/// The signed-in user and the client/site/installation this desktop instance is registered to.
/// Every application operation is scoped by this context.
/// </summary>
public interface ISessionContext
{
    Guid UserId { get; }

    Guid ClientId { get; }

    Guid SiteId { get; }

    Guid InstallationId { get; }

    UserRole Role { get; }

    /// <summary>Effective permissions after client-specific role overrides are applied.</summary>
    IReadOnlySet<Permission> Permissions { get; }
}

public interface IWeighmentRepository
{
    /// <summary>Returns the transaction only if it belongs to the given client and site.</summary>
    Task<WeighmentTransaction?> FindAsync(Guid clientId, Guid siteId, Guid id, CancellationToken cancellationToken);

    Task<bool> HasOpenWeighmentAsync(Guid clientId, Guid siteId, VehicleNumber vehicle, CancellationToken cancellationToken);

    void Add(WeighmentTransaction transaction);

    /// <summary>
    /// Removes a weighment and its slip print records for good. This is the one deliberate exception
    /// to "weighments are never deleted": it is only used for a correction ordered from the web, and
    /// the caller stages the audit entry that remains. Everything staged in the unit of work (that
    /// audit entry included) is saved in the same local transaction as the removal, so the slip can
    /// never disappear without its audit entry.
    /// </summary>
    Task PurgeAsync(WeighmentTransaction transaction, CancellationToken cancellationToken);
}

/// <summary>
/// Issues the next slip number for the current installation. Implementations must persist the
/// counter in the same local transaction as the weighment so a number is never issued twice.
/// </summary>
public interface ISlipNumberAllocator
{
    Task<string> AllocateAsync(Guid siteId, DateOnly localDate, CancellationToken cancellationToken);
}

/// <summary>The rules and time zone that apply to weighments at one site.</summary>
public sealed record SiteOperatingContext(WeighmentRules Rules, TimeZoneInfo TimeZone)
{
    /// <summary>The site's local calendar date, used for slip numbering and shift reporting.</summary>
    public DateOnly LocalDate(DateTimeOffset utc) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utc, TimeZone).DateTime);
}

public interface ISiteRulesProvider
{
    Task<SiteOperatingContext> GetAsync(Guid clientId, Guid siteId, CancellationToken cancellationToken);
}

public interface IClientRepository
{
    Task<Client?> FindAsync(Guid clientId, CancellationToken cancellationToken);

    Task<bool> CodeExistsAsync(string code, CancellationToken cancellationToken);

    void Add(Client client);
}

public interface ISiteRepository
{
    /// <summary>Returns the site only if it belongs to the given client.</summary>
    Task<Site?> FindAsync(Guid clientId, Guid siteId, CancellationToken cancellationToken);

    Task<IReadOnlyList<Site>> ListAsync(Guid clientId, CancellationToken cancellationToken);

    Task<bool> CodeExistsAsync(Guid clientId, string code, CancellationToken cancellationToken);

    void Add(Site site);
}

public interface IInstallationRepository
{
    Task<int> CountActiveAsync(Guid clientId, Guid siteId, CancellationToken cancellationToken);

    Task<Installation?> FindAsync(Guid clientId, Guid installationId, CancellationToken cancellationToken);

    Task<bool> CodeExistsAsync(Guid clientId, Guid siteId, string code, CancellationToken cancellationToken);

    void Add(Installation installation);
}

public interface IUserRepository
{
    Task<User?> FindByUsernameAsync(Guid clientId, string normalizedUsername, CancellationToken cancellationToken);

    Task<User?> FindAsync(Guid clientId, Guid userId, CancellationToken cancellationToken);

    Task<IReadOnlyList<User>> ListAsync(Guid clientId, CancellationToken cancellationToken);

    void Add(User user);
}

public interface IMasterRepository
{
    Task<Material?> FindMaterialAsync(Guid clientId, Guid materialId, CancellationToken cancellationToken);

    Task<IReadOnlyList<Material>> ListMaterialsAsync(Guid clientId, CancellationToken cancellationToken);

    Task<bool> MaterialCodeExistsAsync(Guid clientId, string code, CancellationToken cancellationToken);

    void Add(Material material);

    Task<Party?> FindPartyAsync(Guid clientId, Guid partyId, CancellationToken cancellationToken);

    Task<IReadOnlyList<Party>> ListPartiesAsync(Guid clientId, CancellationToken cancellationToken);

    Task<bool> PartyCodeExistsAsync(Guid clientId, string code, CancellationToken cancellationToken);

    void Add(Party party);

    Task<VehicleType?> FindVehicleTypeAsync(Guid clientId, Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<VehicleType>> ListVehicleTypesAsync(Guid clientId, CancellationToken cancellationToken);

    void Add(VehicleType vehicleType);

    Task<Vehicle?> FindVehicleAsync(Guid clientId, Guid id, CancellationToken cancellationToken);

    Task<Vehicle?> FindVehicleByNumberAsync(Guid clientId, VehicleNumber number, CancellationToken cancellationToken);

    Task<IReadOnlyList<Vehicle>> ListVehiclesAsync(Guid clientId, CancellationToken cancellationToken);

    void Add(Vehicle vehicle);

    Task<Source?> FindSourceAsync(Guid clientId, Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<Source>> ListSourcesAsync(Guid clientId, CancellationToken cancellationToken);

    void Add(Source source);

    Task<Destination?> FindDestinationAsync(Guid clientId, Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<Destination>> ListDestinationsAsync(Guid clientId, CancellationToken cancellationToken);

    void Add(Destination destination);
}

/// <summary>Filter for weighment lists. Client and site are always required.</summary>
public sealed record WeighmentQuery(
    Guid ClientId,
    Guid SiteId,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    WeighmentStatus? Status = null,
    string? VehicleContains = null,
    Guid? CreatedByUserId = null,
    int Limit = 500);

/// <summary>Flat read model for lists and grids. Weights are exact kilograms.</summary>
public sealed record WeighmentListItem(
    Guid Id,
    string SlipNumber,
    WeighmentDirection Direction,
    WeighmentSequence Sequence,
    WeighmentStatus Status,
    string VehicleNumber,
    Guid MaterialId,
    string MaterialName,
    Guid? PartyId,
    string? PartyName,
    string? DriverName,
    string? DriverMobile,
    string? Remarks,
    decimal FirstWeightKg,
    DateTimeOffset FirstCapturedAtUtc,
    WeightCaptureMode FirstCaptureMode,
    decimal? SecondWeightKg,
    DateTimeOffset? SecondCapturedAtUtc,
    WeightCaptureMode? SecondCaptureMode,
    Guid CreatedByUserId,
    string CreatedByName,
    string? CancellationReason,
    int Revision)
{
    public decimal? GrossKg => SecondWeightKg is null ? (Sequence == WeighmentSequence.GrossFirst ? FirstWeightKg : null)
        : Sequence == WeighmentSequence.GrossFirst ? FirstWeightKg : SecondWeightKg;

    public decimal? TareKg => SecondWeightKg is null ? (Sequence == WeighmentSequence.TareFirst ? FirstWeightKg : null)
        : Sequence == WeighmentSequence.TareFirst ? FirstWeightKg : SecondWeightKg;

    public decimal? NetKg => GrossKg is { } g && TareKg is { } t ? g - t : null;
}

public interface IWeighmentQueries
{
    /// <summary>Newest first.</summary>
    Task<IReadOnlyList<WeighmentListItem>> ListAsync(WeighmentQuery query, CancellationToken cancellationToken);

    Task<WeighmentListItem?> GetAsync(Guid clientId, Guid siteId, Guid id, CancellationToken cancellationToken);
}

public interface ISlipPrintRepository
{
    Task<int> CountAsync(Guid clientId, Guid weighmentId, CancellationToken cancellationToken);

    void Add(SlipPrint print);
}

/// <summary>Returns the tracked counter for the key, creating it if needed; it is saved with the unit of work.</summary>
public interface ISlipCounterRepository
{
    Task<SlipCounter> GetOrCreateAsync(Guid siteId, Guid installationId, string periodKey, CancellationToken cancellationToken);
}

/// <summary>Deliberate wipe of a site's slips. Bypasses the append-only guards, so only the reset use case may call it.</summary>
public interface ISlipResetStore
{
    /// <summary>Deletes every weighment, slip print, slip counter and queued upload for the site. Returns the weighments removed.</summary>
    Task<int> DeleteAllSlipsAsync(Guid clientId, Guid siteId, CancellationToken cancellationToken);
}

/// <summary>What replacing a period of slips from a sheet needs from storage.</summary>
public interface ISlipImportStore
{
    /// <summary>Every weighment of the site, tracked so that it can be renumbered.</summary>
    Task<IReadOnlyList<WeighmentTransaction>> ListSiteSlipsAsync(Guid clientId, Guid siteId, CancellationToken cancellationToken);

    /// <summary>Runs the work in one local transaction: all of it is saved, or none of it.</summary>
    Task InTransactionAsync(Func<Task> work, CancellationToken cancellationToken);

    /// <summary>Writes a complete copy of the local database to a new file.</summary>
    Task SaveCopyAsync(string path, CancellationToken cancellationToken);

    /// <summary>A copy in the "backups" folder beside the database, for changes made with nobody at the PC.</summary>
    Task SaveSafetyCopyAsync(string name, CancellationToken cancellationToken);
}

public enum PasswordVerification
{
    Failed = 0,
    Succeeded = 1,

    /// <summary>Correct password, but the stored hash uses weaker parameters and should be replaced.</summary>
    SucceededNeedsRehash = 2,
}

public interface IPasswordHasher
{
    string Hash(string password);

    PasswordVerification Verify(string password, string storedHash);
}

/// <summary>Which client, site and installation this local database belongs to.</summary>
public sealed record InstallationIdentity(Guid ClientId, Guid SiteId, Guid InstallationId, DateTimeOffset ProvisionedAtUtc);

public interface IInstallationIdentityStore
{
    /// <summary>Null until the installation has been provisioned.</summary>
    Task<InstallationIdentity?> GetAsync(CancellationToken cancellationToken);

    void Set(InstallationIdentity identity);
}

public interface IConfigurationRepository
{
    Task<ClientConfigurationProfile?> GetAsync(Guid clientId, CancellationToken cancellationToken);

    /// <summary>Stores the profile, replacing any previous revision for the same client.</summary>
    void Save(ClientConfigurationProfile profile);
}

public interface IAuditLog
{
    void Add(AuditEntry entry);
}

public enum SyncOperation
{
    Upsert = 0,
}

/// <summary>A record that must be uploaded to the cloud. Written in the same local transaction as the change.</summary>
public sealed record SyncOutboxItem(Guid Id, Guid ClientId, string EntityType, Guid EntityId, int Revision, SyncOperation Operation, DateTimeOffset EnqueuedAtUtc);

public interface ISyncOutbox
{
    void Enqueue(SyncOutboxItem item);
}

/// <summary>Commits all pending repository, audit and outbox changes atomically.</summary>
public interface IUnitOfWork
{
    Task SaveChangesAsync(CancellationToken cancellationToken);
}
