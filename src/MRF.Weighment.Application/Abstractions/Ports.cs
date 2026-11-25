using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Tenancy;
using MRF.Weighment.Domain.Configuration;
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

/// <summary>Returns the tracked counter for the key, creating it if needed; it is saved with the unit of work.</summary>
public interface ISlipCounterRepository
{
    Task<SlipCounter> GetOrCreateAsync(Guid siteId, Guid installationId, string periodKey, CancellationToken cancellationToken);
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
