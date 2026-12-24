using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Application.Reports;

/// <summary>Trips and net weight of one vehicle type, or of one day.</summary>
public sealed record TripLine(string Name, int Trips, decimal NetKg)
{
    public decimal MetricTons => NetKg / 1000m;
}

public sealed record DayTrips(DateOnly Day, int Trips, decimal NetKg)
{
    public decimal MetricTons => NetKg / 1000m;
}

/// <summary>
/// The Trip Summary screen. A trip is a completed slip: an open slip has no net weight yet and a cancelled one did
/// not happen.
/// </summary>
public sealed record TripSummary(int Trips, decimal NetKg, IReadOnlyList<TripLine> ByVehicleType, IReadOnlyList<DayTrips> ByDay)
{
    public decimal MetricTons => NetKg / 1000m;

    /// <param name="rows">The slips of the chosen period.</param>
    /// <param name="dayOf">The site's calendar day of a capture time.</param>
    public static TripSummary From(IReadOnlyList<WeighmentReportRow> rows, Func<DateTimeOffset, DateOnly> dayOf)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(dayOf);
        var done = rows.Where(r => r.Status == WeighmentStatus.Completed).ToList();

        var byType = done
            .GroupBy(r => r.VehicleTypeId)
            .Select(g => new TripLine(
                g.Key is null ? WeighmentReport.NoVehicleType : g.First().VehicleTypeName ?? WeighmentReport.NoVehicleType,
                g.Count(),
                g.Sum(r => r.NetKg ?? 0m)))
            .OrderByDescending(t => t.NetKg)
            .ThenBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var byDay = done
            .GroupBy(r => dayOf(r.CapturedAtUtc))
            .Select(g => new DayTrips(g.Key, g.Count(), g.Sum(r => r.NetKg ?? 0m)))
            .OrderByDescending(d => d.Day)
            .ToList();

        return new TripSummary(done.Count, done.Sum(r => r.NetKg ?? 0m), byType, byDay);
    }
}
