using Microsoft.EntityFrameworkCore;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Application.Masters;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Application.Weighing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Masters;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Weighing;
using MRF.Weighment.LocalDatabase;

namespace MRF.Weighment.Tests.LocalDatabase;

public class MastersAndQueriesTests
{
    private const string OperatorPassword = "operator-pass-1";

    private static StartWeighmentCommand Start(Guid materialId, decimal kg, string vehicle, WeighmentDirection direction = WeighmentDirection.Inward, Guid? partyId = null) =>
        new(direction, null, vehicle, materialId, partyId, "Driver", null, null, new CapturedWeight(kg, WeightCaptureMode.Manual, false));

    private static async Task SignInAsOperatorAsync(LocalDbHarness h, string username)
    {
        await h.RunAsync<UserManagementService, UserSummary>(u => u.CreateAsync(new CreateUserCommand(username, "Operator " + username, UserRole.Operator, [], OperatorPassword)));
        await h.SignInAsync(username, OperatorPassword);
    }

    [Fact]
    public async Task Protective_triggers_exist_after_all_migrations()
    {
        // Guards against a future migration rebuilding a table and silently dropping its triggers.
        await using var h = await LocalDbHarness.CreateAsync();
        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            var triggers = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'trigger'").ToListAsync();
            Assert.Contains("trg_audit_entries_no_update", triggers);
            Assert.Contains("trg_audit_entries_no_delete", triggers);
            Assert.Contains("trg_weighment_transactions_no_delete", triggers);
            Assert.Contains("trg_slip_prints_no_update", triggers);
            Assert.Contains("trg_slip_prints_no_delete", triggers);
        });
    }

    [Fact]
    public async Task Materials_and_parties_are_created_listed_and_deactivated()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();

        var paper = await h.RunAsync<MasterDataService, MaterialSummary>(m => m.CreateMaterialAsync(new MaterialInput("pet-1", "PET bottles", "Plastic", [])));
        var supplier = await h.RunAsync<MasterDataService, PartySummary>(m => m.CreatePartyAsync(new PartyInput("s001", "Ward 12 collection", PartyRoles.Supplier, "+91 1", null, null, [])));
        Assert.Equal("PET-1", paper.Code);
        Assert.Equal("S001", supplier.Code);

        var available = await h.RunAsync<MasterDataService, IReadOnlyList<MaterialSummary>>(m => m.ListAvailableMaterialsAsync());
        Assert.Contains(available, m => m.Id == paper.Id);

        await h.RunAsync<MasterDataService, MaterialSummary>(m => m.SetMaterialActiveAsync(paper.Id, paper.Revision, false));
        available = await h.RunAsync<MasterDataService, IReadOnlyList<MaterialSummary>>(m => m.ListAvailableMaterialsAsync());
        Assert.DoesNotContain(available, m => m.Id == paper.Id);

        // Still listed for administration.
        var all = await h.RunAsync<MasterDataService, IReadOnlyList<MaterialSummary>>(m => m.ListMaterialsAsync());
        Assert.Contains(all, m => m.Id == paper.Id && !m.IsActive);

        var customers = await h.RunAsync<MasterDataService, IReadOnlyList<PartySummary>>(m => m.ListAvailablePartiesAsync(WeighmentDirection.Outward));
        Assert.DoesNotContain(customers, p => p.Id == supplier.Id);
    }

    [Fact]
    public async Task Duplicate_master_codes_are_rejected()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await h.RunAsync<MasterDataService, MaterialSummary>(m => m.CreateMaterialAsync(new MaterialInput("GLASS", "Glass", null, [])));

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            h.RunAsync<MasterDataService, MaterialSummary>(m => m.CreateMaterialAsync(new MaterialInput("glass", "Glass again", null, []))));
        Assert.Equal("material.code_taken", ex.Code);
    }

    [Fact]
    public async Task Operators_can_read_available_masters_but_not_change_them()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await SignInAsOperatorAsync(h, "op1");

        Assert.NotEmpty(await h.RunAsync<MasterDataService, IReadOnlyList<MaterialSummary>>(m => m.ListAvailableMaterialsAsync()));
        await Assert.ThrowsAsync<AccessDeniedException>(() => h.RunAsync<MasterDataService, IReadOnlyList<MaterialSummary>>(m => m.ListMaterialsAsync()));
        await Assert.ThrowsAsync<AccessDeniedException>(() =>
            h.RunAsync<MasterDataService, MaterialSummary>(m => m.CreateMaterialAsync(new MaterialInput("X", "X", null, []))));
    }

    [Fact]
    public async Task Lists_join_names_and_filter_by_vehicle_status_and_date()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var supplier = await h.RunAsync<MasterDataService, PartySummary>(m => m.CreatePartyAsync(new PartyInput("S1", "Ward 12", PartyRoles.Supplier, null, null, null, [])));

        h.Clock.UtcNow = new DateTimeOffset(2026, 4, 1, 6, 0, 0, TimeSpan.Zero);
        var a = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(Start(h.MaterialId, 12_000m, "MH12AB1234", partyId: supplier.Id)));
        h.Clock.UtcNow = h.Clock.UtcNow.AddDays(1);
        var b = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(Start(h.MaterialId, 15_000m, "KA01ZZ9999")));
        await h.RunAsync<WeighmentService, WeighmentSummary>(s =>
            s.CompleteAsync(new CompleteWeighmentCommand(b.Id, b.Revision, new CapturedWeight(5_000m, WeightCaptureMode.Manual, false))));

        var all = await h.RunAsync<WeighmentQueryService, IReadOnlyList<WeighmentListItem>>(q => q.ListAsync(new WeighmentFilter()));
        Assert.Equal([b.Id, a.Id], all.Select(x => x.Id)); // newest first
        var first = all.Single(x => x.Id == a.Id);
        Assert.Equal("Test material", first.MaterialName);
        Assert.Equal("Ward 12", first.PartyName);
        Assert.Equal("First Admin", first.CreatedByName);
        Assert.Equal(12_000m, first.GrossKg);
        Assert.Null(first.NetKg);
        Assert.Equal(10_000m, all.Single(x => x.Id == b.Id).NetKg);

        var byVehicle = await h.RunAsync<WeighmentQueryService, IReadOnlyList<WeighmentListItem>>(q => q.ListAsync(new WeighmentFilter(Vehicle: "mh 12")));
        Assert.Equal([a.Id], byVehicle.Select(x => x.Id));

        var open = await h.RunAsync<WeighmentQueryService, IReadOnlyList<WeighmentListItem>>(q => q.ListOpenAsync());
        Assert.Equal([a.Id], open.Select(x => x.Id));

        var day2 = await h.RunAsync<WeighmentQueryService, IReadOnlyList<WeighmentListItem>>(q =>
            q.ListAsync(new WeighmentFilter(FromUtc: new DateTimeOffset(2026, 4, 2, 0, 0, 0, TimeSpan.Zero), ToUtc: new DateTimeOffset(2026, 4, 3, 0, 0, 0, TimeSpan.Zero))));
        Assert.Equal([b.Id], day2.Select(x => x.Id));
    }

    [Fact]
    public async Task Vehicle_filter_is_safe_against_sql_injection()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(Start(h.MaterialId, 10_000m, "AB12")));

        var result = await h.RunAsync<WeighmentQueryService, IReadOnlyList<WeighmentListItem>>(q =>
            q.ListAsync(new WeighmentFilter(Vehicle: "' OR 1=1 --")));
        Assert.Empty(result);
        Assert.Equal(1, await h.RunAsync<WeighmentDbContext, int>(db => db.WeighmentTransactions.CountAsync()));
    }

    [Fact]
    public async Task Operators_see_all_open_weighments_and_the_whole_site_history()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await h.RunAsync<UserManagementService, UserSummary>(u => u.CreateAsync(new CreateUserCommand("op2", "Operator two", UserRole.Operator, [], OperatorPassword)));

        await SignInAsOperatorAsync(h, "op1");
        var mine = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(Start(h.MaterialId, 11_000m, "OP1VEH")));
        await h.RunAsync<WeighmentService, WeighmentSummary>(s =>
            s.CompleteAsync(new CompleteWeighmentCommand(mine.Id, mine.Revision, new CapturedWeight(4_000m, WeightCaptureMode.Manual, false))));

        await h.SignInAsync("op2", OperatorPassword);
        var theirs = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(Start(h.MaterialId, 9_000m, "OP2VEH")));

        // op1 completes op2's truck (shift handover) - allowed, and sees it while open.
        await h.SignInAsync("op1", OperatorPassword);
        var open = await h.RunAsync<WeighmentQueryService, IReadOnlyList<WeighmentListItem>>(q => q.ListOpenAsync());
        Assert.Equal([theirs.Id], open.Select(x => x.Id));
        await h.RunAsync<WeighmentService, WeighmentSummary>(s =>
            s.CompleteAsync(new CompleteWeighmentCommand(theirs.Id, theirs.Revision, new CapturedWeight(3_000m, WeightCaptureMode.Manual, false))));

        // History: every role sees all of the site's slips, including ones another operator started.
        var history = await h.RunAsync<WeighmentQueryService, IReadOnlyList<WeighmentListItem>>(q => q.ListAsync(new WeighmentFilter()));
        Assert.Equal(2, history.Count);
        Assert.Equal(theirs.Id, (await h.RunAsync<WeighmentQueryService, WeighmentListItem>(q => q.GetAsync(theirs.Id))).Id);

        // Admin (site view) sees both.
        await h.SignInAsync(LocalDbHarness.AdminUsername, LocalDbHarness.AdminPassword);
        Assert.Equal(2, (await h.RunAsync<WeighmentQueryService, IReadOnlyList<WeighmentListItem>>(q => q.ListAsync(new WeighmentFilter()))).Count);
    }

    [Fact]
    public async Task Capture_mode_and_stability_are_persisted_per_reading()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();

        var start = Start(h.MaterialId, 24_560m, "AUTO1") with { FirstWeight = new CapturedWeight(24_560m, WeightCaptureMode.Automatic, WasStable: true) };
        var tx = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(start));
        await h.RunAsync<WeighmentService, WeighmentSummary>(s =>
            s.CompleteAsync(new CompleteWeighmentCommand(tx.Id, tx.Revision, new CapturedWeight(9_870m, WeightCaptureMode.Manual, WasStable: true))));

        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            var stored = await db.WeighmentTransactions.SingleAsync();
            Assert.Equal(WeightCaptureMode.Automatic, stored.FirstReading.Mode);
            Assert.True(stored.FirstReading.WasStable);
            Assert.Equal(WeightCaptureMode.Manual, stored.SecondReading!.Mode);
            Assert.False(stored.SecondReading.WasStable); // manual entries are never recorded as indicator-stable
        });
    }

    [Fact]
    public async Task Weighment_with_unknown_material_fails_before_using_a_slip_number()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();

        await Assert.ThrowsAsync<DomainException>(() =>
            h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(Start(Guid.CreateVersion7(), 10_000m, "ZZ99"))));
        var ok = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(Start(h.MaterialId, 10_000m, "ZZ99")));
        Assert.EndsWith("/00001", ok.SlipNumber, StringComparison.Ordinal);
    }
}
