using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Application.Weighing;

/// <summary>Builds the Excel workbook for Slip History: a summary per operator plus the slip list.</summary>
public static class OperatorSummaryExport
{
    /// <param name="items">The weighments currently shown in Slip History.</param>
    /// <param name="weight">Converts kilograms to the site's display unit (numeric).</param>
    /// <param name="unitLabel">Label of that unit, e.g. "kg" or "MT".</param>
    /// <param name="time">Formats a UTC instant in site-local time.</param>
    /// <param name="periodText">Text describing the filters, shown at the top of the summary.</param>
    public static byte[] Build(
        IReadOnlyList<WeighmentListItem> items,
        Func<decimal, decimal> weight,
        string unitLabel,
        Func<DateTimeOffset?, string> time,
        string periodText)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(weight);
        ArgumentNullException.ThrowIfNull(time);

        var summary = new List<IReadOnlyList<object?>>
        {
            new object?[] { "Operator", "Total slips", "Completed", "Open", "Cancelled", "Total net (" + unitLabel + ")" },
        };

        foreach (var group in items.GroupBy(i => i.CreatedByName, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var completed = group.Where(i => i.Status == WeighmentStatus.Completed).ToList();
            summary.Add(new object?[]
            {
                group.Key,
                group.Count(),
                completed.Count,
                group.Count(i => i.Status == WeighmentStatus.Open),
                group.Count(i => i.Status == WeighmentStatus.Cancelled),
                weight(completed.Sum(i => i.NetKg ?? 0m)),
            });
        }

        var allCompleted = items.Where(i => i.Status == WeighmentStatus.Completed).ToList();
        summary.Add(new object?[]
        {
            "TOTAL",
            items.Count,
            allCompleted.Count,
            items.Count(i => i.Status == WeighmentStatus.Open),
            items.Count(i => i.Status == WeighmentStatus.Cancelled),
            weight(allCompleted.Sum(i => i.NetKg ?? 0m)),
        });
        summary.Add(Array.Empty<object?>());
        summary.Add(new object?[] { periodText });

        var slips = new List<IReadOnlyList<object?>>
        {
            new object?[] { "Operator", "Slip", "Status", "Vehicle", "Direction", "Material", "Supplier/Customer", "Gross (" + unitLabel + ")", "Tare (" + unitLabel + ")", "Net (" + unitLabel + ")", "Time in", "Time out", "Remarks" },
        };
        foreach (var i in items.OrderBy(i => i.CreatedByName, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.FirstCapturedAtUtc))
        {
            slips.Add(new object?[]
            {
                i.CreatedByName,
                i.SlipNumber,
                i.Status.ToString(),
                i.VehicleNumber,
                i.Direction.ToString(),
                i.MaterialName,
                i.PartyName,
                i.GrossKg is { } g ? weight(g) : null,
                i.TareKg is { } t ? weight(t) : null,
                i.NetKg is { } n ? weight(n) : null,
                time(i.FirstCapturedAtUtc),
                time(i.SecondCapturedAtUtc),
                i.Status == WeighmentStatus.Cancelled ? "Cancelled: " + i.CancellationReason : i.Remarks,
            });
        }

        return TabularFile.WriteXlsx([("Operator summary", summary), ("Slips", slips)]);
    }
}
