using System.Net.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MRF.Weighment.Application.Abstractions;
using System.Text.Json.Nodes;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.Application.Masters;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Application.Weighing;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.CloudSync;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Weighing;
using MRF.Weighment.LocalDatabase;
using MRF.Weighment.Tests.LocalDatabase;

namespace MRF.Weighment.Tests.CloudSync;

/// <summary>
/// Sync engine against a real local SQLite database and a fake cloud. Nothing here talks to
/// Supabase: the SQL functions themselves are not exercised by these tests.
/// </summary>
public class SyncEngineTests
{
    private static readonly CloudSettings Settings = new(new Uri("https://example.supabase.co"), "anon-key", "pc1@example.com", "pw");

    private sealed class FakeCloud : ICloudSyncClient
    {
        public List<SyncDocument> Uploaded { get; } = [];

        public Func<SyncDocument, SyncItemStatus> Decide { get; set; } = _ => SyncItemStatus.Applied;

        public Exception? Fail { get; set; }

        public PulledConfiguration? Configuration { get; set; }

        public int Heartbeats { get; private set; }

        public Task<IReadOnlyList<SyncItemResult>> UpsertAsync(IReadOnlyList<SyncDocument> documents, CancellationToken cancellationToken)
        {
            if (Fail is not null)
            {
                throw Fail;
            }

            Uploaded.AddRange(documents);
            return Task.FromResult<IReadOnlyList<SyncItemResult>>(documents
                .Select(d => new SyncItemResult(d.EntityType, d.EntityId, d.Revision, Decide(d), Decide(d) == SyncItemStatus.Applied ? null : "test"))
                .ToList());
        }

        public Task<PulledConfiguration?> PullConfigurationAsync(int knownRevision, CancellationToken cancellationToken) =>
            Task.FromResult(Configuration is { } c && c.Revision > knownRevision ? c : null);

        public PulledLicense? License { get; set; }

        public Task<PulledLicense?> PullLicenseAsync(CancellationToken cancellationToken) => Task.FromResult(License);

        public List<CloudCommand> Commands { get; } = [];

        public List<(Guid Id, bool Ok, string Detail)> Acks { get; } = [];

        public int AckCalls { get; private set; }

        public Task<IReadOnlyList<CloudCommand>> PullCommandsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CloudCommand>>(Commands.Where(c => !Acks.Any(a => a.Id == c.Id)).ToList());

        public List<Guid> Purged { get; } = [];

        public Task PurgeReplacedSlipsAsync(Guid commandId, IReadOnlyList<Guid> weighmentIds, CancellationToken cancellationToken)
        {
            Purged.AddRange(weighmentIds);
            return Task.CompletedTask;
        }

        public Task AckCommandsAsync(IReadOnlyList<CommandAck> results, CancellationToken cancellationToken)
        {
            AckCalls++;
            Acks.AddRange(results.Select(r => (r.Id, r.Succeeded, r.Detail)));
            return Task.CompletedTask;
        }

        public Task HeartbeatAsync(int pendingCount, string appVersion, CancellationToken cancellationToken)
        {
            Heartbeats++;
            return Task.CompletedTask;
        }

        public List<Enrollment> Enrollments { get; } = [];

        public Task EnrollAsync(Enrollment enrollment, CancellationToken cancellationToken)
        {
            if (enrollment.Code != "GOOD-CODE")
            {
                throw new CloudAuthorizationException("registration code is invalid, used or expired");
            }

            Enrollments.Add(enrollment);
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryStore(CloudSettings? settings) : ICloudCredentialStore
    {
        public CloudSettings? Value { get; private set; } = settings;

        public CloudSettings? Load() => Value;

        public void Save(CloudSettings settings) => Value = settings;

        public void Clear() => Value = null;
    }

    private static SyncEngine Engine(LocalDbHarness h, FakeCloud cloud, CloudSettings? settings = null) =>
        new(h.Services.GetRequiredService<IServiceScopeFactory>(), new MemoryStore(settings ?? Settings), _ => cloud, TimeProvider.System, NullLogger<SyncEngine>.Instance, "test");

    private static Task<int> OutboxCountAsync(LocalDbHarness h) =>
        h.RunAsync<WeighmentDbContext, int>(db => db.SyncOutbox.CountAsync());

    [Fact]
    public async Task Without_cloud_account_nothing_is_sent_and_state_is_not_configured()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var cloud = new FakeCloud();
        await using var engine = new SyncEngine(h.Services.GetRequiredService<IServiceScopeFactory>(), new MemoryStore(null), _ => cloud, TimeProvider.System, NullLogger<SyncEngine>.Instance, "test");

        var snapshot = await engine.SyncNowAsync();

        Assert.Equal(CloudState.NotConfigured, snapshot.State);
        Assert.Empty(cloud.Uploaded);
        Assert.True(snapshot.Pending > 0);
    }

