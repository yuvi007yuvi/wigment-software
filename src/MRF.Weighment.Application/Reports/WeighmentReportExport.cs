using MRF.Weighment.Application.Common;

namespace MRF.Weighment.Application.Reports;

/// <summary>
/// Builds the Excel workbook for the Reports screen with the same helper and layout as the Slip History
/// operator summary: a summary sheet (here, one row per vehicle type plus TOTAL) and the slip list.
/// </summary>
public static class WeighmentReportExport
{
    /// <param name="report">The report as shown on screen.</param>
    /// <param name="weight">Converts kilograms to the site's display unit (numeric).</param>
    /// <param name="unitLabel">Label of that unit, e.g. "kg" or "MT".</param>
    /// <param name="time">Formats a UTC instant in site-local time.</param>
    /// <param name="filterText">Text describing the filters, shown under the summary.</param>
    public static byte[] Build(
        WeighmentReport report,
        Func<decimal, decimal> weight,
        string unitLabel,
        Func<DateTimeOffset?, string> time,
        string filterText)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(weight);
        ArgumentNullException.ThrowIfNull(time);

        var summary = new List<IReadOnlyList<object?>>
        {
            new object?[] { "Vehicle type", "Total slips", "Completed", "Open", "Cancelled", "Total net (" + unitLabel + ")" },
        };

        foreach (var type in report.ByVehicleType)
        {
            summary.Add(SummaryRow(type.VehicleTypeName, type.Totals, weight));
        }

        summary.Add(SummaryRow("TOTAL", report.Totals, weight));
        summary.Add(Array.Empty<object?>());
        summary.Add(new object?[] { filterText });
        summary.Add(new object?[] { "Total net counts completed slips only; open and cancelled slips are counted but carry no tonnage." });

        var slips = new List<IReadOnlyList<object?>>
        {
            new object?[]
            {
                "Slip no", "Date & time", "Vehicle no", "Vehicle type", "Material", "Party", "Source", "Destination", "Direction",
                "Gross (" + unitLabel + ")", "Tare (" + unitLabel + ")", "Net (" + unitLabel + ")", "Driver", "Status", "Remarks",
            },
        };

        foreach (var r in report.Rows)
        {
            slips.Add(new object?[]
            {
                r.SlipNumber,
                time(r.CapturedAtUtc),
                r.VehicleNumber,
                r.VehicleTypeName ?? WeighmentReport.NoVehicleType,
                r.MaterialName,
                r.PartyName,
                r.SourceName,
                r.DestinationName,
                r.Direction.ToString(),
                r.GrossKg is { } g ? weight(g) : null,
                r.TareKg is { } t ? weight(t) : null,
                r.NetKg is { } n ? weight(n) : null,
                r.DriverName,
                r.Status.ToString(),
                r.Remarks,
            });
        }

        slips.Add(new object?[]
        {
            "TOTAL", report.Totals.Count, null, null, null, null, null, null, null, null, null,
            weight(report.Totals.NetKg), null, null, $"Net total of {report.Totals.Completed} completed slip(s)",
        });

        return TabularFile.WriteXlsx([("By vehicle type", summary), ("Slips", slips)]);
    }

    private static object?[] SummaryRow(string name, ReportTotals totals, Func<decimal, decimal> weight) =>
        [name, totals.Count, totals.Completed, totals.Open, totals.Cancelled, weight(totals.NetKg)];
}
