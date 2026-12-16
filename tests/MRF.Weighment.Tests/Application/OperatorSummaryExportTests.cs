using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Weighing;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Tests.Application;

public class OperatorSummaryExportTests
{
    private static WeighmentListItem Slip(string op, WeighmentStatus status, decimal? secondKg) => new(
        Guid.NewGuid(), "S-1", WeighmentDirection.Inward, WeighmentSequence.GrossFirst, status, "UP80AB1234",
        Guid.NewGuid(), "Plastic", null, null, null, null, null, 15000m, DateTimeOffset.UtcNow, WeightCaptureMode.Automatic,
        secondKg, secondKg is null ? null : DateTimeOffset.UtcNow, secondKg is null ? null : WeightCaptureMode.Automatic,
        Guid.NewGuid(), op, status == WeighmentStatus.Cancelled ? "wrong" : null, 1);

    [Fact]
    public void Summary_sheet_has_one_row_per_operator_plus_total()
    {
        var items = new[]
        {
            Slip("Ravi", WeighmentStatus.Completed, 5000m),
            Slip("Ravi", WeighmentStatus.Open, null),
            Slip("Anil", WeighmentStatus.Completed, 4000m),
        };

        var bytes = OperatorSummaryExport.Build(items, kg => kg, "kg", t => t?.ToString("u") ?? string.Empty, "Period");
        var rows = MRF.Weighment.Application.Common.TabularFile.ReadXlsx(new MemoryStream(bytes));

        Assert.Equal(new[] { "Operator", "Total slips", "Completed", "Open", "Cancelled", "Total net (kg)" }, rows[0]);
        Assert.Equal(new[] { "Anil", "1", "1", "0", "0", "10000" }, rows[1]);
        Assert.Equal(new[] { "Ravi", "2", "1", "1", "0", "10000" }, rows[2]);
        Assert.Equal(new[] { "TOTAL", "3", "2", "1", "0", "20000" }, rows[3]);
    }
}
