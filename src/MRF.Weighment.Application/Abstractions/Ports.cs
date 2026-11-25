using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Configuration;
using MRF.Weighment.Domain.Security;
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

public interface ISiteRulesProvider
{
    Task<WeighmentRules> GetWeighmentRulesAsync(Guid clientId, Guid siteId, CancellationToken cancellationToken);

    /// <summary>The site's local calendar date for slip numbering and shift reporting.</summary>
    DateOnly ToSiteLocalDate(Guid siteId, DateTimeOffset utc);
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
