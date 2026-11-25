using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Application.Tenancy;
using MRF.Weighment.Application.Weighing;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Tenancy;
using MRF.Weighment.Domain.Weighing;
using MRF.Weighment.LocalDatabase;

namespace MRF.Weighment.Tests.LocalDatabase;

/// <summary>End-to-end tests against a real (in-memory) SQLite database with the real migration applied.</summary>
public class LocalDatabaseTests
{
    private static StartWeighmentCommand Start(Guid materialId, decimal kg, string vehicle = "MH12AB1234") =>
        new(WeighmentDirection.Inward, null, vehicle, materialId, null, null, null, null, new CapturedWeight(kg, WeightCaptureMode.Manual, false));

    [Fact]
    public async Task Migration_creates_schema_with_no_pending_changes()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.False(db.Database.HasPendingModelChanges(), "The model has changes not captured in a migration.");
        });
    }

    [Fact]
    public async Task Provisioning_persists_identity_and_survives_restart()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var identity = await h.ProvisionAsync();

        // A new provider over the same database simulates restarting the app.
        await h.RunAsync<IInstallationIdentityStore>(async store => Assert.Equal(identity, await store.GetAsync(default)));
        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            Assert.Equal(1, await db.Clients.CountAsync());
            Assert.Equal("ACME", (await db.Clients.SingleAsync()).Code);
            Assert.Equal(5, await db.AuditEntries.CountAsync());
            Assert.Equal(UserRole.ClientAdmin, (await db.Users.SingleAsync()).Role);
        });
    }

    [Fact]
    public async Task Provisioning_twice_is_refused()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAsync();
        var ex = await Assert.ThrowsAsync<DomainException>(() => h.ProvisionAsync());
        Assert.Equal("installation.already_provisioned", ex.Code);
    }

    [Fact]
    public async Task Weighment_round_trips_with_exact_weights_and_sequential_slips()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        h.Clock.UtcNow = new DateTimeOffset(2026, 3, 1, 8, 0, 0, TimeSpan.Zero);

        var first = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(Start(h.MaterialId, 24_560.125m)));
        var second = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(Start(h.MaterialId, 18_000m, "KA01X9")));
        h.Clock.UtcNow = h.Clock.UtcNow.AddMinutes(35);
        var done = await h.RunAsync<WeighmentService, WeighmentSummary>(s =>
            s.CompleteAsync(new CompleteWeighmentCommand(first.Id, first.Revision, new CapturedWeight(9_870.005m, WeightCaptureMode.Manual, false))));

        Assert.Equal("S1/2026/A1/00001", first.SlipNumber);
        Assert.Equal("S1/2026/A1/00002", second.SlipNumber);
        Assert.Equal(14_690.120m, done.NetKg);

        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            var tx = await db.WeighmentTransactions.SingleAsync(t => t.Id == first.Id);
            Assert.Equal(WeighmentStatus.Completed, tx.Status);
            Assert.Equal(24_560.125m, tx.FirstReading.Weight.Kilograms);
            Assert.Equal(9_870.005m, tx.SecondReading!.Weight.Kilograms);
            Assert.Equal(14_690.120m, tx.NetWeight!.Value.Kilograms);
            Assert.Equal(VehicleNumber.Parse("mh 12 ab 1234"), tx.VehicleNumber);
            Assert.Equal(new DateTimeOffset(2026, 3, 1, 8, 35, 0, TimeSpan.Zero), tx.SecondReading.CapturedAtUtc);

            var open = await db.WeighmentTransactions.SingleAsync(t => t.Id == second.Id);
            Assert.Null(open.SecondReading);

            Assert.Equal(3, await db.SyncOutbox.CountAsync(o => o.EntityType == WeighmentService.EntityType));
            Assert.Equal(2L, (await db.SlipCounters.SingleAsync()).LastValue);
        });
    }

    [Fact]
    public async Task Slip_counter_is_only_consumed_when_the_weighment_is_saved()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();

        // Allocate without saving: the increment is discarded with the scope.
        await h.RunAsync<ISlipNumberAllocator>(a => a.AllocateAsync(h.Session.SiteId, new DateOnly(2026, 1, 1), default));

        var tx = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(Start(h.MaterialId, 10_000m)));
        Assert.EndsWith("/00001", tx.SlipNumber, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Slip_sequence_resets_per_configured_period_in_site_time_zone()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAsync(timeZone: "India Standard Time");
        await h.SignInAsync(LocalDbHarness.AdminUsername, LocalDbHarness.AdminPassword);

        h.Clock.UtcNow = new DateTimeOffset(2026, 12, 31, 18, 0, 0, TimeSpan.Zero); // 23:30 IST, still 2026
        var a = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(Start(h.MaterialId, 10_000m, "AA11")));
        h.Clock.UtcNow = new DateTimeOffset(2026, 12, 31, 19, 0, 0, TimeSpan.Zero); // 00:30 IST, 2027
        var b = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(Start(h.MaterialId, 10_000m, "BB22")));

        Assert.Equal("S1/2026/A1/00001", a.SlipNumber);
        Assert.Equal("S1/2027/A1/00001", b.SlipNumber);
    }

    [Fact]
    public async Task Audit_rows_cannot_be_updated_or_deleted_even_with_raw_sql()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAsync();

        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("UPDATE audit_entries SET reason = 'tampered'"));
            await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM audit_entries"));
            Assert.Equal(5, await db.AuditEntries.CountAsync());
            Assert.DoesNotContain(await db.AuditEntries.Select(a => a.Reason).ToListAsync(), r => r == "tampered");
        });
    }

    [Fact]
    public async Task Weighments_cannot_be_deleted()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var tx = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(Start(h.MaterialId, 10_000m)));

        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            db.WeighmentTransactions.Remove(await db.WeighmentTransactions.SingleAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        });
        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM weighment_transactions"));
            Assert.Equal(1, await db.WeighmentTransactions.CountAsync(t => t.Id == tx.Id));
        });
    }

    [Fact]
    public async Task Concurrent_edits_of_same_site_are_detected()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var site = (await h.RunAsync<SiteManagementService, IReadOnlyList<SiteSummary>>(s => s.ListAsync())).Single();
        var address = new PostalAddress("New", null, "City", null, null, "India");

        await h.RunAsync<SiteManagementService, SiteSummary>(s => s.UpdateAsync(new UpdateSiteCommand(site.Id, site.Revision, "Renamed once", address, "UTC")));

        // Second editor still holds the old revision.
        await Assert.ThrowsAsync<ConcurrencyException>(() =>
            h.RunAsync<SiteManagementService, SiteSummary>(s => s.UpdateAsync(new UpdateSiteCommand(site.Id, site.Revision, "Renamed twice", address, "UTC"))));
    }

    [Fact]
    public async Task Configuration_persists_through_database()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();

        var profile = await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.GetProfileAsync());
        await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.UpdateDefaultsAsync(
            profile.Defaults with { Slip = profile.Defaults.Slip with { NumberPattern = "{PREFIX}/{YYYY}/{INST}/{SEQ:5}", Prefix = "MRF" } },
            profile.Revision,
            "Client prefix"));

        var tx = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(Start(h.MaterialId, 10_000m)));
        Assert.StartsWith("MRF/", tx.SlipNumber, StringComparison.Ordinal);
        Assert.Equal(profile.Revision + 1, (await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.GetProfileAsync())).Revision);
    }

    [Fact]
    public async Task Repositories_never_return_another_clients_rows()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var foreignClientId = Guid.CreateVersion7();

        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            var foreign = Client.Register(foreignClientId, "OTHER", "Other", new PostalAddress("x", null, "c", null, null, "IN"), new ContactDetails(null, "1", null), new License(LicenseStatus.Active, null, 1), DateTimeOffset.UnixEpoch);
            db.Clients.Add(foreign);
            db.Sites.Add(Site.Create(Guid.CreateVersion7(), foreignClientId, "S9", "Foreign site", new PostalAddress("x", null, "c", null, null, "IN"), "UTC", DateTimeOffset.UnixEpoch));
            await db.SaveChangesAsync();
        });

        var sites = await h.RunAsync<SiteManagementService, IReadOnlyList<SiteSummary>>(s => s.ListAsync());
        Assert.Equal(["S1"], sites.Select(s => s.Code));
    }

    [Fact]
    public async Task Failed_save_discards_pending_changes()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();

        // Duplicate site code slips past the service check only if bypassed: hit the unique index directly.
        await h.RunAsync<LocalRepositories>(async repo =>
        {
            var clientId = h.Session.ClientId;
            repo.Add(Site.Create(Guid.CreateVersion7(), clientId, "S1", "Duplicate", new PostalAddress("x", null, "c", null, null, "IN"), "UTC", DateTimeOffset.UnixEpoch));
            var ex = await Assert.ThrowsAsync<DomainException>(() => repo.SaveChangesAsync(default));
            Assert.Equal("storage.constraint", ex.Code);

            // Nothing left pending: saving again is a no-op rather than a repeat failure.
            await repo.SaveChangesAsync(default);
        });
    }
}
