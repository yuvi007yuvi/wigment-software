using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Tenancy;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Configuration;
using MRF.Weighment.Domain.Masters;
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
public sealed class InMemoryStore : IWeighmentRepository, IMasterRepository, IAuditLog, ISyncOutbox, IUnitOfWork
{
    public List<Material> Materials { get; } = [];

    public List<Party> Parties { get; } = [];

    /// <summary>When true, any unknown material id resolves to an active, all-sites material.</summary>
    public bool AnyMaterialExists { get; set; } = true;

    public Task<Material?> FindMaterialAsync(Guid clientId, Guid materialId, CancellationToken cancellationToken) =>
        Task.FromResult(Materials.SingleOrDefault(m => m.Id == materialId && m.ClientId == clientId)
            ?? (AnyMaterialExists ? Material.Create(materialId, clientId, "M", "Material", null, null, DateTimeOffset.UnixEpoch) : null));

    public Task<IReadOnlyList<Material>> ListMaterialsAsync(Guid clientId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Material>>(Materials.Where(m => m.ClientId == clientId).ToList());

    public Task<bool> MaterialCodeExistsAsync(Guid clientId, string code, CancellationToken cancellationToken) =>
        Task.FromResult(Materials.Any(m => m.ClientId == clientId && m.Code == code));

    public void Add(Material material) => Materials.Add(material);

    public Task<Party?> FindPartyAsync(Guid clientId, Guid partyId, CancellationToken cancellationToken) =>
        Task.FromResult(Parties.SingleOrDefault(p => p.Id == partyId && p.ClientId == clientId));

    public Task<IReadOnlyList<Party>> ListPartiesAsync(Guid clientId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Party>>(Parties.Where(p => p.ClientId == clientId).ToList());

    public Task<bool> PartyCodeExistsAsync(Guid clientId, string code, CancellationToken cancellationToken) =>
        Task.FromResult(Parties.Any(p => p.ClientId == clientId && p.Code == code));

    public void Add(Party party) => Parties.Add(party);

    public List<VehicleType> VehicleTypes { get; } = [];

    public List<Vehicle> Vehicles { get; } = [];

    public Task<VehicleType?> FindVehicleTypeAsync(Guid clientId, Guid id, CancellationToken cancellationToken) =>
        Task.FromResult(VehicleTypes.SingleOrDefault(t => t.Id == id && t.ClientId == clientId));

    public Task<IReadOnlyList<VehicleType>> ListVehicleTypesAsync(Guid clientId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<VehicleType>>(VehicleTypes.Where(t => t.ClientId == clientId).ToList());

    public void Add(VehicleType vehicleType) => VehicleTypes.Add(vehicleType);

    public Task<Vehicle?> FindVehicleAsync(Guid clientId, Guid id, CancellationToken cancellationToken) =>
        Task.FromResult(Vehicles.SingleOrDefault(v => v.Id == id && v.ClientId == clientId));

    public Task<Vehicle?> FindVehicleByNumberAsync(Guid clientId, VehicleNumber number, CancellationToken cancellationToken) =>
        Task.FromResult(Vehicles.SingleOrDefault(v => v.ClientId == clientId && v.Number == number));

    public Task<IReadOnlyList<Vehicle>> ListVehiclesAsync(Guid clientId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Vehicle>>(Vehicles.Where(v => v.ClientId == clientId).ToList());

    public void Add(Vehicle vehicle) => Vehicles.Add(vehicle);

    public Task<Source?> FindSourceAsync(Guid clientId, Guid id, CancellationToken cancellationToken) => Task.FromResult<Source?>(null);

    public Task<IReadOnlyList<Source>> ListSourcesAsync(Guid clientId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Source>>([]);

    public void Add(Source source) => throw new NotSupportedException();

    public Task<Destination?> FindDestinationAsync(Guid clientId, Guid id, CancellationToken cancellationToken) => Task.FromResult<Destination?>(null);

    public Task<IReadOnlyList<Destination>> ListDestinationsAsync(Guid clientId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Destination>>([]);

    public void Add(Destination destination) => throw new NotSupportedException();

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

    public Task PurgeAsync(WeighmentTransaction transaction, CancellationToken cancellationToken)
    {
        Transactions.RemoveAll(t => t.Id == transaction.Id);
        return SaveChangesAsync(cancellationToken);
    }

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

    public TimeZoneInfo TimeZone { get; set; } = TimeZoneInfo.Utc;

    public Task<SiteOperatingContext> GetAsync(Guid clientId, Guid siteId, CancellationToken cancellationToken) =>
        Task.FromResult(new SiteOperatingContext(Rules, TimeZone));
}

/// <summary>In-memory tenancy and configuration store with staged adds, mirroring EF change tracking.</summary>
public sealed class InMemoryTenancyStore : IClientRepository, ISiteRepository, IInstallationRepository, IConfigurationRepository, IAuditLog, ISyncOutbox, IUnitOfWork
{
    private readonly List<Client> _pendingClients = [];
    private readonly List<Site> _pendingSites = [];
    private readonly List<AuditEntry> _pendingAudit = [];
    private readonly List<SyncOutboxItem> _pendingOutbox = [];
    private readonly Dictionary<Guid, ClientConfigurationProfile> _pendingProfiles = [];

    public List<Client> Clients { get; } = [];

    public List<Site> Sites { get; } = [];

    public Dictionary<Guid, ClientConfigurationProfile> Profiles { get; } = [];

    /// <summary>Active installation counts keyed by site id.</summary>
    public Dictionary<Guid, int> ActiveInstallations { get; } = [];

    public List<AuditEntry> Audit { get; } = [];

    public List<SyncOutboxItem> Outbox { get; } = [];

    public int SaveCount { get; private set; }

    public Task<Client?> FindAsync(Guid clientId, CancellationToken cancellationToken) =>
        Task.FromResult(Clients.SingleOrDefault(c => c.Id == clientId));

    public Task<bool> CodeExistsAsync(string code, CancellationToken cancellationToken) =>
        Task.FromResult(Clients.Any(c => c.Code == code));

    public void Add(Client client) => _pendingClients.Add(client);

    public Task<Site?> FindAsync(Guid clientId, Guid siteId, CancellationToken cancellationToken) =>
        Task.FromResult(Sites.SingleOrDefault(s => s.Id == siteId && s.ClientId == clientId));

    public Task<IReadOnlyList<Site>> ListAsync(Guid clientId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Site>>(Sites.Where(s => s.ClientId == clientId).ToList());

    public Task<bool> CodeExistsAsync(Guid clientId, string code, CancellationToken cancellationToken) =>
        Task.FromResult(Sites.Any(s => s.ClientId == clientId && s.Code == code));

    public void Add(Site site) => _pendingSites.Add(site);

    public Task<int> CountActiveAsync(Guid clientId, Guid siteId, CancellationToken cancellationToken) =>
        Task.FromResult(ActiveInstallations.GetValueOrDefault(siteId));

    Task<Installation?> IInstallationRepository.FindAsync(Guid clientId, Guid installationId, CancellationToken cancellationToken) =>
        Task.FromResult<Installation?>(null);

    public Task<bool> CodeExistsAsync(Guid clientId, Guid siteId, string code, CancellationToken cancellationToken) =>
        Task.FromResult(false);

    public void Add(Installation installation) => throw new NotSupportedException();

    public Task<ClientConfigurationProfile?> GetAsync(Guid clientId, CancellationToken cancellationToken) =>
        Task.FromResult(Profiles.GetValueOrDefault(clientId));

    public void Save(ClientConfigurationProfile profile) => _pendingProfiles[profile.ClientId] = profile;

    public void Add(AuditEntry entry) => _pendingAudit.Add(entry);

    public void Enqueue(SyncOutboxItem item) => _pendingOutbox.Add(item);

    public Task SaveChangesAsync(CancellationToken cancellationToken)
    {
        Clients.AddRange(_pendingClients);
        Sites.AddRange(_pendingSites);
        foreach (var (id, profile) in _pendingProfiles)
        {
            Profiles[id] = profile;
        }

        Audit.AddRange(_pendingAudit);
        Outbox.AddRange(_pendingOutbox);
        _pendingClients.Clear();
        _pendingSites.Clear();
        _pendingProfiles.Clear();
        _pendingAudit.Clear();
        _pendingOutbox.Clear();
        SaveCount++;
        return Task.CompletedTask;
    }
}
