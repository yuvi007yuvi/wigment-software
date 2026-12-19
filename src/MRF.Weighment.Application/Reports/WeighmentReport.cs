using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Application.Reports;

/// <summary>
/// What the Reports screen asks for. A blank slip bound, a null vehicle type, status or date limit means "no limit".
/// Cancelled slips are only left out when a status is chosen, so the default is to show every slip.
/// <see cref="FromUtc"/> is the start of the first day (included) and <see cref="ToUtc"/> the start of the day after the
/// last one (excluded), exactly as Slip History does for its From and To dates.
/// </summary>
public sealed record WeighmentReportFilter(
    Guid? VehicleTypeId = null,
    string? FromSlip = null,
    string? ToSlip = null,
    WeighmentStatus? Status = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null);

/// <summary>One slip in the detailed report. Weights are exact kilograms; a weight that does not exist yet is null.</summary>
public sealed record WeighmentReportRow(
    Guid Id,
    string SlipNumber,
    DateTimeOffset CapturedAtUtc,
    string VehicleNumber,
    Guid? VehicleTypeId,
    string? VehicleTypeName,
    string MaterialName,
    string? PartyName,
    string? SourceName,
    string? DestinationName,
    WeighmentDirection Direction,
    decimal? GrossKg,
    decimal? TareKg,
    decimal? NetKg,
    string? DriverName,
    WeighmentStatus Status,
    string? Remarks);

/// <summary>
/// Slip counts and total net weight for a set of slips. The net total counts completed slips only: an open
/// slip has no net weight yet and a cancelled slip did not happen, so neither adds to the tonnage.
/// </summary>
public sealed record ReportTotals(int Count, int Completed, int Open, int Cancelled, decimal NetKg)
{
    public static ReportTotals Of(IReadOnlyCollection<WeighmentReportRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return new ReportTotals(
            rows.Count,
            rows.Count(r => r.Status == WeighmentStatus.Completed),
            rows.Count(r => r.Status == WeighmentStatus.Open),
            rows.Count(r => r.Status == WeighmentStatus.Cancelled),
            rows.Where(r => r.Status == WeighmentStatus.Completed).Sum(r => r.NetKg ?? 0m));
    }
}

/// <summary>Totals for one vehicle type. <see cref="VehicleTypeId"/> is null for slips whose vehicle is not in the vehicle master.</summary>
public sealed record VehicleTypeTotals(Guid? VehicleTypeId, string VehicleTypeName, ReportTotals Totals);

/// <summary>The detailed report: every matching slip, the grand totals and the totals per vehicle type.</summary>
public sealed record WeighmentReport(IReadOnlyList<WeighmentReportRow> Rows, ReportTotals Totals, IReadOnlyList<VehicleTypeTotals> ByVehicleType)
{
    /// <summary>Name shown for slips whose vehicle has no vehicle type (not registered in the vehicle master).</summary>
    public const string NoVehicleType = "(No vehicle type)";

    /// <summary>Builds the report from its rows: totals overall and per vehicle type (by name, "no vehicle type" last).</summary>
    public static WeighmentReport From(IReadOnlyList<WeighmentReportRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var byType = rows
            .GroupBy(r => r.VehicleTypeId)
            .Select(g => new VehicleTypeTotals(g.Key, g.Key is null ? NoVehicleType : g.First().VehicleTypeName ?? NoVehicleType, ReportTotals.Of(g.ToList())))
            .OrderBy(t => t.VehicleTypeId is null)
            .ThenBy(t => t.VehicleTypeName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        return new WeighmentReport(rows, ReportTotals.Of(rows.ToList()), byType);
    }
}
