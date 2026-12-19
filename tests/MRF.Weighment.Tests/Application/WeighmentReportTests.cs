using System.IO.Compression;
using System.Xml.Linq;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Application.Masters;
using MRF.Weighment.Application.Reports;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Weighing;
using MRF.Weighment.Tests.Fakes;

namespace MRF.Weighment.Tests.Application;

public class WeighmentReportTests
{
    private static readonly Guid Tipper = Guid.CreateVersion7();
    private static readonly Guid Compactor = Guid.CreateVersion7();

    private static WeighmentReportRow Row(string slip, Guid? typeId, string? typeName, WeighmentStatus status, decimal? net) => new(
        Guid.NewGuid(), slip, new DateTimeOffset(2026, 3, 1, 8, 30, 0, TimeSpan.Zero), "MH12AB1234", typeId, typeName, "Plastic", "Ward 12", "Source A", "Line 1",
        WeighmentDirection.Inward, net is null ? null : net + 5000m, net is null ? null : 5000m, net, "Ramesh", status,
        status == WeighmentStatus.Cancelled ? "Cancelled: wrong vehicle" : null);

    private static WeighmentReport SampleReport() => WeighmentReport.From(
    [
        Row("S-1", Tipper, "Tipper", WeighmentStatus.Completed, 10_000m),
        Row("S-2", Tipper, "Tipper", WeighmentStatus.Completed, 6_000m),
        Row("S-3", Tipper, "Tipper", WeighmentStatus.Open, null),
        Row("S-4", Tipper, "Tipper", WeighmentStatus.Cancelled, 7_000m),
        Row("S-5", Compactor, "Compactor", WeighmentStatus.Completed, 4_000m),
        Row("S-6", null, null, WeighmentStatus.Completed, 2_000m),
    ]);

    // ---------------- totals ----------------

    [Fact]
    public void Totals_count_every_slip_but_sum_net_weight_of_completed_slips_only()
    {
        var totals = SampleReport().Totals;

        Assert.Equal(6, totals.Count);
        Assert.Equal(4, totals.Completed);
        Assert.Equal(1, totals.Open);
        Assert.Equal(1, totals.Cancelled);
        // 10000 + 6000 + 4000 + 2000; the cancelled slip's 7000 and the open slip are not tonnage.
        Assert.Equal(22_000m, totals.NetKg);
    }

    [Fact]
    public void Totals_per_vehicle_type_are_sorted_by_name_with_unregistered_vehicles_last()
    {
        var byType = SampleReport().ByVehicleType;

        Assert.Equal(["Compactor", "Tipper", WeighmentReport.NoVehicleType], byType.Select(t => t.VehicleTypeName));
        Assert.Equal([Compactor, Tipper, null], byType.Select(t => t.VehicleTypeId));

        var tipper = byType.Single(t => t.VehicleTypeId == Tipper).Totals;
        Assert.Equal(new ReportTotals(Count: 4, Completed: 2, Open: 1, Cancelled: 1, NetKg: 16_000m), tipper);
        Assert.Equal(new ReportTotals(1, 1, 0, 0, 4_000m), byType.Single(t => t.VehicleTypeId == Compactor).Totals);
        Assert.Equal(new ReportTotals(1, 1, 0, 0, 2_000m), byType.Single(t => t.VehicleTypeId is null).Totals);
    }

    [Fact]
    public void Totals_per_type_add_up_to_the_grand_total()
    {
        var report = SampleReport();

        Assert.Equal(report.Totals.Count, report.ByVehicleType.Sum(t => t.Totals.Count));
        Assert.Equal(report.Totals.NetKg, report.ByVehicleType.Sum(t => t.Totals.NetKg));
    }

    [Fact]
    public void An_empty_report_has_zero_totals_and_no_type_rows()
    {
        var report = WeighmentReport.From([]);

        Assert.Equal(new ReportTotals(0, 0, 0, 0, 0m), report.Totals);
        Assert.Empty(report.ByVehicleType);
        Assert.Empty(report.Rows);
    }

    // ---------------- Excel ----------------

