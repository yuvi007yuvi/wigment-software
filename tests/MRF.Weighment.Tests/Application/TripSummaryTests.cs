using MRF.Weighment.Application.Reports;
using MRF.Weighment.Domain.Weighing;
using Xunit;

namespace MRF.Weighment.Tests.Application;

public class TripSummaryTests
{
    private static readonly Guid Tipper = Guid.NewGuid();

    private static WeighmentReportRow Row(string time, decimal net, Guid? type, WeighmentStatus status = WeighmentStatus.Completed) =>
        new(Guid.NewGuid(), "1", DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture), "UP81", type,
            type is null ? null : "Tipper", "Waste", null, null, null, WeighmentDirection.Inward, null, null, net, null, status, null);

    [Fact]
    public void Counts_completed_trips_by_vehicle_type_and_by_the_sites_day()
    {
        var summary = TripSummary.From(
            [
                Row("2026-12-13T10:00:00Z", 2000m, Tipper),
                Row("2026-12-13T20:00:00Z", 1500m, Tipper), // already the 14th in India
                Row("2026-12-14T08:00:00Z", 500m, null),
                Row("2026-12-14T09:00:00Z", 900m, Tipper, WeighmentStatus.Cancelled),
            ],
            utc => DateOnly.FromDateTime(utc.ToOffset(TimeSpan.FromHours(5.5)).Date));

        Assert.Equal(3, summary.Trips);
        Assert.Equal(4m, summary.MetricTons);
        Assert.Equal([new TripLine("Tipper", 2, 3500m), new TripLine(WeighmentReport.NoVehicleType, 1, 500m)], summary.ByVehicleType);
        Assert.Equal([new DayTrips(new DateOnly(2026, 12, 14), 2, 2000m), new DayTrips(new DateOnly(2026, 12, 13), 1, 2000m)], summary.ByDay);
    }
}
