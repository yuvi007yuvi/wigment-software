using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Masters;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Slips;
using MRF.Weighment.Domain.Tenancy;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.LocalDatabase;

/// <summary>
/// All repository ports over one <see cref="WeighmentDbContext"/>. Every query filters by the
/// client (and site where relevant) passed in, so data of another tenant is never returned.
/// </summary>
public sealed class LocalRepositories :
    IClientRepository,
    ISiteRepository,
    IInstallationRepository,
    IUserRepository,
    IWeighmentRepository,
    ISlipCounterRepository,
    IConfigurationRepository,
    IMasterRepository,
    ISlipPrintRepository,
    ISlipResetStore,
    ISlipImportStore,
    IInstallationIdentityStore,
    IAuditLog,
    ISyncOutbox,
    IUnitOfWork
{
    private readonly WeighmentDbContext _db;
    private readonly IClock _clock;

    public LocalRepositories(WeighmentDbContext db, IClock clock)
    {
        _db = db;
        _clock = clock;
    }

    // Clients
    Task<Client?> IClientRepository.FindAsync(Guid clientId, CancellationToken cancellationToken) =>
        _db.Clients.FirstOrDefaultAsync(c => c.Id == clientId, cancellationToken);

    Task<bool> IClientRepository.CodeExistsAsync(string code, CancellationToken cancellationToken) =>
        _db.Clients.AnyAsync(c => c.Code == code, cancellationToken);

    public void Add(Client client) => _db.Clients.Add(client);

    // Sites
    Task<Site?> ISiteRepository.FindAsync(Guid clientId, Guid siteId, CancellationToken cancellationToken) =>
        _db.Sites.FirstOrDefaultAsync(s => s.Id == siteId && s.ClientId == clientId, cancellationToken);

    async Task<IReadOnlyList<Site>> ISiteRepository.ListAsync(Guid clientId, CancellationToken cancellationToken) =>
        await _db.Sites.Where(s => s.ClientId == clientId).ToListAsync(cancellationToken).ConfigureAwait(false);

    Task<bool> ISiteRepository.CodeExistsAsync(Guid clientId, string code, CancellationToken cancellationToken) =>
        _db.Sites.AnyAsync(s => s.ClientId == clientId && s.Code == code, cancellationToken);

    public void Add(Site site) => _db.Sites.Add(site);

    // Installations
    Task<int> IInstallationRepository.CountActiveAsync(Guid clientId, Guid siteId, CancellationToken cancellationToken) =>
        _db.Installations.CountAsync(i => i.ClientId == clientId && i.SiteId == siteId && i.Status == InstallationStatus.Active, cancellationToken);

    Task<Installation?> IInstallationRepository.FindAsync(Guid clientId, Guid installationId, CancellationToken cancellationToken) =>
        _db.Installations.FirstOrDefaultAsync(i => i.Id == installationId && i.ClientId == clientId, cancellationToken);

    Task<bool> IInstallationRepository.CodeExistsAsync(Guid clientId, Guid siteId, string code, CancellationToken cancellationToken) =>
        _db.Installations.AnyAsync(i => i.ClientId == clientId && i.SiteId == siteId && i.Code == code, cancellationToken);

    public void Add(Installation installation) => _db.Installations.Add(installation);

    // Users
    Task<User?> IUserRepository.FindByUsernameAsync(Guid clientId, string normalizedUsername, CancellationToken cancellationToken) =>
        _db.Users.FirstOrDefaultAsync(u => u.ClientId == clientId && u.Username == normalizedUsername, cancellationToken);

    Task<User?> IUserRepository.FindAsync(Guid clientId, Guid userId, CancellationToken cancellationToken) =>
        _db.Users.FirstOrDefaultAsync(u => u.Id == userId && u.ClientId == clientId, cancellationToken);

    async Task<IReadOnlyList<User>> IUserRepository.ListAsync(Guid clientId, CancellationToken cancellationToken) =>
        await _db.Users.Where(u => u.ClientId == clientId).ToListAsync(cancellationToken).ConfigureAwait(false);

    public void Add(User user) => _db.Users.Add(user);

    // Weighments
    Task<WeighmentTransaction?> IWeighmentRepository.FindAsync(Guid clientId, Guid siteId, Guid id, CancellationToken cancellationToken) =>
        _db.WeighmentTransactions.FirstOrDefaultAsync(t => t.Id == id && t.ClientId == clientId && t.SiteId == siteId, cancellationToken);

    Task<bool> IWeighmentRepository.HasOpenWeighmentAsync(Guid clientId, Guid siteId, VehicleNumber vehicle, CancellationToken cancellationToken) =>
        _db.WeighmentTransactions.AnyAsync(
            t => t.ClientId == clientId && t.SiteId == siteId && t.Status == WeighmentStatus.Open && t.VehicleNumber == vehicle,
            cancellationToken);

    public void Add(WeighmentTransaction transaction) => _db.WeighmentTransactions.Add(transaction);

    async Task IWeighmentRepository.PurgeAsync(WeighmentTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var id = transaction.Id;

        // The database triggers refuse every delete of a weighment or slip print unless the weighment
        // is listed in purge_authorisations. The authorisation exists only inside this transaction.
        var own = _db.Database.CurrentTransaction is null;
        var tx = own ? await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false) : null;
        try
        {
            await _db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR IGNORE INTO purge_authorisations (entity_id) VALUES ({id})", cancellationToken).ConfigureAwait(false);

            // Uploads still waiting for the slip or its prints would otherwise be retried for ever
            // (the record they point at is gone) and keep the "uploads waiting" count above zero.
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM sync_deliveries WHERE outbox_id IN (SELECT id FROM sync_outbox WHERE entity_id = {id} OR entity_id IN (SELECT id FROM slip_prints WHERE weighment_id = {id}))",
                cancellationToken).ConfigureAwait(false);
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM sync_outbox WHERE entity_id = {id} OR entity_id IN (SELECT id FROM slip_prints WHERE weighment_id = {id})",
                cancellationToken).ConfigureAwait(false);

            await _db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM slip_prints WHERE weighment_id = {id}", cancellationToken).ConfigureAwait(false);
            await _db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM weighment_transactions WHERE id = {id}", cancellationToken).ConfigureAwait(false);
            await _db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM purge_authorisations WHERE entity_id = {id}", cancellationToken).ConfigureAwait(false);

            // The row is gone: stop tracking it, then save what the caller staged (the audit entry).
            _db.Entry(transaction).State = EntityState.Detached;
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            if (tx is not null)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (tx is not null)
            {
                await tx.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // Masters
    public Task<Material?> FindMaterialAsync(Guid clientId, Guid materialId, CancellationToken cancellationToken) =>
        _db.Materials.FirstOrDefaultAsync(m => m.Id == materialId && m.ClientId == clientId, cancellationToken);

    public async Task<IReadOnlyList<Material>> ListMaterialsAsync(Guid clientId, CancellationToken cancellationToken) =>
        await _db.Materials.Where(m => m.ClientId == clientId).ToListAsync(cancellationToken).ConfigureAwait(false);

    public Task<bool> MaterialCodeExistsAsync(Guid clientId, string code, CancellationToken cancellationToken) =>
        _db.Materials.AnyAsync(m => m.ClientId == clientId && m.Code == code, cancellationToken);

    public void Add(Material material) => _db.Materials.Add(material);

    public Task<Party?> FindPartyAsync(Guid clientId, Guid partyId, CancellationToken cancellationToken) =>
        _db.Parties.FirstOrDefaultAsync(p => p.Id == partyId && p.ClientId == clientId, cancellationToken);

    public async Task<IReadOnlyList<Party>> ListPartiesAsync(Guid clientId, CancellationToken cancellationToken) =>
        await _db.Parties.Where(p => p.ClientId == clientId).ToListAsync(cancellationToken).ConfigureAwait(false);

    public Task<bool> PartyCodeExistsAsync(Guid clientId, string code, CancellationToken cancellationToken) =>
        _db.Parties.AnyAsync(p => p.ClientId == clientId && p.Code == code, cancellationToken);

    public void Add(Party party) => _db.Parties.Add(party);

    public Task<VehicleType?> FindVehicleTypeAsync(Guid clientId, Guid id, CancellationToken cancellationToken) =>
        _db.VehicleTypes.FirstOrDefaultAsync(t => t.Id == id && t.ClientId == clientId, cancellationToken);

    public async Task<IReadOnlyList<VehicleType>> ListVehicleTypesAsync(Guid clientId, CancellationToken cancellationToken) =>
        await _db.VehicleTypes.Where(t => t.ClientId == clientId).ToListAsync(cancellationToken).ConfigureAwait(false);

    public void Add(VehicleType vehicleType) => _db.VehicleTypes.Add(vehicleType);

    public Task<Vehicle?> FindVehicleAsync(Guid clientId, Guid id, CancellationToken cancellationToken) =>
        _db.Vehicles.FirstOrDefaultAsync(v => v.Id == id && v.ClientId == clientId, cancellationToken);

    public Task<Vehicle?> FindVehicleByNumberAsync(Guid clientId, VehicleNumber number, CancellationToken cancellationToken) =>
        _db.Vehicles.FirstOrDefaultAsync(v => v.ClientId == clientId && v.Number == number, cancellationToken);

    public async Task<IReadOnlyList<Vehicle>> ListVehiclesAsync(Guid clientId, CancellationToken cancellationToken) =>
        await _db.Vehicles.Where(v => v.ClientId == clientId).ToListAsync(cancellationToken).ConfigureAwait(false);

    public void Add(Vehicle vehicle) => _db.Vehicles.Add(vehicle);

    public Task<Source?> FindSourceAsync(Guid clientId, Guid id, CancellationToken cancellationToken) =>
        _db.Sources.FirstOrDefaultAsync(s => s.Id == id && s.ClientId == clientId, cancellationToken);

    public async Task<IReadOnlyList<Source>> ListSourcesAsync(Guid clientId, CancellationToken cancellationToken) =>
        await _db.Sources.Where(s => s.ClientId == clientId).ToListAsync(cancellationToken).ConfigureAwait(false);

    public void Add(Source source) => _db.Sources.Add(source);

    public Task<Destination?> FindDestinationAsync(Guid clientId, Guid id, CancellationToken cancellationToken) =>
        _db.Destinations.FirstOrDefaultAsync(d => d.Id == id && d.ClientId == clientId, cancellationToken);

    public async Task<IReadOnlyList<Destination>> ListDestinationsAsync(Guid clientId, CancellationToken cancellationToken) =>
        await _db.Destinations.Where(d => d.ClientId == clientId).ToListAsync(cancellationToken).ConfigureAwait(false);

    public void Add(Destination destination) => _db.Destinations.Add(destination);

    // Slip prints
    public Task<int> CountAsync(Guid clientId, Guid weighmentId, CancellationToken cancellationToken) =>
        _db.SlipPrints.CountAsync(p => p.ClientId == clientId && p.WeighmentId == weighmentId, cancellationToken);

    public void Add(SlipPrint print) => _db.SlipPrints.Add(print);

    // Slip reset (set-based deletes skip the change tracker and its append-only guards)
    public async Task<int> DeleteAllSlipsAsync(Guid clientId, Guid siteId, CancellationToken cancellationToken)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var weighmentIds = _db.WeighmentTransactions.Where(t => t.ClientId == clientId && t.SiteId == siteId).Select(t => t.Id);
        var printIds = _db.SlipPrints.Where(p => weighmentIds.Contains(p.WeighmentId)).Select(p => p.Id);

        await _db.SyncOutbox
            .Where(o => o.ClientId == clientId && ((o.EntityType == "weighment_transaction" && weighmentIds.Contains(o.EntityId)) || (o.EntityType == "slip_print" && printIds.Contains(o.EntityId))))
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);

        // The append-only triggers are lifted only inside this transaction and recreated before commit.
        await _db.Database.ExecuteSqlRawAsync("DROP TRIGGER IF EXISTS trg_slip_prints_no_delete", cancellationToken).ConfigureAwait(false);
        await _db.Database.ExecuteSqlRawAsync("DROP TRIGGER IF EXISTS trg_weighment_transactions_no_delete", cancellationToken).ConfigureAwait(false);
        await _db.SlipPrints.Where(p => weighmentIds.Contains(p.WeighmentId)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        var removed = await _db.WeighmentTransactions.Where(t => t.ClientId == clientId && t.SiteId == siteId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await _db.SlipCounters.Where(c => c.SiteId == siteId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await _db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER IF NOT EXISTS trg_slip_prints_no_delete BEFORE DELETE ON slip_prints BEGIN SELECT RAISE(ABORT, 'slip_prints is append-only'); END;",
            cancellationToken).ConfigureAwait(false);
        await _db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER IF NOT EXISTS trg_weighment_transactions_no_delete BEFORE DELETE ON weighment_transactions BEGIN SELECT RAISE(ABORT, 'weighment transactions cannot be deleted'); END;",
            cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return removed;
    }

    // Sheet import
    public async Task<IReadOnlyList<WeighmentTransaction>> ListSiteSlipsAsync(Guid clientId, Guid siteId, CancellationToken cancellationToken) =>
        await _db.WeighmentTransactions.Where(t => t.ClientId == clientId && t.SiteId == siteId).ToListAsync(cancellationToken).ConfigureAwait(false);

    public async Task InTransactionAsync(Func<Task> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await work().ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveCopyAsync(string path, CancellationToken cancellationToken) =>
        await _db.Database.ExecuteSqlInterpolatedAsync($"VACUUM INTO {path}", cancellationToken).ConfigureAwait(false);

    public async Task SaveSafetyCopyAsync(string name, CancellationToken cancellationToken)
    {
        var connection = new SqliteConnectionStringBuilder(_db.Database.GetConnectionString());
        var folder = connection.Mode == SqliteOpenMode.Memory ? null : Path.GetDirectoryName(connection.DataSource);
        if (string.IsNullOrEmpty(folder))
        {
            return;
        }

        var path = Path.Combine(folder, "backups", name + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
        {
            await SaveCopyAsync(path, cancellationToken).ConfigureAwait(false);
        }
    }

    // Slip counters
    public async Task<SlipCounter> GetOrCreateAsync(Guid siteId, Guid installationId, string periodKey, CancellationToken cancellationToken)
    {
        var local = _db.SlipCounters.Local.FirstOrDefault(c => c.SiteId == siteId && c.InstallationId == installationId && c.PeriodKey == periodKey);
        if (local is not null)
        {
            return local;
        }

        var counter = await _db.SlipCounters
            .FirstOrDefaultAsync(c => c.SiteId == siteId && c.InstallationId == installationId && c.PeriodKey == periodKey, cancellationToken)
            .ConfigureAwait(false);

        if (counter is null)
        {
            counter = SlipCounter.Create(Entity.NewId(), siteId, installationId, periodKey);
            _db.SlipCounters.Add(counter);
        }

        return counter;
    }

    // Configuration
    async Task<ClientConfigurationProfile?> IConfigurationRepository.GetAsync(Guid clientId, CancellationToken cancellationToken)
    {
        var record = _db.ConfigurationProfiles.Local.FirstOrDefault(c => c.ClientId == clientId)
            ?? await _db.ConfigurationProfiles.FirstOrDefaultAsync(c => c.ClientId == clientId, cancellationToken).ConfigureAwait(false);
        return record is null ? null : ConfigurationJson.Deserialize(record.Json);
    }

    public void Save(ClientConfigurationProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var record = _db.ConfigurationProfiles.Local.FirstOrDefault(c => c.ClientId == profile.ClientId)
            ?? _db.ConfigurationProfiles.FirstOrDefault(c => c.ClientId == profile.ClientId);

        if (record is null)
        {
            record = new ConfigurationProfileRecord { ClientId = profile.ClientId };
            _db.ConfigurationProfiles.Add(record);
        }

        record.Revision = profile.Revision;
        record.Json = ConfigurationJson.Serialize(profile);
        record.UpdatedAtUtc = _clock.UtcNow;
    }

    // Installation identity
    async Task<InstallationIdentity?> IInstallationIdentityStore.GetAsync(CancellationToken cancellationToken)
    {
        var record = await _db.LocalInstallation.AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == LocalInstallationRecord.SingletonId, cancellationToken)
            .ConfigureAwait(false);
        return record is null ? null : new InstallationIdentity(record.ClientId, record.SiteId, record.InstallationId, record.ProvisionedAtUtc);
    }

    public void Set(InstallationIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        _db.LocalInstallation.Add(new LocalInstallationRecord
        {
            ClientId = identity.ClientId,
            SiteId = identity.SiteId,
            InstallationId = identity.InstallationId,
            ProvisionedAtUtc = identity.ProvisionedAtUtc,
        });
    }

    // Audit and outbox
    public void Add(AuditEntry entry) => _db.AuditEntries.Add(entry);

    public void Enqueue(SyncOutboxItem item) => _db.SyncOutbox.Add(item);

    // Unit of work
    public async Task SaveChangesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            Discard();
            throw new ConcurrencyException("The record was changed by another operation. Reload and try again.", ex);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteErrorCode: 19 } sqlite)
        {
            Discard();
            throw new DomainException("storage.constraint", "The change conflicts with existing data: " + sqlite.Message);
        }
        catch
        {
            Discard();
            throw;
        }
    }

    /// <summary>After a failed save, drop pending changes so a retry cannot half-apply them.</summary>
    private void Discard() => _db.ChangeTracker.Clear();
}
