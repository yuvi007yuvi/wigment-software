using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Reports;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Desktop.Services;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>One card: a vehicle type or a day, with its trips and metric tons.</summary>
public sealed record TripCard(string Title, string Trips, string Tons);

/// <summary>Trips and metric tons of the chosen days, by vehicle type and day by day.</summary>
public sealed partial class TripSummaryViewModel : ViewModelBase
{
    private DisplayFormat _format = DisplayFormat.Default;

    public TripSummaryViewModel(IServiceScopeFactory scopes)
        : base(scopes)
    {
    }

    [ObservableProperty] private DateTime? _fromDate = DateTime.Today.AddDays(-6);
    [ObservableProperty] private DateTime? _toDate = DateTime.Today;
    [ObservableProperty] private string _totalTrips = "0";
    [ObservableProperty] private string _totalTons = "0.000";
    [ObservableProperty] private string _totalDays = "0";
    [ObservableProperty] private IReadOnlyList<TripCard> _vehicleTypes = [];
    [ObservableProperty] private IReadOnlyList<TripCard> _days = [];
    [ObservableProperty] private bool _isEmpty = true;

    public void Load(SiteContext site)
    {
        ArgumentNullException.ThrowIfNull(site);
        _format = site.Format;
        Clear();
    }

    /// <summary>Called when the page is opened, so it always shows the latest slips.</summary>
    public Task OpenAsync() => RefreshAsync();

    [RelayCommand]
    private Task TodayAsync() => ShowDaysAsync(1);

    [RelayCommand]
    private Task LastWeekAsync() => ShowDaysAsync(7);

    [RelayCommand]
    private Task LastMonthAsync() => ShowDaysAsync(30);

    private Task ShowDaysAsync(int count)
    {
        var today = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, _format.TimeZone).Date;
        ToDate = today;
        FromDate = today.AddDays(1 - count);
        return RefreshAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (ReportDateRange.Validate(FromDate, ToDate) is { } dateError)
        {
            ErrorMessage = dateError;
            return;
        }

        DateTimeOffset? fromUtc = FromDate is { } fromDay ? _format.DayRangeUtc(fromDay).StartUtc : null;
        DateTimeOffset? toUtc = ToDate is { } toDay ? _format.DayRangeUtc(toDay).EndUtc : null;
        var filter = new WeighmentReportFilter(Status: Domain.Weighing.WeighmentStatus.Completed, FromUtc: fromUtc, ToUtc: toUtc);

        WeighmentReport? report = null;
        if (!await RunAsync<WeighmentReportService>(async s => report = await s.RunAsync(filter).ConfigureAwait(true)).ConfigureAwait(true) || report is null)
        {
            Clear();
            return;
        }

        var zone = _format.TimeZone;
        var summary = TripSummary.From(report.Rows, utc => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utc, zone).Date));
        TotalTrips = Count(summary.Trips);
        TotalTons = Tons(summary.MetricTons);
        TotalDays = Count(summary.ByDay.Count);
        VehicleTypes = summary.ByVehicleType.Select(t => new TripCard(t.Name, Count(t.Trips), Tons(t.MetricTons))).ToList();
        Days = summary.ByDay
            .Select(d => new TripCard(_format.Date(d.Day.ToDateTime(TimeOnly.MinValue)), Count(d.Trips), Tons(d.MetricTons)))
            .ToList();
        IsEmpty = summary.Trips == 0;
    }

    private void Clear()
    {
        TotalTrips = "0";
        TotalTons = Tons(0m);
        TotalDays = "0";
        VehicleTypes = [];
        Days = [];
        IsEmpty = true;
    }

    private static string Count(int value) => value.ToString("N0", CultureInfo.CurrentCulture);

    private static string Tons(decimal value) => value.ToString("N3", CultureInfo.CurrentCulture);
}
