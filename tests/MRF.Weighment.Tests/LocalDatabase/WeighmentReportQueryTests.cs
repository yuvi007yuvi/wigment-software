using Microsoft.EntityFrameworkCore;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Application.Masters;
using MRF.Weighment.Application.Printing;
using MRF.Weighment.Application.Reports;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Application.Tenancy;
using MRF.Weighment.Application.Weighing;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Masters;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Tenancy;
using MRF.Weighment.Domain.Weighing;
using MRF.Weighment.LocalDatabase;

namespace MRF.Weighment.Tests.LocalDatabase;

/// <summary>The Reports screen against a real SQLite database: vehicle type, slip number range, status, site scope.</summary>
public class WeighmentReportQueryTests
{
    private static Task<VehicleTypeSummary> TypeAsync(LocalDbHarness h, string code) =>
        h.RunAsync<FleetService, VehicleTypeSummary>(f => f.SaveVehicleTypeAsync(null, 0, code, code + " type", null));

    private static Task<VehicleSummary> VehicleAsync(LocalDbHarness h, string number, Guid typeId) =>
        h.RunAsync<FleetService, VehicleSummary>(f => f.SaveVehicleAsync(null, 0, new VehicleInput(number, typeId, "Ramesh", null, null, null)));

    /// <summary>A completed two-pass slip: gross first, then tare. Net is gross minus tare.</summary>
    private static async Task<WeighmentSummary> SlipAsync(LocalDbHarness h, string vehicleNumber, Guid? vehicleId, decimal grossKg, decimal tareKg, bool complete = true)
    {
        var started = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(
            new StartWeighmentCommand(WeighmentDirection.Inward, null, vehicleNumber, h.MaterialId, null, "Ramesh", null, null, new CapturedWeight(grossKg, WeightCaptureMode.Manual, false))
            {
                VehicleId = vehicleId,
            }));
        return complete
            ? await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.CompleteAsync(new CompleteWeighmentCommand(started.Id, started.Revision, new CapturedWeight(tareKg, WeightCaptureMode.Manual, false))))
            : started;
    }

    private static Task<WeighmentReport> ReportAsync(LocalDbHarness h, WeighmentReportFilter filter) =>
        h.RunAsync<WeighmentReportService, WeighmentReport>(r => r.RunAsync(filter));

    private static string[] Slips(WeighmentReport report) => report.Rows.Select(r => r.SlipNumber).ToArray();

    // ---------------- vehicle type ----------------

    [Fact]
    public async Task Filtering_by_vehicle_type_returns_only_that_types_slips_and_the_report_totals_them()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var tipper = await TypeAsync(h, "TIPPER");
        var compactor = await TypeAsync(h, "COMPACTOR");
        var t1 = await VehicleAsync(h, "MH12AB1234", tipper.Id);
        var t2 = await VehicleAsync(h, "MH12CD5678", tipper.Id);
        var c1 = await VehicleAsync(h, "MH14ZZ0001", compactor.Id);

        await SlipAsync(h, "MH12AB1234", t1.Id, 15_000m, 5_000m); // 10000
        await SlipAsync(h, "MH12CD5678", t2.Id, 11_000m, 5_000m); // 6000
        await SlipAsync(h, "MH14ZZ0001", c1.Id, 9_000m, 5_000m); // 4000
        await SlipAsync(h, "UP80XX0001", null, 7_000m, 5_000m); // 2000, a vehicle that is not in the master

        var all = await ReportAsync(h, new WeighmentReportFilter());
        Assert.Equal(4, all.Totals.Count);
        Assert.Equal(22_000m, all.Totals.NetKg);
        Assert.Equal(["COMPACTOR type", "TIPPER type", WeighmentReport.NoVehicleType], all.ByVehicleType.Select(t => t.VehicleTypeName));
        Assert.Equal([4_000m, 16_000m, 2_000m], all.ByVehicleType.Select(t => t.Totals.NetKg));
        Assert.Equal([1, 2, 1], all.ByVehicleType.Select(t => t.Totals.Count));

        var onlyTippers = await ReportAsync(h, new WeighmentReportFilter(VehicleTypeId: tipper.Id));
        Assert.Equal(["MH12AB1234", "MH12CD5678"], onlyTippers.Rows.Select(r => r.VehicleNumber).Order());
        Assert.All(onlyTippers.Rows, r => Assert.Equal("TIPPER type", r.VehicleTypeName));
        Assert.Equal(2, onlyTippers.Totals.Count);
        Assert.Equal(16_000m, onlyTippers.Totals.NetKg);
        Assert.Single(onlyTippers.ByVehicleType);

        var onlyCompactors = await ReportAsync(h, new WeighmentReportFilter(VehicleTypeId: compactor.Id));
        Assert.Equal(["MH14ZZ0001"], onlyCompactors.Rows.Select(r => r.VehicleNumber));
    }

    [Fact]
    public async Task A_slip_typed_with_a_registered_vehicle_number_is_classified_by_the_vehicle_master()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var tipper = await TypeAsync(h, "TIPPER");
        await VehicleAsync(h, "MH12AB1234", tipper.Id);

        // The operator typed the number instead of picking the vehicle, so the slip has no vehicle link.
        var slip = await SlipAsync(h, "mh 12-ab 1234", null, 12_000m, 5_000m);
        await SlipAsync(h, "KA01ZZ9999", null, 8_000m, 5_000m);

        var report = await ReportAsync(h, new WeighmentReportFilter(VehicleTypeId: tipper.Id));

        var row = Assert.Single(report.Rows);
        Assert.Equal(slip.Id, row.Id);
        Assert.Equal("MH12AB1234", row.VehicleNumber);
        Assert.Equal(7_000m, row.NetKg);
    }

    [Fact]
    public async Task Inactive_vehicle_types_still_appear_in_the_filter_list_and_report_their_old_slips()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var old = await TypeAsync(h, "OLD");
        var truck = await VehicleAsync(h, "MH12AB1234", old.Id);
        await SlipAsync(h, "MH12AB1234", truck.Id, 12_000m, 5_000m);
        await TypeAsync(h, "NEW");
        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            var entity = await db.VehicleTypes.SingleAsync(t => t.Id == old.Id);
            entity.SetActive(false, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        });

        var types = await h.RunAsync<WeighmentReportService, IReadOnlyList<VehicleTypeSummary>>(r => r.ListVehicleTypesAsync());
        Assert.Equal(2, types.Count);
        Assert.Contains(types, t => t.Id == old.Id && !t.IsActive);

        var report = await ReportAsync(h, new WeighmentReportFilter(VehicleTypeId: old.Id));
        Assert.Single(report.Rows);
    }

    // ---------------- slip number range ----------------

    /// <summary>Five completed slips, numbered S1/2026/A1/00001 to 00005, returned in that order.</summary>
    private static async Task<string[]> FiveSlipsAsync(LocalDbHarness h)
    {
        var numbers = new List<string>();
        for (var i = 1; i <= 5; i++)
        {
            numbers.Add((await SlipAsync(h, "MH12AB123" + i, null, 10_000m + (i * 1_000m), 5_000m)).SlipNumber);
        }

        return [.. numbers];
    }

    [Fact]
    public async Task The_slip_range_includes_both_ends_and_either_end_may_be_blank()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var n = await FiveSlipsAsync(h);
        Assert.Equal("S1/2026/A1/00001", n[0]);

        Assert.Equal(n[1..4], Slips(await ReportAsync(h, new WeighmentReportFilter(FromSlip: n[1], ToSlip: n[3]))));
        Assert.Equal(n[2..], Slips(await ReportAsync(h, new WeighmentReportFilter(FromSlip: n[2]))));
        Assert.Equal(n[..2], Slips(await ReportAsync(h, new WeighmentReportFilter(ToSlip: n[1]))));
        Assert.Equal(n, Slips(await ReportAsync(h, new WeighmentReportFilter(FromSlip: "", ToSlip: "  "))));
        Assert.Equal(n, Slips(await ReportAsync(h, new WeighmentReportFilter())));
        Assert.Equal([n[2]], Slips(await ReportAsync(h, new WeighmentReportFilter(FromSlip: n[2], ToSlip: n[2]))));
    }

    [Fact]
    public async Task A_range_with_no_slips_gives_an_empty_report_and_a_range_outside_the_numbers_too()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await FiveSlipsAsync(h);

        var beyond = await ReportAsync(h, new WeighmentReportFilter(FromSlip: "S1/2026/A1/00006", ToSlip: "S1/2026/A1/00099"));
        Assert.Empty(beyond.Rows);
        Assert.Equal(0, beyond.Totals.Count);
        Assert.Equal(0m, beyond.Totals.NetKg);
        Assert.Empty(beyond.ByVehicleType);
    }

    [Fact]
    public async Task Just_the_running_number_can_be_typed_as_a_bound()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var n = await FiveSlipsAsync(h);

        Assert.Equal(n[1..4], Slips(await ReportAsync(h, new WeighmentReportFilter(FromSlip: "2", ToSlip: "4"))));
        Assert.Equal(n[3..], Slips(await ReportAsync(h, new WeighmentReportFilter(FromSlip: "00004"))));
        Assert.Equal(n[..1], Slips(await ReportAsync(h, new WeighmentReportFilter(ToSlip: "1"))));
    }

    [Fact]
    public async Task From_greater_than_to_is_refused_with_a_clear_message()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var n = await FiveSlipsAsync(h);

        var ex = await Assert.ThrowsAsync<DomainException>(() => ReportAsync(h, new WeighmentReportFilter(FromSlip: n[3], ToSlip: n[1])));

        Assert.Equal("report.slip_range", ex.Code);
        Assert.Contains("From", ex.Message, StringComparison.Ordinal);
        Assert.Contains(n[3], ex.Message, StringComparison.Ordinal);
        Assert.Contains(n[1], ex.Message, StringComparison.Ordinal);

        await Assert.ThrowsAsync<DomainException>(() => ReportAsync(h, new WeighmentReportFilter(FromSlip: "4", ToSlip: "2")));
    }

    [Fact]
    public async Task Plain_numbered_slips_are_ranged_and_ordered_by_value_not_as_text()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await h.RunAsync<SlipResetService, int>(r => r.DeleteAllAndRestartAsync(h.Session.SiteId)); // numbering restarts at plain 1, 2, 3
        for (var i = 1; i <= 12; i++)
        {
            await SlipAsync(h, "MH12AB12" + i.ToString("00", System.Globalization.CultureInfo.InvariantCulture), null, 10_000m, 5_000m);
        }

        var all = await ReportAsync(h, new WeighmentReportFilter());
        Assert.Equal(Enumerable.Range(1, 12).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)), Slips(all)); // 1, 2, ... 9, 10, 11, 12

        var range = await ReportAsync(h, new WeighmentReportFilter(FromSlip: "9", ToSlip: "11"));
        Assert.Equal(["9", "10", "11"], Slips(range));
    }

    // ---------------- date range ----------------

    private static readonly DisplayFormat IndiaFormat = new(new GeneralSettings(), TimeZoneInfo.CreateCustomTimeZone("IST", TimeSpan.FromHours(5.5), "IST", "IST"));

    private static DateTime Apr(int day) => new(2026, 4, day);

    /// <summary>The report filter for whole site days, built from the picked dates exactly as the Reports screen does.</summary>
    private static WeighmentReportFilter Days(DateTime? from, DateTime? to, Guid? vehicleTypeId = null, WeighmentStatus? status = null) =>
        new(
            vehicleTypeId,
            Status: status,
            FromUtc: from is { } f ? IndiaFormat.DayRangeUtc(f).StartUtc : null,
            ToUtc: to is { } t ? IndiaFormat.DayRangeUtc(t).EndUtc : null);

    private static string[] Vehicles(WeighmentReport report) => report.Rows.Select(r => r.VehicleNumber).Order().ToArray();

    /// <summary>
    /// Seven completed slips (net 10000 each) around midnight at UTC+5:30, oldest first:
    /// [0] 1 Apr 17:30, [1] 2 Apr 00:00:00, [2] 2 Apr 08:30, [3] 2 Apr 23:59, [4] 3 Apr 00:00:00, [5] 3 Apr 00:01, [6] 5 Apr 11:30.
    /// </summary>
    private static async Task<(string Vehicle, WeighmentSummary Slip)[]> SlipsAroundMidnightAsync(LocalDbHarness h)
    {
        DateTimeOffset[] times =
        [
            new(2026, 4, 1, 12, 0, 0, TimeSpan.Zero),
            new(2026, 4, 1, 18, 30, 0, TimeSpan.Zero),
            new(2026, 4, 2, 3, 0, 0, TimeSpan.Zero),
            new(2026, 4, 2, 18, 29, 0, TimeSpan.Zero),
            new(2026, 4, 2, 18, 30, 0, TimeSpan.Zero),
            new(2026, 4, 2, 18, 31, 0, TimeSpan.Zero),
            new(2026, 4, 5, 6, 0, 0, TimeSpan.Zero),
        ];
        var slips = new List<(string, WeighmentSummary)>();
        for (var i = 0; i < times.Length; i++)
        {
            h.Clock.UtcNow = times[i];
            var vehicle = "MH12AB000" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            slips.Add((vehicle, await SlipAsync(h, vehicle, null, 15_000m, 5_000m)));
        }

        return [.. slips];
    }

    [Fact]
    public async Task A_date_range_takes_whole_site_days_with_both_ends_included()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var v = (await SlipsAroundMidnightAsync(h)).Select(x => x.Vehicle).ToArray();

        // One day: its first instant (00:00:00) and last minute (23:59) are in; the next day's 00:00:00 is out.
        Assert.Equal(v[1..4], Vehicles(await ReportAsync(h, Days(Apr(2), Apr(2)))));
        Assert.Equal(v[1..6], Vehicles(await ReportAsync(h, Days(Apr(2), Apr(3)))));
        Assert.Equal(v[4..], Vehicles(await ReportAsync(h, Days(Apr(3), null)))); // only a From date
        Assert.Equal(v[..4], Vehicles(await ReportAsync(h, Days(null, Apr(2))))); // only a To date
        Assert.Equal(v, Vehicles(await ReportAsync(h, Days(null, null)))); // no dates: every slip
        Assert.Equal(v, Vehicles(await ReportAsync(h, new WeighmentReportFilter())));

        var none = await ReportAsync(h, Days(Apr(4), Apr(4)));
        Assert.Empty(none.Rows);
        Assert.Equal(0, none.Totals.Count);
    }

    [Fact]
    public async Task A_date_range_combines_with_vehicle_type_status_and_totals()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var slips = await SlipsAroundMidnightAsync(h);
        var v = slips.Select(x => x.Vehicle).ToArray();
        var tipper = await TypeAsync(h, "TIPPER");
        await VehicleAsync(h, v[2], tipper.Id); // 2 Apr 08:30
        await VehicleAsync(h, v[4], tipper.Id); // 3 Apr 00:00:00
        var wrong = slips[3].Slip; // 2 Apr 23:59, cancelled
        await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.CancelAsync(new CancelWeighmentCommand(wrong.Id, wrong.Revision, "Wrong vehicle")));

        Assert.Equal([v[2]], Vehicles(await ReportAsync(h, Days(Apr(2), Apr(2), tipper.Id))));
        Assert.Equal([v[2], v[4]], Vehicles(await ReportAsync(h, Days(Apr(2), Apr(3), tipper.Id))));
        Assert.Equal([v[3]], Vehicles(await ReportAsync(h, Days(Apr(2), Apr(2), status: WeighmentStatus.Cancelled))));

        // The totals cover the chosen days only, and the cancelled slip is counted but adds no tonnage.
        var day = await ReportAsync(h, Days(Apr(2), Apr(2)));
        Assert.Equal(3, day.Totals.Count);
        Assert.Equal(2, day.Totals.Completed);
        Assert.Equal(1, day.Totals.Cancelled);
        Assert.Equal(20_000m, day.Totals.NetKg);
    }

    [Fact]
    public async Task A_from_date_after_the_to_date_is_refused()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await SlipAsync(h, "MH12AB0001", null, 15_000m, 5_000m);

        var ex = await Assert.ThrowsAsync<DomainException>(() => ReportAsync(h, Days(Apr(3), Apr(2))));

        Assert.Equal("report.date_range", ex.Code);
        Assert.Equal(ReportDateRange.OrderMessage, ex.Message);
    }

    // ---------------- status ----------------

    [Fact]
    public async Task Cancelled_and_open_slips_are_shown_with_their_status_but_add_no_tonnage()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var done = await SlipAsync(h, "MH12AB0001", null, 15_000m, 5_000m); // net 10000
        var cancelled = await SlipAsync(h, "MH12AB0002", null, 16_000m, 5_000m);
        await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.CancelAsync(new CancelWeighmentCommand(cancelled.Id, cancelled.Revision, "Wrong vehicle")));
        var open = await SlipAsync(h, "MH12AB0003", null, 14_000m, 0m, complete: false);

        var report = await ReportAsync(h, new WeighmentReportFilter());

        Assert.Equal([done.SlipNumber, cancelled.SlipNumber, open.SlipNumber], Slips(report));
        Assert.Equal([WeighmentStatus.Completed, WeighmentStatus.Cancelled, WeighmentStatus.Open], report.Rows.Select(r => r.Status));
        Assert.Equal("Cancelled: Wrong vehicle", report.Rows[1].Remarks);
        Assert.Null(report.Rows[2].NetKg);
        Assert.Equal(14_000m, report.Rows[2].GrossKg);
        Assert.Equal(new ReportTotals(Count: 3, Completed: 1, Open: 1, Cancelled: 1, NetKg: 10_000m), report.Totals);

        // A status can be chosen to leave the others out.
        var completedOnly = await ReportAsync(h, new WeighmentReportFilter(Status: WeighmentStatus.Completed));
        Assert.Equal([done.SlipNumber], Slips(completedOnly));
        var cancelledOnly = await ReportAsync(h, new WeighmentReportFilter(Status: WeighmentStatus.Cancelled));
        Assert.Equal([cancelled.SlipNumber], Slips(cancelledOnly));
    }

    [Fact]
    public async Task Each_row_carries_the_detail_columns_of_the_report()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var type = await TypeAsync(h, "TIPPER");
        var truck = await VehicleAsync(h, "MH12AB1234", type.Id);
        var supplier = await h.RunAsync<MasterDataService, PartySummary>(m => m.CreatePartyAsync(new PartyInput("S1", "Ward 12", PartyRoles.Supplier, null, null, null, [])));
        var source = await h.RunAsync<FleetService, SourceSummary>(f => f.SaveSourceAsync(null, 0, "W12", "Ward 12 point", null));
        var destination = await h.RunAsync<FleetService, DestinationSummary>(f => f.SaveDestinationAsync(null, 0, "MRF", "MRF line 1", null, isDefault: false));
        h.Clock.UtcNow = new DateTimeOffset(2026, 4, 2, 9, 15, 0, TimeSpan.Zero);
        var started = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(
            new StartWeighmentCommand(WeighmentDirection.Inward, null, "MH12AB1234", h.MaterialId, supplier.Id, "Ramesh", null, "wet load", new CapturedWeight(24_560m, WeightCaptureMode.Manual, false))
            {
                VehicleId = truck.Id,
                SourceId = source.Id,
                DestinationId = destination.Id,
            }));
        await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.CompleteAsync(new CompleteWeighmentCommand(started.Id, started.Revision, new CapturedWeight(9_870m, WeightCaptureMode.Manual, false))));

        var row = Assert.Single((await ReportAsync(h, new WeighmentReportFilter())).Rows);

        Assert.Equal(started.SlipNumber, row.SlipNumber);
        Assert.Equal(new DateTimeOffset(2026, 4, 2, 9, 15, 0, TimeSpan.Zero), row.CapturedAtUtc);
        Assert.Equal("MH12AB1234", row.VehicleNumber);
        Assert.Equal(type.Id, row.VehicleTypeId);
        Assert.Equal("TIPPER type", row.VehicleTypeName);
        Assert.Equal("Test material", row.MaterialName);
        Assert.Equal("Ward 12", row.PartyName);
        Assert.Equal("Ward 12 point", row.SourceName);
        Assert.Equal("MRF line 1", row.DestinationName);
        Assert.Equal(WeighmentDirection.Inward, row.Direction);
        Assert.Equal(24_560m, row.GrossKg);
        Assert.Equal(9_870m, row.TareKg);
        Assert.Equal(14_690m, row.NetKg);
        Assert.Equal("Ramesh", row.DriverName);
        Assert.Equal(WeighmentStatus.Completed, row.Status);
        Assert.Equal("wet load", row.Remarks);
    }

    // ---------------- scope and permissions ----------------

    [Fact]
    public async Task Slips_of_another_site_are_never_in_the_report()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var mine = await SlipAsync(h, "MH12AB0001", null, 12_000m, 5_000m);

        var otherSite = await h.RunAsync<SiteManagementService, SiteSummary>(s =>
            s.CreateAsync(new CreateSiteCommand("S2", "Site Two", new PostalAddress("x", null, "c", null, null, "IN"), "UTC")));
        var identity = h.Session.Installation;
        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            var reading = new WeightReading(Weight.FromKilograms(20_000m), DateTimeOffset.UtcNow, WeightCaptureMode.Manual, h.Session.UserId, WasStable: false);
            db.WeighmentTransactions.Add(WeighmentTransaction.Start(
                Guid.CreateVersion7(),
                new WeighmentStart(identity.ClientId, otherSite.Id, identity.InstallationId, "S2/OTHER/1", WeighmentDirection.Inward, WeighmentSequence.GrossFirst, VehicleNumber.Parse("MH99ZZ9999"), h.MaterialId, null, null, null, null, reading)));
            await db.SaveChangesAsync();
        });
        Assert.Equal(2, await h.RunAsync<WeighmentDbContext, int>(db => db.WeighmentTransactions.CountAsync()));

        var report = await ReportAsync(h, new WeighmentReportFilter());

        Assert.Equal([mine.SlipNumber], Slips(report));
        Assert.Equal(1, report.Totals.Count);
    }

    [Fact]
    public async Task Only_roles_with_view_reports_can_run_the_report_and_export_needs_export_reports()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        const string password = "operator-pass-1";
        await h.RunAsync<UserManagementService, UserSummary>(u => u.CreateAsync(new CreateUserCommand("op1", "Operator", UserRole.Operator, [], password)));
        var viewOnly = await h.RunAsync<RoleManagementService, Guid>(r => r.SaveCustomAsync(null, "Report viewer", UserRole.Supervisor, [Permission.ViewReports, Permission.ViewSiteTransactions]));
        await h.RunAsync<UserManagementService, UserSummary>(u => u.CreateAsync(new CreateUserCommand("viewer1", "Viewer", UserRole.Supervisor, [], password, viewOnly)));

        await h.SignInAsync("op1", password);
        await Assert.ThrowsAsync<AccessDeniedException>(() => ReportAsync(h, new WeighmentReportFilter()));

        await h.SignInAsync("viewer1", password);
        Assert.Empty((await ReportAsync(h, new WeighmentReportFilter())).Rows);
        await Assert.ThrowsAsync<AccessDeniedException>(() => h.RunAsync<WeighmentReportService>(r => { r.RequireExport(); return Task.CompletedTask; }));

        await h.SignInAsync(LocalDbHarness.AdminUsername, LocalDbHarness.AdminPassword);
        await h.RunAsync<WeighmentReportService>(r => { r.RequireExport(); return Task.CompletedTask; });
    }
}
