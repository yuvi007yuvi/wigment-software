using Microsoft.EntityFrameworkCore;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text.Json.Nodes;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Application.Masters;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Application.Weighing;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Tenancy;
using MRF.Weighment.LocalDatabase;

namespace MRF.Weighment.CloudSync;

public enum CloudState
{
    /// <summary>No cloud account configured for this installation.</summary>
    NotConfigured = 0,

    /// <summary>Last attempt reached the cloud.</summary>
    Online = 1,

    /// <summary>The cloud could not be reached (no internet, timeout, server error); retrying.</summary>
    Offline = 2,

    /// <summary>The cloud refused this installation (wrong credentials, not registered, schema missing).</summary>
    NotAuthorized = 3,
}

public sealed record SyncSnapshot(CloudState State, DateTimeOffset? LastSuccessUtc, int Pending, int Conflicts, string? LastError)
{
    public static SyncSnapshot Initial { get; } = new(CloudState.NotConfigured, null, 0, 0, null);
}

/// <summary>
/// Uploads the local outbox to the cloud. Local operations never wait for this: weighments are
/// saved locally first (outbox written in the same transaction) and uploaded when online.
/// <list type="bullet">
/// <item>Several queued changes of one record are coalesced: its current state is sent once.</item>
/// <item>Re-sending is safe: the cloud answers "duplicate" for an identical revision.</item>
/// <item>Conflicts are never overwritten: the cloud keeps the incoming version for review and a local record notes it.</item>
/// <item>Rejected items back off exponentially (1 min doubling to 1 h); network failures retry the whole run.</item>
/// <item>Audit entries are uploaded in order after a watermark; configuration is pulled from the cloud.</item>
/// </list>
/// </summary>
public sealed partial class SyncEngine : IAsyncDisposable
{
    public const int BatchSize = 200;
    public const int MaxBatchesPerRun = 10;
    public const int MaxCommandRounds = 5;
    internal static readonly TimeSpan MaxItemBackoff = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly ICloudCredentialStore _credentials;
    private readonly Func<CloudSettings, ICloudSyncClient> _clientFactory;
    private readonly TimeProvider _time;
    private readonly ILogger<SyncEngine> _logger;
    private readonly string _appVersion;
    private readonly ICloudAccountProvisioner? _provisioner;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0);

    private CancellationTokenSource? _loop;
    private Task? _loopTask;
    private ICloudSyncClient? _client;
    private CloudSettings? _clientSettings;
    private SyncSnapshot _current = SyncSnapshot.Initial;

    public SyncEngine(
        IServiceScopeFactory scopes,
        ICloudCredentialStore credentials,
        Func<CloudSettings, ICloudSyncClient> clientFactory,
        TimeProvider time,
        ILogger<SyncEngine> logger,
        string appVersion,
        ICloudAccountProvisioner? provisioner = null)
    {
        _provisioner = provisioner;
        _scopes = scopes;
        _credentials = credentials;
        _clientFactory = clientFactory;
        _time = time;
        _logger = logger;
        _appVersion = appVersion;
    }

    public event EventHandler<SyncSnapshot>? Changed;

    public SyncSnapshot Current => Volatile.Read(ref _current);

    /// <summary>Time between automatic runs while everything is fine.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(30);

    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        _loop = new CancellationTokenSource();
        var token = _loop.Token;
        _loopTask = Task.Run(() => LoopAsync(token), CancellationToken.None);
    }

    /// <summary>Asks the background loop to run now (the "Sync now" button).</summary>
    public void RequestSync() => _wake.Release();

    /// <summary>Forget the cached client (after the credentials changed).</summary>
    public void ResetClient()
    {
        (_client as IDisposable)?.Dispose();
        _client = null;
        _clientSettings = null;
    }

    public async Task<SyncSnapshot> SyncNowAsync(CancellationToken cancellationToken = default)
    {
        await _runLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = await RunOnceAsync(cancellationToken).ConfigureAwait(false);
            Publish(snapshot);
            return snapshot;
        }
        finally
        {
            _runLock.Release();
        }
    }

    /// <summary>
    /// Signs in with <paramref name="settings"/> and sends a heartbeat, without saving anything.
    /// Returns null on success, otherwise a message for the screen.
    /// </summary>
    public async Task<string?> TestAsync(CloudSettings settings, Enrollment? enrollment = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        try
        {
            settings.EnsureValid();
            var client = _clientFactory(settings);
            try
            {
                if (enrollment is not null)
                {
                    await client.EnrollAsync(enrollment, cancellationToken).ConfigureAwait(false);
                }

                await client.HeartbeatAsync(0, _appVersion, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                (client as IDisposable)?.Dispose();
            }

            return null;
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }
        catch (CloudAuthorizationException ex)
        {
            return ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException && !cancellationToken.IsCancellationRequested)
        {
            return "Cloud unreachable: " + ex.Message;
        }
    }

    /// <summary>
    /// One-step connection from a Super Admin activation code: creates this PC's own cloud login,
    /// registers its ids with the code's one-time registration code, checks the connection and only
    /// then saves the credentials. Returns null on success, otherwise a message for the screen.
    /// </summary>
    public async Task<string?> ActivateAsync(ActivationCode code, Guid clientId, Guid siteId, Guid installationId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (_provisioner is null)
        {
            return "Automatic setup is not available in this build.";
        }

        try
        {
            var settings = await _provisioner.CreateAccountAsync(code, cancellationToken).ConfigureAwait(false);
            var error = await TestAsync(settings, new Enrollment(code.RegistrationCode, clientId, siteId, installationId), cancellationToken).ConfigureAwait(false);
            if (error is not null)
            {
                return error;
            }

            _credentials.Save(settings);
            ResetClient();
            RequestSync();
            return null;
        }
        catch (CloudAuthorizationException ex)
        {
            return ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException && !cancellationToken.IsCancellationRequested)
        {
            return "Cloud unreachable: " + ex.Message;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_loop is not null)
        {
            await _loop.CancelAsync().ConfigureAwait(false);
            try
            {
                if (_loopTask is not null)
                {
                    await _loopTask.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }

            _loop.Dispose();
        }

        ResetClient();
        _runLock.Dispose();
        _wake.Dispose();
    }

    private async Task LoopAsync(CancellationToken stop)
    {
        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            var snapshot = await SyncNowAsync(stop).ConfigureAwait(false);
            failures = snapshot.State is CloudState.Offline or CloudState.NotAuthorized ? failures + 1 : 0;

            // Back off while the cloud is unreachable (30 s doubling to 10 min); a manual request wakes us.
            var delay = failures == 0 ? Interval : TimeSpan.FromTicks(Math.Min(Interval.Ticks << Math.Min(failures, 5), TimeSpan.FromMinutes(10).Ticks));
            try
            {
                await _wake.WaitAsync(delay, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<SyncSnapshot> RunOnceAsync(CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WeighmentDbContext>();
        var status = await LoadStatusAsync(db, ct).ConfigureAwait(false);
        var identity = await db.LocalInstallation.AsNoTracking().FirstOrDefaultAsync(l => l.Id == LocalInstallationRecord.SingletonId, ct).ConfigureAwait(false);
        var settings = _credentials.Load();

        if (identity is null || settings is null)
        {
            return await SnapshotAsync(db, CloudState.NotConfigured, status, ct).ConfigureAwait(false);
        }

        var client = GetClient(settings);
        var now = _time.GetUtcNow();
        status.LastAttemptUtc = now;
        try
        {
            for (var batch = 0; batch < MaxBatchesPerRun; batch++)
            {
                if (!await UploadOutboxBatchAsync(db, client, identity, ct).ConfigureAwait(false))
                {
                    break;
                }
            }

            for (var batch = 0; batch < MaxBatchesPerRun; batch++)
            {
                if (!await UploadAuditBatchAsync(db, client, identity, status, ct).ConfigureAwait(false))
                {
                    break;
                }
            }

            await PullConfigurationAsync(db, client, identity, status, ct).ConfigureAwait(false);
            await PullLicenseAsync(db, client, identity, ct).ConfigureAwait(false);
            await ProcessCommandsAsync(scope.ServiceProvider, db, client, identity, ct).ConfigureAwait(false);
            var pending = await db.SyncOutbox.CountAsync(ct).ConfigureAwait(false);
            await client.HeartbeatAsync(pending, _appVersion, ct).ConfigureAwait(false);

            status.LastSuccessUtc = _time.GetUtcNow();
            status.LastError = null;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return await SnapshotAsync(db, CloudState.Online, status, ct).ConfigureAwait(false);
        }
        catch (CloudAuthorizationException ex)
        {
            LogRunFailed(ex, "not authorised");
            return await FailAsync(db, status, CloudState.NotAuthorized, ex.Message, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException && !ct.IsCancellationRequested)
        {
            LogRunFailed(ex, "offline");
            return await FailAsync(db, status, CloudState.Offline, "Cloud unreachable: " + ex.Message, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Uploads one batch of due outbox items. Returns true if a full batch was sent (more may be waiting).</summary>
    private async Task<bool> UploadOutboxBatchAsync(WeighmentDbContext db, ICloudSyncClient client, LocalInstallationRecord identity, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var due = await db.SyncOutbox
            .Where(o => !db.SyncDeliveries.Any(d => d.OutboxId == o.Id && d.NextAttemptAtUtc > now))
            .OrderBy(o => o.EnqueuedAtUtc)
            .Take(BatchSize)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (due.Count == 0)
        {
            return false;
        }

        // Earlier attempts of these items (tracked, so MarkRejected can update them).
        var dueIds = due.Select(o => o.Id).ToList();
        await db.SyncDeliveries.Where(d => dueIds.Contains(d.OutboxId)).LoadAsync(ct).ConfigureAwait(false);

        // Coalesce: one document per record, with its current state.
        var groups = due.GroupBy(o => (o.EntityType, o.EntityId)).ToList();
        var documents = new List<SyncDocument>();
        var sent = new Dictionary<(string, Guid), (int Revision, List<SyncOutboxItem> Items)>();
        foreach (var group in groups)
        {
            var built = await SyncPayloads.BuildAsync(db, group.Key.EntityType, group.Key.EntityId, ct).ConfigureAwait(false);
            if (built is null)
            {
                MarkRejected(db, group, $"Record not found locally or type '{group.Key.EntityType}' not syncable.", now);
                continue;
            }

            documents.Add(new SyncDocument(identity.ClientId, group.Key.EntityType, group.Key.EntityId, built.Revision, built.SiteId, built.Payload, SyncPayloads.Hash(built.Payload)));
            sent[group.Key] = (built.Revision, group.ToList());
        }

        if (documents.Count > 0)
        {
            var results = await client.UpsertAsync(documents, ct).ConfigureAwait(false);
            foreach (var result in results)
            {
                if (!sent.TryGetValue((result.EntityType, result.EntityId), out var entry))
                {
                    continue;
                }

                // Only queue items up to the revision actually sent are settled; a change made
                // while uploading stays queued for the next run.
                var settled = entry.Items.Where(i => i.Revision <= result.Revision).ToList();
                switch (result.Status)
                {
                    case SyncItemStatus.Applied or SyncItemStatus.Duplicate:
                        db.SyncOutbox.RemoveRange(settled);
                        break;
                    case SyncItemStatus.Conflict:
                        db.SyncOutbox.RemoveRange(settled);
                        db.SyncConflicts.Add(new SyncConflictRecord
                        {
                            Id = Entity.NewId(),
                            EntityType = result.EntityType,
                            EntityId = result.EntityId,
                            Revision = result.Revision,
                            Detail = result.Detail,
                            DetectedAtUtc = now,
                        });
                        break;
                    default:
                        MarkRejected(db, entry.Items, result.Detail ?? "Rejected by the cloud.", now);
                        break;
                }
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return due.Count == BatchSize;
    }

    private static void MarkRejected(WeighmentDbContext db, IEnumerable<SyncOutboxItem> items, string error, DateTimeOffset now)
    {
        foreach (var item in items)
        {
            var delivery = db.SyncDeliveries.Local.FirstOrDefault(d => d.OutboxId == item.Id);
            if (delivery is null)
            {
                delivery = new SyncDeliveryRecord { OutboxId = item.Id };
                db.SyncDeliveries.Add(delivery);
            }

            delivery.Attempts++;
            delivery.LastError = error.Length > 500 ? error[..500] : error;
            delivery.NextAttemptAtUtc = now + Backoff(delivery.Attempts);
        }
    }

    internal static TimeSpan Backoff(int attempts) =>
        TimeSpan.FromTicks(Math.Min(TimeSpan.FromMinutes(1).Ticks << Math.Min(attempts - 1, 10), MaxItemBackoff.Ticks));

    /// <summary>Audit entries in (time, id) order after the watermark. Re-sending at the boundary is harmless (duplicate).</summary>
    private static async Task<bool> UploadAuditBatchAsync(WeighmentDbContext db, ICloudSyncClient client, LocalInstallationRecord identity, SyncStatusRecord status, CancellationToken ct)
    {
        var from = status.AuditWatermarkUtc ?? DateTimeOffset.MinValue;
        var candidates = await db.AuditEntries.AsNoTracking()
            .Where(a => a.ClientId == identity.ClientId && a.OccurredAtUtc >= from)
            .OrderBy(a => a.OccurredAtUtc)
            .Take(BatchSize * 2)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var batch = candidates
            .OrderBy(a => a.OccurredAtUtc).ThenBy(a => a.Id.ToString(), StringComparer.Ordinal)
            .Where(a => a.OccurredAtUtc > from || status.AuditWatermarkId is null || string.CompareOrdinal(a.Id.ToString(), status.AuditWatermarkId.Value.ToString()) > 0)
            .Take(BatchSize)
            .ToList();
        if (batch.Count == 0)
        {
            return false;
        }

        var documents = batch.Select(a =>
        {
            var payload = SyncPayloads.ToNode(a);
            return new SyncDocument(identity.ClientId, SyncPayloads.AuditEntryType, a.Id, 1, a.SiteId, payload, SyncPayloads.Hash(payload));
        }).ToList();

        var results = await client.UpsertAsync(documents, ct).ConfigureAwait(false);
        if (results.Any(r => r.Status == SyncItemStatus.Rejected))
        {
            throw new CloudAuthorizationException("The cloud rejected audit entries: " + results.First(r => r.Status == SyncItemStatus.Rejected).Detail);
        }

        var last = batch[^1];
        status.AuditWatermarkUtc = last.OccurredAtUtc;
        status.AuditWatermarkId = last.Id;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return batch.Count == BatchSize;
    }

    /// <summary>Applies a newer configuration from the cloud, unless local changes are still waiting to upload.</summary>
    private static async Task PullConfigurationAsync(WeighmentDbContext db, ICloudSyncClient client, LocalInstallationRecord identity, SyncStatusRecord status, CancellationToken ct)
    {
        var record = await db.ConfigurationProfiles.FirstOrDefaultAsync(c => c.ClientId == identity.ClientId, ct).ConfigureAwait(false);
        var known = record?.Revision ?? 0;
        var pulled = await client.PullConfigurationAsync(known, ct).ConfigureAwait(false);
        if (pulled is null || pulled.Revision <= known)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (await db.SyncOutbox.AnyAsync(o => o.EntityType == "client_configuration", ct).ConfigureAwait(false))
        {
            // Both sides changed: keep local, record for review (never silently overwrite).
            db.SyncConflicts.Add(new SyncConflictRecord
            {
                Id = Entity.NewId(),
                EntityType = "client_configuration",
                EntityId = identity.ClientId,
                Revision = pulled.Revision,
                Detail = $"Cloud has configuration revision {pulled.Revision} while local changes (revision {known}) are still uploading.",
                DetectedAtUtc = now,
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return;
        }

        ClientConfigurationProfile profile;
        try
        {
            profile = ConfigurationJson.Deserialize(pulled.Json);
        }
        catch (DomainException)
        {
            return; // unreadable (e.g. a newer schema version): keep the current configuration
        }

        if (profile.ClientId != identity.ClientId)
        {
            return;
        }

        var previous = record?.Json;
        if (record is null)
        {
            record = new ConfigurationProfileRecord { ClientId = identity.ClientId };
            db.ConfigurationProfiles.Add(record);
        }

        record.Json = ConfigurationJson.Serialize(profile with { Revision = pulled.Revision });
        record.Revision = pulled.Revision;
        record.UpdatedAtUtc = now;
        status.ConfigurationRevisionPulled = pulled.Revision;
        db.AuditEntries.Add(new AuditEntry(Entity.NewId(), identity.ClientId, null, WellKnownUsers.CloudSync, now, AuditAction.ConfigurationChanged, "client_configuration", identity.ClientId, previous, record.Json, "Received from cloud"));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Applies the licence the Super Admin set in the cloud (status, end date, PC limit) to this PC's company.</summary>
    private static async Task PullLicenseAsync(WeighmentDbContext db, ICloudSyncClient client, LocalInstallationRecord identity, CancellationToken ct)
    {
        PulledLicense? pulled;
        try
        {
            pulled = await client.PullLicenseAsync(ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A cloud without the licence function yet must not stop the rest of the sync.
        catch (Exception ex) when (ex is not OperationCanceledException and not CloudAuthorizationException)
#pragma warning restore CA1031
        {
            return;
        }

        if (pulled is null)
        {
            return;
        }

        var local = await db.Clients.FirstOrDefaultAsync(c => c.Id == identity.ClientId, ct).ConfigureAwait(false);
        if (local is null)
        {
            return;
        }

        var status = pulled.Status?.Trim().ToLowerInvariant() switch
        {
            "active" => LicenseStatus.Active,
            "trial" => LicenseStatus.Trial,
            "expired" => LicenseStatus.Expired,
            "suspended" or "revoked" => LicenseStatus.Revoked,
            _ => local.License.Status,
        };
        var updated = new License(status, pulled.ValidUntil, pulled.MaxInstallations is >= 1 ? pulled.MaxInstallations.Value : local.License.MaxInstallations);
        if (updated == local.License || (updated.Status == LicenseStatus.Trial && updated.ValidUntil is null))
        {
            return;
        }

        var previous = System.Text.Json.JsonSerializer.Serialize(local.License);
        var now = DateTimeOffset.UtcNow;
        local.ChangeLicense(updated, now);
        db.AuditEntries.Add(new AuditEntry(Entity.NewId(), identity.ClientId, null, WellKnownUsers.CloudSync, now, AuditAction.ClientLicenseChanged, "client", identity.ClientId, previous, System.Text.Json.JsonSerializer.Serialize(updated), "Received from cloud"));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private async Task<SyncSnapshot> FailAsync(WeighmentDbContext db, SyncStatusRecord status, CloudState state, string error, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var fresh = await LoadStatusAsync(db, ct).ConfigureAwait(false);
        fresh.LastAttemptUtc = _time.GetUtcNow();
        fresh.LastError = error.Length > 500 ? error[..500] : error;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return await SnapshotAsync(db, state, fresh, ct).ConfigureAwait(false);
    }

    private static async Task<SyncStatusRecord> LoadStatusAsync(WeighmentDbContext db, CancellationToken ct)
    {
        var status = await db.SyncStatus.FirstOrDefaultAsync(s => s.Id == SyncStatusRecord.SingletonId, ct).ConfigureAwait(false);
        if (status is null)
        {
            status = new SyncStatusRecord();
            db.SyncStatus.Add(status);
        }

        return status;
    }

    private static async Task<SyncSnapshot> SnapshotAsync(WeighmentDbContext db, CloudState state, SyncStatusRecord status, CancellationToken ct) =>
        new(state, status.LastSuccessUtc, await db.SyncOutbox.CountAsync(ct).ConfigureAwait(false), await db.SyncConflicts.CountAsync(ct).ConfigureAwait(false), status.LastError);

    private ICloudSyncClient GetClient(CloudSettings settings)
    {
        if (_client is null || _clientSettings != settings)
        {
            ResetClient();
            _client = _clientFactory(settings);
            _clientSettings = settings;
        }

        return _client;
    }

    private void Publish(SyncSnapshot snapshot)
    {
        Volatile.Write(ref _current, snapshot);
        Changed?.Invoke(this, snapshot);
    }

    /// <summary>
    /// Applies requests queued by the Super Admin or by a client's portal users and reports each one back in a
    /// batch: user requests (create user, reset password, activate or deactivate), master data (vehicles, waste
    /// types, vehicle types, sources, destinations) and slip corrections (edit or delete a weighment). A user or
    /// slip request whose id is already in the audit trail was
    /// applied before its acknowledgement got through, so it is acknowledged without being applied twice;
    /// master records are skipped when they already exist. A few rounds per run keep a large upload moving.
    /// </summary>
    private static async Task ProcessCommandsAsync(IServiceProvider services, WeighmentDbContext db, ICloudSyncClient client, LocalInstallationRecord identity, CancellationToken ct)
    {
        for (var round = 0; round < MaxCommandRounds; round++)
        {
            var commands = await client.PullCommandsAsync(ct).ConfigureAwait(false);
            if (commands.Count == 0)
            {
                return;
            }

            var acks = new List<CommandAck>(commands.Count);
            foreach (var command in commands)
            {
                bool succeeded;
                string detail;
                try
                {
                    (succeeded, detail) = await ApplyOneAsync(services, db, client, identity, command, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is DomainException or ConcurrencyException or InvalidOperationException)
                {
                    succeeded = false;
                    detail = ex.Message;
                }

                acks.Add(new CommandAck(command.Id, succeeded, detail));
            }

            await client.AckCommandsAsync(acks, ct).ConfigureAwait(false);
        }
    }

    private static async Task<(bool Succeeded, string Detail)> ApplyOneAsync(IServiceProvider services, WeighmentDbContext db, ICloudSyncClient client, LocalInstallationRecord identity, CloudCommand command, CancellationToken ct)
    {
        if (command.Kind == ImportSlipsKind)
        {
            return (true, await ImportSlipsAsync(services, db, client, identity, command, ct).ConfigureAwait(false));
        }

        if (command.Kind == "create_master")
        {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in command.Payload.AsObject())
            {
                if (key != "entity" && value is JsonValue v)
                {
                    fields[key] = v.ToString();
                }
            }

            var entity = command.Payload["entity"]?.ToString() ?? string.Empty;
            var result = await services.GetRequiredService<RemoteMasterCommandHandler>()
                .ApplyAsync(identity.ClientId, identity.SiteId, identity.InstallationId, new RemoteMasterCommand(entity, fields), ct).ConfigureAwait(false);
            return (true, result);
        }

        if (command.Kind is RemoteWeighmentCommandHandler.EditKind or RemoteWeighmentCommandHandler.DeleteKind)
        {
            // The audit reason of a slip request starts with the request id and goes on with who asked and why.
            var marker = RemoteWeighmentCommandHandler.ReasonFor(command.Id) + "%";
            if (await db.AuditEntries.AnyAsync(a => a.Reason != null && EF.Functions.Like(a.Reason, marker), ct).ConfigureAwait(false))
            {
                return (true, "Already applied.");
            }

            var done = await services.GetRequiredService<RemoteWeighmentCommandHandler>()
                .ApplyAsync(identity.ClientId, identity.SiteId, identity.InstallationId, ParseWeighmentCommand(command), ct).ConfigureAwait(false);
            return (true, done);
        }

        var reason = RemoteUserCommandHandler.ReasonFor(command.Id);
        if (await db.AuditEntries.AnyAsync(a => a.Reason == reason, ct).ConfigureAwait(false))
        {
            return (true, "Already applied.");
        }

        var detail = await services.GetRequiredService<RemoteUserCommandHandler>()
            .ApplyAsync(identity.ClientId, identity.SiteId, ParseCommand(command), ct).ConfigureAwait(false);
        return (true, detail);
    }

    private const string ImportSlipsKind = "import_slips";

    /// <summary>
    /// Replaces slips from a sheet sent by the Super Admin, then removes the replaced ones from the cloud. If the
    /// connection drops after the local change, the next run finds it done and only finishes the cloud part.
    /// </summary>
    private static async Task<string> ImportSlipsAsync(IServiceProvider services, WeighmentDbContext db, ICloudSyncClient client, LocalInstallationRecord identity, CloudCommand command, CancellationToken ct)
    {
        var marker = "%" + RemoteSlipImportHandler.ReasonFor(command.Id) + "%";
        var mine = db.AuditEntries.Where(a => a.Reason != null && EF.Functions.Like(a.Reason, marker));
        var detail = "Already applied.";
        if (!await mine.AnyAsync(ct).ConfigureAwait(false))
        {
            // Its own scope: a failed import must not leave half-made changes in the sync run's context.
            await using var scope = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
            try
            {
                detail = await scope.ServiceProvider.GetRequiredService<RemoteSlipImportHandler>()
                    .ApplyAsync(identity.ClientId, identity.SiteId, identity.InstallationId, ParseSlipImport(command), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DbUpdateException or IOException or UnauthorizedAccessException or System.Data.Common.DbException)
            {
                throw new DomainException("remote.import_failed", "The PC could not save the change: " + ex.Message);
            }
        }

        var replaced = await mine.Where(a => a.Action == AuditAction.WeighmentDeleted).Select(a => (Guid)a.EntityId!).ToListAsync(ct).ConfigureAwait(false);
        if (replaced.Count > 0)
        {
            await client.PurgeReplacedSlipsAsync(command.Id, replaced, ct).ConfigureAwait(false);
        }

        return detail;
    }

    private static RemoteSlipImportCommand ParseSlipImport(CloudCommand command)
    {
        var p = command.Payload;
        if (!DateOnly.TryParseExact(p["from"]?.ToString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
            || !DateOnly.TryParseExact(p["to"]?.ToString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to)
            || p["rows"] is not JsonArray sheet)
        {
            throw new DomainException("remote.import_invalid", "The request has no dates or no sheet.");
        }

        long? first = long.TryParse(p["firstNumber"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var typed) ? typed : null;
        var rows = sheet.Select(r => r is JsonArray cells ? cells.Select(c => c?.ToString() ?? string.Empty).ToArray() : []).ToList();
        return new RemoteSlipImportCommand(command.Id, new SlipImportRequest(from, to, first, p["renumberLater"]?.ToString() == "true"), rows);
    }

    private static RemoteWeighmentCommand ParseWeighmentCommand(CloudCommand command)
    {
        var p = command.Payload;
        string Text(string key) => p[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;

        var changes = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (p["changes"] is JsonObject fields)
        {
            foreach (var (key, value) in fields)
            {
                changes[key] = value is JsonValue v ? v.ToString() : null;
            }
        }

        return new RemoteWeighmentCommand(
            command.Id,
            command.Kind,
            Guid.TryParse(Text("weighmentId"), out var weighmentId) ? weighmentId : Guid.Empty,
            p["expectedRevision"] is JsonValue r && r.TryGetValue<int>(out var revision) ? revision : -1,
            Text("reason"),
            Text("requestedBy"),
            changes);
    }

    private static RemoteUserCommand ParseCommand(CloudCommand command)
    {
        var p = command.Payload;
        string? Text(string key) => p[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
        return new RemoteUserCommand(
            command.Id,
            command.Kind,
            Text("username") ?? string.Empty,
            Text("displayName"),
            Text("role"),
            Guid.TryParse(Text("customRoleId"), out var roleId) ? roleId : null,
            Text("password"),
            p["active"] is JsonValue a && a.TryGetValue<bool>(out var active) ? active : null);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloud sync run failed ({Reason})")]
    private partial void LogRunFailed(Exception exception, string reason);
}
