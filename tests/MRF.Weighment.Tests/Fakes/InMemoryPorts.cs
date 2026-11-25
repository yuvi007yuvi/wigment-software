using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Configuration;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Slips;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Tests.Fakes;

public sealed class FakeClock : IClock
{
    public DateTimeOffset UtcNow { get; set; } = new(2026, 3, 1, 8, 0, 0, TimeSpan.Zero);

    public void Advance(TimeSpan by) => UtcNow += by;
}

public sealed class FakeSession : ISessionContext
{
    public FakeSession(UserRole role)
    {
        Role = role;
        Permissions = new HashSet<Permission>(DefaultRolePermissions.For(role));
    }

    public Guid UserId { get; set; } = Guid.CreateVersion7();

    public Guid ClientId { get; set; } = Guid.CreateVersion7();

    public Guid SiteId { get; set; } = Guid.CreateVersion7();

    public Guid InstallationId { get; set; } = Guid.CreateVersion7();

    public UserRole Role { get; }

    public HashSet<Permission> Permissions { get; }

    IReadOnlySet<Permission> ISessionContext.Permissions => Permissions;
}

/// <summary>
/// In-memory store that mimics a real unit of work: changes are staged and only become
/// visible on <see cref="SaveChangesAsync"/>, so tests can assert nothing leaks on failure.
/// </summary>
public sealed class InMemoryStore : IWeighmentRepository, IAuditLog, ISyncOutbox, IUnitOfWork
{
    private readonly List<WeighmentTransaction> _pendingTransactions = [];
    private readonly List<AuditEntry> _pendingAudit = [];
    private readonly List<SyncOutboxItem> _pendingOutbox = [];

    public List<WeighmentTransaction> Transactions { get; } = [];

    public List<AuditEntry> Audit { get; } = [];

    public List<SyncOutboxItem> Outbox { get; } = [];

    public int SaveCount { get; private set; }

    public Task<WeighmentTransaction?> FindAsync(Guid clientId, Guid siteId, Guid id, CancellationToken cancellationToken) =>
        Task.FromResult(Transactions.SingleOrDefault(t => t.Id == id && t.ClientId == clientId && t.SiteId == siteId));

    public Task<bool> HasOpenWeighmentAsync(Guid clientId, Guid siteId, VehicleNumber vehicle, CancellationToken cancellationToken) =>
        Task.FromResult(Transactions.Any(t =>
            t.ClientId == clientId && t.SiteId == siteId && t.VehicleNumber == vehicle && t.Status == WeighmentStatus.Open));

    public void Add(WeighmentTransaction transaction) => _pendingTransactions.Add(transaction);

    public void Add(AuditEntry entry) => _pendingAudit.Add(entry);

    public void Enqueue(SyncOutboxItem item) => _pendingOutbox.Add(item);

    public Task SaveChangesAsync(CancellationToken cancellationToken)
    {
        Transactions.AddRange(_pendingTransactions);
        Audit.AddRange(_pendingAudit);
        Outbox.AddRange(_pendingOutbox);
        _pendingTransactions.Clear();
        _pendingAudit.Clear();
        _pendingOutbox.Clear();
        SaveCount++;
        return Task.CompletedTask;
    }
}

public sealed class FakeSlipNumberAllocator : ISlipNumberAllocator
{
    private readonly Dictionary<string, long> _counters = [];
    private readonly SlipNumberFormat _format;
    private readonly SlipNumberContext _context;

    public FakeSlipNumberAllocator(SlipNumberFormat format, SlipNumberContext context)
    {
        _format = format;
        _context = context;
    }

    public Task<string> AllocateAsync(Guid siteId, DateOnly localDate, CancellationToken cancellationToken)
    {
        var key = siteId + ":" + _format.PeriodKey(localDate);
        _counters[key] = _counters.GetValueOrDefault(key) + 1;
        return Task.FromResult(_format.Format(_context with { Date = localDate }, _counters[key]));
    }
}

public sealed class FakeRulesProvider : ISiteRulesProvider
{
    public WeighmentRules Rules { get; set; } = new();

    public Task<WeighmentRules> GetWeighmentRulesAsync(Guid clientId, Guid siteId, CancellationToken cancellationToken) =>
        Task.FromResult(Rules);

    public DateOnly ToSiteLocalDate(Guid siteId, DateTimeOffset utc) => DateOnly.FromDateTime(utc.UtcDateTime);
}
