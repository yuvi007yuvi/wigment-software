using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Desktop.Services;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>Display wrapper for one weighment in grids, formatted with the site's settings.</summary>
public sealed class WeighmentRow
{
    public WeighmentRow(WeighmentListItem item, DisplayFormat format)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(format);
        Item = item;
        Gross = format.Weight(item.GrossKg);
        Tare = format.Weight(item.TareKg);
        Net = format.Weight(item.NetKg);
        FirstWeight = format.Weight(item.FirstWeightKg);
        FirstTime = format.Time(item.FirstCapturedAtUtc);
        SecondTime = format.Time(item.SecondCapturedAtUtc);
        FirstLabel = item.Sequence == WeighmentSequence.GrossFirst ? "Gross" : "Tare";
    }

    public WeighmentListItem Item { get; }

    public string SlipNumber => Item.SlipNumber;

    public string Vehicle => Item.VehicleNumber;

    public WeighmentDirection Direction => Item.Direction;

    public WeighmentStatus Status => Item.Status;

    public string Material => Item.MaterialName;

    public string Party => Item.PartyName ?? string.Empty;

    public string Driver => Item.DriverName ?? string.Empty;

    public string Operator => Item.CreatedByName;

    public string FirstLabel { get; }

    public string FirstWeight { get; }

    public string Gross { get; }

    public string Tare { get; }

    public string Net { get; }

    public string FirstTime { get; }

    public string SecondTime { get; }

    public string Remarks => Item.Status == WeighmentStatus.Cancelled ? "Cancelled: " + Item.CancellationReason : Item.Remarks ?? string.Empty;
}
