using MRF.Weighment.ClientConfiguration;
using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Weighing;
using MRF.Weighment.Desktop.Services;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Desktop.ViewModels;

public sealed record StatusOption(string Label, WeighmentStatus? Status)
{
    public override string ToString() => Label;
}

/// <summary>Transaction history for the site (or only the user's own, per permissions).</summary>
public sealed partial class TransactionsViewModel : ViewModelBase
{
    private readonly SlipPreviewLauncher _slips;
    private DisplayFormat _format = DisplayFormat.Default;

    public TransactionsViewModel(IServiceScopeFactory scopes, SlipPreviewLauncher slips)
        : base(scopes)
    {
        _slips = slips;
        SelectedStatus = StatusOptions[0];
    }

    [ObservableProperty] private WeighmentRow? _selectedRow;
    [ObservableProperty] private string? _printStatus;

    private IReadOnlyList<WeighmentListItem> _items = [];

    public string SuggestedExportName => $"Operator-summary-{(FromDate ?? DateTime.Today):yyyyMMdd}-{(ToDate ?? DateTime.Today):yyyyMMdd}.xlsx";

    /// <summary>Writes the operator summary (and slip list) of the slips currently shown to an Excel file.</summary>
    public void ExportOperatorSummary(string path)
    {
        ErrorMessage = null;
        PrintStatus = null;
        if (_items.Count == 0)
        {
            ErrorMessage = "Nothing to export. Search first.";
            return;
        }

        try
        {
            var period = $"Period: {FromDate:d} to {ToDate:d} · Status: {SelectedStatus.Label}" + (string.IsNullOrWhiteSpace(Vehicle) ? string.Empty : $" · Vehicle contains '{Vehicle}'");
            var bytes = OperatorSummaryExport.Build(_items, _format.WeightValue, _format.UnitLabel, _format.Time, period);
            File.WriteAllBytes(path, bytes);
            PrintStatus = "Operator summary saved to " + path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "Could not save the file: " + ex.Message;
        }
    }

    [RelayCommand]
    private async Task PrintSelectedSlipAsync()
    {
        ErrorMessage = null;
        if (SelectedRow is null)
        {
            ErrorMessage = "Select a weighment.";
            return;
        }

        PrintStatus = null;
        if (await _slips.ShowAsync(SelectedRow.Item.Id).ConfigureAwait(true) is { } error)
        {
            ErrorMessage = error;
        }
        else
        {
            PrintStatus = _slips.LastSentMessage;
        }
    }

    public IReadOnlyList<StatusOption> StatusOptions { get; } =
    [
        new("All", null),
        new("Open", WeighmentStatus.Open),
        new("Completed", WeighmentStatus.Completed),
        new("Cancelled", WeighmentStatus.Cancelled),
    ];

    public ObservableCollection<WeighmentRow> Rows { get; } = [];

    [ObservableProperty] private DateTime? _fromDate = DateTime.Today;
    [ObservableProperty] private DateTime? _toDate = DateTime.Today;
    [ObservableProperty] private StatusOption _selectedStatus;
    [ObservableProperty] private string _vehicle = string.Empty;
    [ObservableProperty] private string _summary = string.Empty;

    public async Task LoadAsync(SiteContext site)
    {
        ArgumentNullException.ThrowIfNull(site);
        _format = site.Format;
        await SearchAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        DateTimeOffset? from = FromDate is { } f ? _format.DayRangeUtc(f).StartUtc : null;
        DateTimeOffset? to = ToDate is { } t ? _format.DayRangeUtc(t).EndUtc : null;
        var filter = new WeighmentFilter(from, to, SelectedStatus.Status, Vehicle);

        await RunAsync<WeighmentQueryService>(async queries =>
        {
            var items = await queries.ListAsync(filter).ConfigureAwait(true);
            _items = items;
            Rows.Clear();
            foreach (var item in items)
            {
                Rows.Add(new WeighmentRow(item, _format));
            }

            var completed = items.Where(i => i.Status == WeighmentStatus.Completed).ToList();
            var totalNet = completed.Sum(i => i.NetKg ?? 0m);
            Summary = $"{items.Count} weighments · {completed.Count} completed · total net {_format.WeightWithUnit(totalNet)}";
        }).ConfigureAwait(true);
    }
}