    /// <summary>All rows of one worksheet as text (the production reader only reads the first sheet).</summary>
    private static List<string[]> ReadSheet(byte[] xlsx, int sheetNumber)
    {
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        using var zip = new ZipArchive(new MemoryStream(xlsx), ZipArchiveMode.Read);
        using var stream = zip.GetEntry($"xl/worksheets/sheet{sheetNumber}.xml")!.Open();
        var rows = new List<string[]>();
        foreach (var row in XDocument.Load(stream).Descendants(ns + "row"))
        {
            var cells = new SortedDictionary<int, string>();
            foreach (var c in row.Elements(ns + "c"))
            {
                var reference = (string)c.Attribute("r")!;
                var column = reference.TakeWhile(char.IsAsciiLetter).Aggregate(0, (n, ch) => (n * 26) + (ch - 'A' + 1)) - 1;
                cells[column] = c.Element(ns + "is") is { } inline ? inline.Value : c.Element(ns + "v")?.Value ?? string.Empty;
            }

            var values = new string[cells.Count == 0 ? 0 : cells.Keys.Max() + 1];
            Array.Fill(values, string.Empty);
            foreach (var (column, text) in cells)
            {
                values[column] = text;
            }

            rows.Add(values);
        }

        // A cell left empty at the end of a row is simply absent from the file: pad every row to the header's width.
        var width = rows.Count == 0 ? 0 : rows[0].Length;
        for (var i = 0; i < rows.Count; i++)
        {
            var padded = new string[Math.Max(width, rows[i].Length)];
            Array.Fill(padded, string.Empty);
            rows[i].CopyTo(padded, 0);
            rows[i] = padded;
        }

        return rows;
    }

    private static byte[] Export(WeighmentReport report, string unit = "kg", Func<decimal, decimal>? weight = null) =>
        WeighmentReportExport.Build(report, weight ?? (kg => kg), unit, t => t?.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty, "Vehicle type: All · Slip no: all slip numbers");

    [Fact]
    public void Excel_first_sheet_has_one_row_per_vehicle_type_plus_total()
    {
        var rows = ReadSheet(Export(SampleReport()), 1);

        Assert.Equal(["Vehicle type", "Total slips", "Completed", "Open", "Cancelled", "Total net (kg)"], rows[0]);
        Assert.Equal(["Compactor", "1", "1", "0", "0", "4000"], rows[1]);
        Assert.Equal(["Tipper", "4", "2", "1", "1", "16000"], rows[2]);
        Assert.Equal([WeighmentReport.NoVehicleType, "1", "1", "0", "0", "2000"], rows[3]);
        Assert.Equal(["TOTAL", "6", "4", "1", "1", "22000"], rows[4]);
        Assert.Contains(rows, r => r.Length > 0 && r[0].StartsWith("Vehicle type: All", StringComparison.Ordinal));
    }

    [Fact]
    public void Excel_slip_sheet_lists_every_slip_with_status_and_a_totals_row()
    {
        var rows = ReadSheet(Export(SampleReport()), 2);

        Assert.Equal(
            ["Slip no", "Date & time", "Vehicle no", "Vehicle type", "Material", "Party", "Source", "Destination", "Direction", "Gross (kg)", "Tare (kg)", "Net (kg)", "Driver", "Status", "Remarks"],
            rows[0]);
        Assert.Equal(1 + 6 + 1, rows.Count); // header, six slips, totals row

        Assert.Equal(
            ["S-1", "2026-03-01 08:30", "MH12AB1234", "Tipper", "Plastic", "Ward 12", "Source A", "Line 1", "Inward", "15000", "5000", "10000", "Ramesh", "Completed", string.Empty],
            rows[1]);

        // The open slip has no net weight yet; the cancelled one is listed with its status and reason.
        var open = rows.Single(r => r[0] == "S-3");
        Assert.Equal("Open", open[13]);
        Assert.Equal(string.Empty, open[11]);
        var cancelled = rows.Single(r => r[0] == "S-4");
        Assert.Equal("Cancelled", cancelled[13]);
        Assert.Equal("Cancelled: wrong vehicle", cancelled[14]);
        Assert.Equal(WeighmentReport.NoVehicleType, rows.Single(r => r[0] == "S-6")[3]);

        var total = rows[^1];
        Assert.Equal("TOTAL", total[0]);
        Assert.Equal("6", total[1]);
        Assert.Equal("22000", total[11]);
    }

    [Fact]
    public void Excel_weights_use_the_site_unit()
    {
        var rows = ReadSheet(Export(SampleReport(), "MT", kg => kg / 1000m), 1);

        Assert.Equal("Total net (MT)", rows[0][5]);
        Assert.Equal("22", rows[4][5]);
    }

    // ---------------- service rules ----------------

    private sealed class FakeReportQueries : IWeighmentReportQueries
    {
        public WeighmentReportQuery? LastQuery { get; private set; }

        public int Calls { get; private set; }

        public bool Truncated { get; set; }

        public Task<WeighmentReportData> QueryAsync(WeighmentReportQuery query, CancellationToken cancellationToken)
        {
            Calls++;
            LastQuery = query;
            return Task.FromResult(new WeighmentReportData([Row("S-1", Tipper, "Tipper", WeighmentStatus.Completed, 10_000m)], Truncated));
        }
    }

    private static (WeighmentReportService Service, FakeReportQueries Queries, FakeSession Session) Create(UserRole role)
    {
        var session = new FakeSession(role);
        var queries = new FakeReportQueries();
        return (new WeighmentReportService(session, queries, new InMemoryStore()), queries, session);
    }