    [Fact]
    public async Task Uploads_outbox_and_audit_then_clears_the_outbox_and_sends_nothing_twice()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var pending = await OutboxCountAsync(h);
        var cloud = new FakeCloud();
        await using var engine = Engine(h, cloud);

        var snapshot = await engine.SyncNowAsync();

        Assert.Equal(CloudState.Online, snapshot.State);
        Assert.Equal(0, snapshot.Pending);
        Assert.Equal(0, await OutboxCountAsync(h));
        Assert.NotNull(snapshot.LastSuccessUtc);
        Assert.Equal(1, cloud.Heartbeats);
        Assert.True(pending > 0);
        Assert.Contains(cloud.Uploaded, d => d.EntityType == "client");
        Assert.Contains(cloud.Uploaded, d => d.EntityType == "site");
        Assert.Contains(cloud.Uploaded, d => d.EntityType == "client_configuration");
        Assert.Contains(cloud.Uploaded, d => d.EntityType == "audit_entry");
        Assert.All(cloud.Uploaded, d => Assert.Equal(h.Session.ClientId, d.ClientId));
        Assert.All(cloud.Uploaded, d => Assert.Equal(64, d.PayloadHash.Length));

        // Secrets stay on the PC.
        var user = Assert.Single(cloud.Uploaded, d => d.EntityType == "user");
        var json = user.Payload.ToJsonString();
        Assert.DoesNotContain("password", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("admin", json, StringComparison.Ordinal);

        var sent = cloud.Uploaded.Count;
        await engine.SyncNowAsync();
        Assert.Equal(sent, cloud.Uploaded.Count);
    }

    [Fact]
    public async Task Several_changes_of_one_record_are_sent_once_with_the_latest_revision()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        for (var i = 0; i < 3; i++)
        {
            var profile = await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.GetProfileAsync());
            await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.UpdateDefaultsAsync(
                profile.Defaults with { Weighment = profile.Defaults.Weighment with { AllowTareOverride = i % 2 == 0 } },
                profile.Revision,
                null));
        }

        var cloud = new FakeCloud();
        await using var engine = Engine(h, cloud);
        await engine.SyncNowAsync();

        var config = Assert.Single(cloud.Uploaded, d => d.EntityType == "client_configuration");
        Assert.Equal(4, config.Revision);
        Assert.Equal(0, await OutboxCountAsync(h));
    }

    [Fact]
    public async Task Conflict_is_recorded_locally_and_not_retried()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var cloud = new FakeCloud { Decide = d => d.EntityType == "site" ? SyncItemStatus.Conflict : SyncItemStatus.Applied };
        await using var engine = Engine(h, cloud);

        var snapshot = await engine.SyncNowAsync();

        Assert.Equal(1, snapshot.Conflicts);
        Assert.Equal(0, snapshot.Pending);
        var conflict = await h.RunAsync<WeighmentDbContext, SyncConflictRecord>(db => db.SyncConflicts.SingleAsync());
        Assert.Equal("site", conflict.EntityType);
        Assert.Equal(h.Session.SiteId, conflict.EntityId);
    }

    [Fact]
    public async Task Rejected_item_stays_queued_with_backoff_and_is_not_resent_immediately()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var cloud = new FakeCloud { Decide = d => d.EntityType == "installation" ? SyncItemStatus.Rejected : SyncItemStatus.Applied };
        await using var engine = Engine(h, cloud);

        var snapshot = await engine.SyncNowAsync();

        Assert.Equal(1, snapshot.Pending);
        var item = await h.RunAsync<WeighmentDbContext, SyncDeliveryRecord>(db => db.SyncDeliveries.SingleAsync());
        Assert.Equal((await h.RunAsync<WeighmentDbContext, SyncOutboxItem>(db => db.SyncOutbox.SingleAsync())).Id, item.OutboxId);
        Assert.Equal(1, item.Attempts);
        Assert.Equal("test", item.LastError);
        Assert.True(item.NextAttemptAtUtc > DateTimeOffset.UtcNow.AddSeconds(30));

        var before = cloud.Uploaded.Count(d => d.EntityType == "installation");
        await engine.SyncNowAsync();
        Assert.Equal(before, cloud.Uploaded.Count(d => d.EntityType == "installation"));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 8)]
    [InlineData(50, 60)]
    public void Item_backoff_doubles_up_to_one_hour(int attempts, int expectedMinutes) =>
        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), SyncEngine.Backoff(attempts));

    [Fact]
    public async Task Network_failure_goes_offline_and_keeps_everything_queued()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var pending = await OutboxCountAsync(h);
        var cloud = new FakeCloud { Fail = new HttpRequestException("No such host is known.") };
        await using var engine = Engine(h, cloud);

        var snapshot = await engine.SyncNowAsync();

        Assert.Equal(CloudState.Offline, snapshot.State);
        Assert.Equal(pending, snapshot.Pending);
        Assert.Contains("No such host", snapshot.LastError, StringComparison.Ordinal);

        cloud.Fail = null;
        var recovered = await engine.SyncNowAsync();
        Assert.Equal(CloudState.Online, recovered.State);
        Assert.Equal(0, recovered.Pending);
        Assert.Null(recovered.LastError);
    }

    [Fact]
    public async Task Test_with_registration_code_enrolls_before_the_heartbeat()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var cloud = new FakeCloud();
        await using var engine = Engine(h, cloud);
        var enrollment = new Enrollment("GOOD-CODE", h.Session.ClientId, h.Session.SiteId, h.Session.InstallationId);

        Assert.Null(await engine.TestAsync(Settings, enrollment));
        Assert.Equal(enrollment, Assert.Single(cloud.Enrollments));
        Assert.Equal(1, cloud.Heartbeats);

        var error = await engine.TestAsync(Settings, enrollment with { Code = "USED-CODE" });
        Assert.Contains("invalid, used or expired", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refused_installation_shows_not_authorised()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var cloud = new FakeCloud { Fail = new CloudAuthorizationException("refused") };
        await using var engine = Engine(h, cloud);

        Assert.Equal(CloudState.NotAuthorized, (await engine.SyncNowAsync()).State);
    }

    [Fact]
    public async Task Newer_configuration_from_the_cloud_is_applied_and_audited()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var cloud = new FakeCloud();
        await using var engine = Engine(h, cloud);
        await engine.SyncNowAsync(); // upload local state first

        var profile = await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.GetProfileAsync());
        var cloudProfile = profile with
        {
            Revision = profile.Revision + 5,
            Defaults = profile.Defaults with { Weighment = profile.Defaults.Weighment with { AllowTareOverride = !profile.Defaults.Weighment.AllowTareOverride } },
        };
        cloud.Configuration = new PulledConfiguration(cloudProfile.Revision, ConfigurationJson.Serialize(cloudProfile));

        await engine.SyncNowAsync();

        var applied = await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.GetProfileAsync());
        Assert.Equal(cloudProfile.Revision, applied.Revision);
        Assert.Equal(cloudProfile.Defaults.Weighment.AllowTareOverride, applied.Defaults.Weighment.AllowTareOverride);
        Assert.True(await h.RunAsync<WeighmentDbContext, bool>(db => db.AuditEntries.AnyAsync(a => a.Action == AuditAction.ConfigurationChanged && a.Reason == "Received from cloud")));

        // Applying it does not queue an upload back to the cloud.
        Assert.Equal(0, await OutboxCountAsync(h));
    }

    [Fact]
    public async Task Licence_set_in_the_cloud_reaches_the_pc()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var cloud = new FakeCloud { License = new PulledLicense("active", new DateOnly(2027, 12, 14), 5) };
        await using var engine = Engine(h, cloud);

        await engine.SyncNowAsync();

        var license = await h.RunAsync<WeighmentDbContext, MRF.Weighment.Domain.Tenancy.License>(async db => (await db.Clients.AsNoTracking().SingleAsync()).License);
        Assert.Equal(new DateOnly(2027, 12, 14), license.ValidUntil);
        Assert.Equal(5, license.MaxInstallations);
        Assert.Equal(MRF.Weighment.Domain.Tenancy.LicenseStatus.Active, license.Status);
        Assert.True(await h.RunAsync<WeighmentDbContext, bool>(db => db.AuditEntries.AnyAsync(a => a.Action == AuditAction.ClientLicenseChanged && a.Reason == "Received from cloud")));
    }

    [Fact]
    public async Task Cloud_configuration_does_not_overwrite_local_changes_still_uploading()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var profile = await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.GetProfileAsync());
        var cloud = new FakeCloud
        {
            Decide = d => d.EntityType == "client_configuration" ? SyncItemStatus.Rejected : SyncItemStatus.Applied,
            Configuration = new PulledConfiguration(profile.Revision + 3, ConfigurationJson.Serialize(profile with { Revision = profile.Revision + 3 })),
        };
        await using var engine = Engine(h, cloud);

        var snapshot = await engine.SyncNowAsync();

        Assert.Equal(profile.Revision, (await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.GetProfileAsync())).Revision);
        Assert.Equal(1, snapshot.Conflicts);
    }

    // ---- Super Admin user requests ----
    private static CloudCommand Command(string kind, JsonObject payload) => new(Guid.NewGuid(), kind, payload);

    private static JsonObject Create(string username, string password = "Temp-pass-4242") =>
        new() { ["username"] = username, ["displayName"] = "Gate " + username, ["role"] = "Operator", ["password"] = password };

    [Fact]
    public async Task Super_admin_create_request_makes_a_user_who_must_change_the_temporary_password()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var cloud = new FakeCloud();
        var command = Command("create_user", Create("gate1"));
        cloud.Commands.Add(command);
        await using var engine = Engine(h, cloud);

        await engine.SyncNowAsync();

        var ack = Assert.Single(cloud.Acks);
        Assert.True(ack.Ok, ack.Detail);
        var user = await h.RunAsync<UserManagementService, IReadOnlyList<UserSummary>>(u => u.ListAsync());
        var created = Assert.Single(user, x => x.Username == "gate1");
        Assert.Equal(UserRole.Operator, created.Role);
        Assert.True(created.MustChangePassword);
        Assert.True((await h.SignInAsync("gate1", "Temp-pass-4242")).MustChangePassword);

        // Audited as the cloud sync service with the request id, so it can be traced.
        Assert.True(await h.RunAsync<WeighmentDbContext, bool>(db => db.AuditEntries.AnyAsync(a => a.Reason == RemoteUserCommandHandler.ReasonFor(command.Id))));
    }

    [Fact]
    public async Task A_request_is_applied_once_even_if_its_acknowledgement_did_not_get_through()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var cloud = new FakeCloud();
        cloud.Commands.Add(Command("create_user", Create("gate1")));
        await using var engine = Engine(h, cloud);

        await engine.SyncNowAsync();
        cloud.Acks.Clear(); // the cloud never recorded the acknowledgement, so it offers the request again
        await engine.SyncNowAsync();

        var ack = Assert.Single(cloud.Acks);
        Assert.True(ack.Ok);
        Assert.Equal("Already applied.", ack.Detail);
        Assert.Single(await h.RunAsync<UserManagementService, IReadOnlyList<UserSummary>>(u => u.ListAsync()), x => x.Username == "gate1");
    }

    [Fact]
    public async Task Requests_that_cannot_be_applied_are_reported_back_with_the_reason()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var cloud = new FakeCloud();
        cloud.Commands.Add(Command("create_user", Create(LocalDbHarness.AdminUsername)));      // username taken
        cloud.Commands.Add(Command("create_user", Create("weak1", "short")));                   // password too weak
        cloud.Commands.Add(Command("reset_password", new JsonObject { ["username"] = "nobody", ["password"] = "Temp-pass-4242" }));
        cloud.Commands.Add(Command("set_active", new JsonObject { ["username"] = LocalDbHarness.AdminUsername, ["active"] = false })); // last admin
        cloud.Commands.Add(Command("create_user", new JsonObject { ["username"] = "boss1", ["role"] = "SuperAdmin", ["password"] = "Temp-pass-4242" }));
        await using var engine = Engine(h, cloud);

        await engine.SyncNowAsync();

        Assert.Equal(5, cloud.Acks.Count);
        Assert.All(cloud.Acks, a => Assert.False(a.Ok));
        Assert.Contains("already exists", cloud.Acks[0].Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("last active Client Admin", cloud.Acks[3].Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(await h.RunAsync<UserManagementService, IReadOnlyList<UserSummary>>(u => u.ListAsync()), x => x.Username is "weak1" or "boss1");
    }

    [Fact]
    public async Task Super_admin_can_reset_a_password_and_deactivate_then_reactivate_a_user()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await h.RunAsync<UserManagementService, UserSummary>(u => u.CreateAsync(new CreateUserCommand("gate1", "Gate", UserRole.Operator, [], "old-password-1")));
        var cloud = new FakeCloud();
        await using var engine = Engine(h, cloud);

        cloud.Commands.Add(Command("reset_password", new JsonObject { ["username"] = "gate1", ["password"] = "New-temp-pass-9" }));
        cloud.Commands.Add(Command("set_active", new JsonObject { ["username"] = "gate1", ["active"] = false }));
        await engine.SyncNowAsync();
        Assert.All(cloud.Acks, a => Assert.True(a.Ok, a.Detail));
        await Assert.ThrowsAsync<AuthenticationFailedException>(() => h.SignInAsync("gate1", "New-temp-pass-9")); // inactive

        cloud.Commands.Add(Command("set_active", new JsonObject { ["username"] = "gate1", ["active"] = true }));
        await engine.SyncNowAsync();
        Assert.True((await h.SignInAsync("gate1", "New-temp-pass-9")).MustChangePassword);
        await Assert.ThrowsAsync<AuthenticationFailedException>(() => h.SignInAsync("gate1", "old-password-1"));
    }

    [Fact]
    public async Task A_sheet_from_the_super_admin_replaces_the_day_once_and_clears_the_old_cloud_copies()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        h.Clock.UtcNow = new DateTimeOffset(2026, 3, 2, 10, 0, 0, TimeSpan.Zero);
        var old = await h.RunAsync<WeighmentService, WeighmentSummary>(w => w.StartAsync(new StartWeighmentCommand(
            WeighmentDirection.Inward, WeighmentSequence.GrossFirst, "MH12AB1234", h.MaterialId, null, null, null, null,
            new CapturedWeight(9_000m, WeightCaptureMode.Automatic, WasStable: true))));
        h.Clock.UtcNow = new DateTimeOffset(2026, 3, 10, 0, 0, 0, TimeSpan.Zero);

        static JsonArray Cells(params string[] cells) => new(cells.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray());
        var cloud = new FakeCloud();
        cloud.Commands.Add(Command("import_slips", new JsonObject
        {
            ["from"] = "2026-03-02",
            ["to"] = "2026-03-02",
            ["renumberLater"] = false,
            ["rows"] = new JsonArray(
                Cells("Weigh slip no", "Vehicle no", "Customer Name", "Material", "Vehicle Type", "Wt1", "Date1", "Time1", "Wt2", "Date2", "Time2", "NetWt"),
                Cells("1", "CH-3238", "Circle 1", "SOLID WASTE", "Tractor", "4000", "46083", "09:00", "3000", "46083", "09:10", "1000")),
        }));
        await using var engine = Engine(h, cloud);

        await engine.SyncNowAsync();
        var first = Assert.Single(cloud.Acks);
        Assert.True(first.Ok, first.Detail);
        Assert.Contains("Removed 1, added 1", first.Detail, StringComparison.Ordinal);
        Assert.Equal([old.Id], cloud.Purged);

        cloud.Acks.Clear(); // the acknowledgement was lost, so the cloud offers the request again
        cloud.Purged.Clear();
        await engine.SyncNowAsync();

        Assert.True(Assert.Single(cloud.Acks).Ok);
        Assert.Equal([old.Id], cloud.Purged);
        var slip = Assert.Single(await h.RunAsync<WeighmentDbContext, List<WeighmentTransaction>>(db => db.WeighmentTransactions.ToListAsync()));
        Assert.NotEqual(old.Id, slip.Id);
    }

    [Fact]
    public async Task Create_request_can_use_a_custom_role_defined_on_the_pc()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var roleId = await h.RunAsync<RoleManagementService, Guid>(r => r.SaveCustomAsync(null, "Gate Supervisor", UserRole.Supervisor, [Permission.CreateWeighment, Permission.PrintSlip]));
        var cloud = new FakeCloud();
        var payload = Create("gate2");
        payload.Remove("role");
        payload["customRoleId"] = roleId.ToString();
        cloud.Commands.Add(Command("create_user", payload));
        cloud.Commands.Add(Command("create_user", new JsonObject { ["username"] = "gate3", ["customRoleId"] = Guid.NewGuid().ToString(), ["password"] = "Temp-pass-4242" }));
        await using var engine = Engine(h, cloud);

        await engine.SyncNowAsync();

        Assert.True(cloud.Acks[0].Ok, cloud.Acks[0].Detail);
        Assert.False(cloud.Acks[1].Ok); // role not on this PC yet
        var signedIn = await h.SignInAsync("gate2", "Temp-pass-4242");
        Assert.Equal("Gate Supervisor", signedIn.RoleName);
    }

    // ---- One-step activation ----
    private sealed class FakeProvisioner(CloudSettings? settings, string? failure = null) : ICloudAccountProvisioner
    {
        public int Calls { get; private set; }

        public Task<CloudSettings> CreateAccountAsync(ActivationCode code, CancellationToken cancellationToken)
        {
            Calls++;
            return failure is not null ? throw new CloudAuthorizationException(failure) : Task.FromResult(settings!);
        }
    }

    private static readonly ActivationCode Activation = new(new Uri("https://example.supabase.co"), "anon-key", "GOOD-CODE", "admin@example.org");

    [Fact]
    public async Task Activation_creates_the_login_registers_the_pc_and_saves_the_credentials()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var identity = await h.ProvisionAsync();
        var store = new MemoryStore(null);
        var cloud = new FakeCloud();
        var provisioner = new FakeProvisioner(Settings);
        await using var engine = new SyncEngine(h.Services.GetRequiredService<IServiceScopeFactory>(), store, _ => cloud, TimeProvider.System, NullLogger<SyncEngine>.Instance, "test", provisioner);

        var error = await engine.ActivateAsync(Activation, identity.ClientId, identity.SiteId, identity.InstallationId);

        Assert.Null(error);
        Assert.Equal(1, provisioner.Calls);
        Assert.Equal(Settings, store.Value);
        Assert.Equal(1, cloud.Heartbeats);
        var enrolled = Assert.Single(cloud.Enrollments);
        Assert.Equal(("GOOD-CODE", identity.ClientId, identity.SiteId, identity.InstallationId), (enrolled.Code, enrolled.ClientId, enrolled.SiteId, enrolled.InstallationId));
    }

    [Fact]
    public async Task A_failed_activation_saves_nothing_and_says_why()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var identity = await h.ProvisionAsync();

        var store1 = new MemoryStore(null);
        await using var noAccount = new SyncEngine(h.Services.GetRequiredService<IServiceScopeFactory>(), store1, _ => new FakeCloud(), TimeProvider.System, NullLogger<SyncEngine>.Instance, "test", new FakeProvisioner(null, "waiting for email confirmation"));
        Assert.Contains("email confirmation", await noAccount.ActivateAsync(Activation, identity.ClientId, identity.SiteId, identity.InstallationId), StringComparison.Ordinal);
        Assert.Null(store1.Value);

        var store2 = new MemoryStore(null);
        var badCode = new FakeCloud();
        await using var rejected = new SyncEngine(h.Services.GetRequiredService<IServiceScopeFactory>(), store2, _ => badCode, TimeProvider.System, NullLogger<SyncEngine>.Instance, "test", new FakeProvisioner(Settings));
        Assert.Contains("invalid, used or expired", await rejected.ActivateAsync(Activation with { RegistrationCode = "WRONG" }, identity.ClientId, identity.SiteId, identity.InstallationId), StringComparison.Ordinal);
        Assert.Null(store2.Value);
    }

    // ---- Super Admin master data ----
    private static CloudCommand Master(string entity, params (string Key, string Value)[] fields)
    {
        var payload = new JsonObject { ["entity"] = entity };
        foreach (var (key, value) in fields)
        {
            payload[key] = value;
        }

        return new CloudCommand(Guid.NewGuid(), "create_master", payload);
    }

    [Fact]
    public async Task Super_admin_master_records_are_added_with_the_apps_own_rules_and_queued_for_upload()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var cloud = new FakeCloud();
        cloud.Commands.AddRange(
        [
            Master("vehicle", ("number", "up 85 ab 1234"), ("type", "Tipper"), ("driver", "Ramesh"), ("tareKg", "9870")),
            Master("material", ("name", "Wet waste"), ("category", "Organic")),
            Master("vehicle_type", ("name", "Compactor"), ("defaultTareKg", "7000")),
            Master("source", ("name", "Ward 12"), ("location", "North")),
            Master("destination", ("code", "MRF1"), ("name", "MRF line 1"), ("isDefault", "yes")),
        ]);
        await using var engine = Engine(h, cloud);

        await engine.SyncNowAsync();

        Assert.Equal(5, cloud.Acks.Count);
        Assert.All(cloud.Acks, a => Assert.True(a.Ok, a.Detail));
        var vehicles = await h.RunAsync<FleetService, IReadOnlyList<VehicleSummary>>(f => f.ListVehiclesAsync(false));
        var vehicle = Assert.Single(vehicles);
        Assert.Equal(("UP85AB1234", "Tipper", 9870m), (vehicle.Number, vehicle.VehicleTypeName, vehicle.StoredTareKg));
        Assert.Contains(await h.RunAsync<FleetService, IReadOnlyList<VehicleTypeSummary>>(f => f.ListVehicleTypesAsync(false)), t => t.Name == "Compactor" && t.DefaultTareKg == 7000m);
        Assert.Contains(await h.RunAsync<MasterDataService, IReadOnlyList<MaterialSummary>>(m => m.ListMaterialsAsync()), m => m.Name == "Wet waste" && m.Category == "Organic");
        Assert.Contains(await h.RunAsync<FleetService, IReadOnlyList<SourceSummary>>(f => f.ListSourcesAsync(false)), x => x.Name == "Ward 12");
        Assert.Contains(await h.RunAsync<FleetService, IReadOnlyList<DestinationSummary>>(f => f.ListDestinationsAsync(false)), d => d.Code == "MRF1" && d.IsDefault);

        // They are audited as the cloud sync service and queued to upload like any other change.
        Assert.True(await OutboxCountAsync(h) > 0);
        Assert.True(await h.RunAsync<WeighmentDbContext, bool>(db => db.AuditEntries.AnyAsync(a => a.UserId == MRF.Weighment.Domain.Security.WellKnownUsers.CloudSync && a.Action == AuditAction.MasterCreated)));
    }

    [Fact]
    public async Task Sending_the_same_record_again_is_harmless_and_bad_records_are_reported()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var cloud = new FakeCloud();
        cloud.Commands.Add(Master("vehicle", ("number", "UP85AB1234"), ("type", "Tipper")));
        await using var engine = Engine(h, cloud);
        await engine.SyncNowAsync();

        cloud.Commands.Add(Master("vehicle", ("number", "UP-85-AB-1234"), ("type", "Tipper")));          // same vehicle, other formatting
        cloud.Commands.Add(Master("vehicle", ("number", "UP85CD0001"), ("tareKg", "abc")));                // bad weight
        cloud.Commands.Add(Master("vehicle", ("number", "!!"), ("type", "Tipper")));                       // bad number
        cloud.Commands.Add(Master("tractor", ("name", "x")));                                              // unknown record type
        await engine.SyncNowAsync();

        Assert.Equal(5, cloud.Acks.Count);
        Assert.True(cloud.Acks[0].Ok);
        Assert.True(cloud.Acks[1].Ok);
        Assert.Equal("Already on this PC.", cloud.Acks[1].Detail);
        Assert.False(cloud.Acks[2].Ok);
        Assert.Contains("weight", cloud.Acks[2].Detail, StringComparison.OrdinalIgnoreCase);
        Assert.False(cloud.Acks[3].Ok);
        Assert.False(cloud.Acks[4].Ok);
        Assert.Contains("Unknown record type", cloud.Acks[4].Detail, StringComparison.Ordinal);
        Assert.Single(await h.RunAsync<FleetService, IReadOnlyList<VehicleSummary>>(f => f.ListVehiclesAsync(false)));
    }

    [Fact]
    public async Task A_large_sheet_is_applied_in_batches_with_one_acknowledgement_call_per_round()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var cloud = new FakeCloud();
        for (var i = 0; i < 120; i++)
        {
            cloud.Commands.Add(Master("vehicle", ("number", $"UP85AB{i:0000}"), ("type", "Tipper")));
        }

        await using var engine = Engine(h, cloud);
        await engine.SyncNowAsync();

        Assert.Equal(120, cloud.Acks.Count);
        Assert.All(cloud.Acks, a => Assert.True(a.Ok, a.Detail));
        Assert.Equal(120, (await h.RunAsync<FleetService, IReadOnlyList<VehicleSummary>>(f => f.ListVehiclesAsync(false))).Count);
        Assert.Equal(1, cloud.AckCalls);
    }

    // ---- Client portal slip corrections ----
    private static async Task<WeighmentSummary> CompletedSlipAsync(LocalDbHarness h)
    {
        var opened = await h.RunAsync<WeighmentService, WeighmentSummary>(w => w.StartAsync(new StartWeighmentCommand(
            WeighmentDirection.Inward, WeighmentSequence.GrossFirst, "MH12AB1234", h.MaterialId, null, "Ramesh", null, "note",
            new CapturedWeight(12_000m, WeightCaptureMode.Automatic, WasStable: true))));
        return await h.RunAsync<WeighmentService, WeighmentSummary>(w => w.CompleteAsync(
            new CompleteWeighmentCommand(opened.Id, opened.Revision, new CapturedWeight(7_000m, WeightCaptureMode.Automatic, WasStable: true))));
    }

    private static CloudCommand SlipRequest(string kind, WeighmentSummary slip, JsonObject? changes = null, int? revision = null)
    {
        var payload = new JsonObject
        {
            ["weighmentId"] = slip.Id.ToString(),
            ["expectedRevision"] = revision ?? slip.Revision,
            ["slip"] = slip.SlipNumber,
            ["reason"] = "Wrong driver",
            ["requestedBy"] = "maria",
        };
        if (changes is not null)
        {
            payload["changes"] = changes;
        }

        return new CloudCommand(Guid.NewGuid(), kind, payload);
    }

    [Fact]
    public async Task A_portal_edit_request_is_applied_on_the_pc_acknowledged_and_never_applied_twice()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var slip = await CompletedSlipAsync(h);
        var cloud = new FakeCloud();
        cloud.Commands.Add(SlipRequest("edit_weighment", slip, new JsonObject { ["driverName"] = "Suresh", ["remarks"] = null, ["grossKg"] = 12_500.5m }));
        await using var engine = Engine(h, cloud);

        await engine.SyncNowAsync();

        var ack = Assert.Single(cloud.Acks);
        Assert.True(ack.Ok, ack.Detail);
        var t = await h.RunAsync<WeighmentDbContext, WeighmentTransaction>(db => db.WeighmentTransactions.AsNoTracking().SingleAsync());
        Assert.Equal(("Suresh", null, 12_500.5m, slip.Revision + 1), (t.DriverName, t.Remarks, t.GrossReading!.Weight.Kilograms, t.Revision));

        // The acknowledgement did not get through: the cloud offers the same request again.
        cloud.Acks.Clear();
        await engine.SyncNowAsync();

        var again = Assert.Single(cloud.Acks);
        Assert.True(again.Ok);
        Assert.Equal("Already applied.", again.Detail);
        Assert.Equal(1, await h.RunAsync<WeighmentDbContext, int>(db => db.AuditEntries.CountAsync(a => a.Action == AuditAction.WeighmentAmended)));
        Assert.Equal(slip.Revision + 1, (await h.RunAsync<WeighmentDbContext, WeighmentTransaction>(db => db.WeighmentTransactions.AsNoTracking().SingleAsync())).Revision);
    }

    [Fact]
    public async Task A_portal_delete_request_removes_the_slip_and_a_stale_or_unknown_request_is_reported()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var slip = await CompletedSlipAsync(h);
        var cloud = new FakeCloud();
        var stale = SlipRequest("delete_weighment", slip, revision: slip.Revision - 1);
        var real = SlipRequest("delete_weighment", slip);
        cloud.Commands.AddRange([stale, real]);
        await using var engine = Engine(h, cloud);

        await engine.SyncNowAsync();

        Assert.Equal(2, cloud.Acks.Count);
        var staleAck = cloud.Acks.Single(a => a.Id == stale.Id);
        Assert.False(staleAck.Ok);
        Assert.Contains("changed on the PC", staleAck.Detail, StringComparison.Ordinal);
        Assert.True(cloud.Acks.Single(a => a.Id == real.Id).Ok);
        Assert.Empty(await h.RunAsync<WeighmentDbContext, List<WeighmentTransaction>>(db => db.WeighmentTransactions.ToListAsync()));

        // A lost acknowledgement for the delete is answered as done, not as "slip not found".
        cloud.Acks.Clear();
        cloud.Commands.Clear();
        cloud.Commands.Add(real);
        await engine.SyncNowAsync();
        var again = Assert.Single(cloud.Acks);
        Assert.True(again.Ok);
        Assert.Equal("Already applied.", again.Detail);
    }

    [Fact]
    public async Task A_portal_request_with_a_bad_field_is_refused_with_the_reason()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var slip = await CompletedSlipAsync(h);
        var cloud = new FakeCloud();
        cloud.Commands.Add(SlipRequest("edit_weighment", slip, new JsonObject { ["grossKg"] = 100m }));   // gross below the tare
        await using var engine = Engine(h, cloud);

        await engine.SyncNowAsync();

        var ack = Assert.Single(cloud.Acks);
        Assert.False(ack.Ok);
        Assert.Contains("less than tare", ack.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(slip.Revision, (await h.RunAsync<WeighmentDbContext, WeighmentTransaction>(db => db.WeighmentTransactions.AsNoTracking().SingleAsync())).Revision);
    }
}