    [Fact]
    public async Task The_query_is_scoped_to_the_current_client_and_site_and_carries_the_filters()
    {
        var (service, queries, session) = Create(UserRole.Supervisor);

        var report = await service.RunAsync(new WeighmentReportFilter(Tipper, "100", "200", WeighmentStatus.Completed));

        Assert.Equal(1, queries.Calls);
        Assert.Equal(new WeighmentReportQuery(session.ClientId, session.SiteId, Tipper, WeighmentStatus.Completed, "100", "200", WeighmentReportService.MaxRows), queries.LastQuery);
        Assert.Single(report.Rows);
        Assert.Equal(10_000m, report.Totals.NetKg);
    }

    [Fact]
    public async Task The_date_limits_are_passed_to_the_query_untouched()
    {
        var (service, queries, session) = Create(UserRole.Supervisor);
        var from = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.FromHours(5.5));
        var to = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.FromHours(5.5));

        await service.RunAsync(new WeighmentReportFilter(Tipper, FromUtc: from, ToUtc: to));

        Assert.Equal(1, queries.Calls);
        Assert.Equal(from, queries.LastQuery?.FromUtc);
        Assert.Equal(to, queries.LastQuery?.ToUtc);
        Assert.Equal(new WeighmentReportQuery(session.ClientId, session.SiteId, Tipper, null, null, null, WeighmentReportService.MaxRows, from, to), queries.LastQuery);
    }

    [Fact]
    public async Task One_sided_and_blank_dates_are_allowed()
    {
        var (service, queries, _) = Create(UserRole.Supervisor);
        var day = new DateTimeOffset(2026, 12, 18, 18, 30, 0, TimeSpan.Zero);

        await service.RunAsync(new WeighmentReportFilter(FromUtc: day));
        Assert.Equal(day, queries.LastQuery?.FromUtc);
        Assert.Null(queries.LastQuery?.ToUtc);

        await service.RunAsync(new WeighmentReportFilter(ToUtc: day));
        Assert.Null(queries.LastQuery?.FromUtc);
        Assert.Equal(day, queries.LastQuery?.ToUtc);

        await service.RunAsync(new WeighmentReportFilter());
        Assert.Null(queries.LastQuery?.FromUtc);
        Assert.Null(queries.LastQuery?.ToUtc);
        Assert.Equal(3, queries.Calls);
    }

    [Fact]
    public async Task A_from_date_after_the_to_date_is_refused_before_the_database_is_queried()
    {
        var (service, queries, _) = Create(UserRole.Supervisor);
        var later = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);
        var earlier = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        var ex = await Assert.ThrowsAsync<DomainException>(() => service.RunAsync(new WeighmentReportFilter(FromUtc: later, ToUtc: earlier)));

        Assert.Equal("report.date_range", ex.Code);
        Assert.Equal(ReportDateRange.OrderMessage, ex.Message);
        Assert.Equal(0, queries.Calls);
    }

    [Fact]
    public async Task From_after_to_is_refused_before_the_database_is_queried()
    {
        var (service, queries, _) = Create(UserRole.Supervisor);

        var ex = await Assert.ThrowsAsync<DomainException>(() => service.RunAsync(new WeighmentReportFilter(null, "50", "20")));

        Assert.Equal("report.slip_range", ex.Code);
        Assert.Contains("From", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, queries.Calls);
    }

    [Fact]
    public async Task A_report_with_too_many_slips_is_refused_instead_of_being_cut_off()
    {
        var (service, queries, _) = Create(UserRole.Supervisor);
        queries.Truncated = true;

        var ex = await Assert.ThrowsAsync<DomainException>(() => service.RunAsync(new WeighmentReportFilter()));

        Assert.Equal("report.too_large", ex.Code);
    }

    [Fact]
    public async Task Viewing_needs_the_view_reports_permission_and_exporting_the_export_permission()
    {
        var (operatorService, queries, _) = Create(UserRole.Operator);
        await Assert.ThrowsAsync<AccessDeniedException>(() => operatorService.RunAsync(new WeighmentReportFilter()));
        await Assert.ThrowsAsync<AccessDeniedException>(() => operatorService.ListVehicleTypesAsync());
        Assert.Throws<AccessDeniedException>(operatorService.RequireExport);
        Assert.Equal(0, queries.Calls);

        var (service, _, session) = Create(UserRole.Supervisor);
        service.RequireExport();
        session.Permissions.Remove(Permission.ExportReports);
        await service.RunAsync(new WeighmentReportFilter()); // may still look at the report
        Assert.Throws<AccessDeniedException>(service.RequireExport); // but not print or export it
    }
}
