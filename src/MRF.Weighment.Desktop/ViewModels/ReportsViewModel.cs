using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Masters;
using MRF.Weighment.Application.Reports;
using MRF.Weighment.Application.Security;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Desktop.Services;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Weighing;
using MRF.Weighment.Printing;
using Serilog;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>One choice in the vehicle type filter. A null <see cref="Id"/> is "all vehicle types".</summary>
public sealed record VehicleTypeOption(Guid? Id, string Label)
{
    public override string ToString() => Label;
}

/// <summary>One slip of the report as shown in the grid, formatted with the site's settings.</summary>
public sealed class ReportGridRow
{
    public ReportGridRow(WeighmentReportRow row, DisplayFormat format)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(format);
        SlipNumber = row.SlipNumber;
        DateAndTime = format.Time(row.CapturedAtUtc);
        Vehicle = row.VehicleNumber;
        VehicleType = row.VehicleTypeName ?? WeighmentReport.NoVehicleType;
        Material = row.MaterialName;
        Party = row.PartyName ?? string.Empty;
        Source = row.SourceName ?? string.Empty;
        Destination = row.DestinationName ?? string.Empty;
        Direction = row.Direction;
        Gross = format.Weight(row.GrossKg);
        Tare = format.Weight(row.TareKg);
        Net = format.Weight(row.NetKg);
        Driver = row.DriverName ?? string.Empty;
        Status = row.Status;
        Remarks = row.Remarks ?? string.Empty;
    }

    public string SlipNumber { get; }

    public string DateAndTime { get; }

    public string Vehicle { get; }

    public string VehicleType { get; }

    public string Material { get; }

    public string Party { get; }

    public string Source { get; }

    public string Destination { get; }

    public WeighmentDirection Direction { get; }

    public string Gross { get; }

    public string Tare { get; }

    public string Net { get; }

    public string Driver { get; }

    public WeighmentStatus Status { get; }

    public string Remarks { get; }
}

/// <summary>One line of the "totals by vehicle type" table.</summary>
public sealed class ReportTypeTotalRow
{
    public ReportTypeTotalRow(VehicleTypeTotals totals, DisplayFormat format)
    {
        ArgumentNullException.ThrowIfNull(totals);
        ArgumentNullException.ThrowIfNull(format);
        VehicleType = totals.VehicleTypeName;
        Slips = totals.Totals.Count;
        Completed = totals.Totals.Completed;
        Open = totals.Totals.Open;
        Cancelled = totals.Totals.Cancelled;
        Net = format.Weight(totals.Totals.NetKg);
    }

    public string VehicleType { get; }

    public int Slips { get; }

    public int Completed { get; }

    public int Open { get; }

    public int Cancelled { get; }

    public string Net { get; }
}

/// <summary>
/// The Reports screen: a detailed report of the site's slips by date, vehicle type and slip number range, with
/// totals, that can be printed or saved to Excel straight from the screen.
/// </summary>
public sealed partial class ReportsViewModel : ViewModelBase
{
    private const string AllVehicleTypes = "All vehicle types";

    private readonly SessionState _session;
    private readonly ReportRenderer _renderer;
    private readonly ReportPrinter _printer;
    private SiteContext? _site;
    private DisplayFormat _format = DisplayFormat.Default;

    // The report on screen, with the text of the filters it was run with: print and Excel use exactly this.
    private WeighmentReport? _report;
    private string _reportFilterText = string.Empty;
    private Guid? _lastUserId;

    public ReportsViewModel(IServiceScopeFactory scopes, SessionState session, ReportRenderer renderer, ReportPrinter printer)
        : base(scopes)
    {
        _session = session;
        _renderer = renderer;
        _printer = printer;
        _selectedStatus = StatusOptions[0];
        VehicleTypes.Add(new VehicleTypeOption(null, AllVehicleTypes));
        _selectedVehicleType = VehicleTypes[0];
    }

    public ObservableCollection<VehicleTypeOption> VehicleTypes { get; } = [];

    /// <summary>Every status by default, so cancelled slips are shown (with their status) and nothing is left out silently.</summary>
    public IReadOnlyList<StatusOption> StatusOptions { get; } =
    [
        new("All (cancelled shown)", null),
        new("Completed", WeighmentStatus.Completed),
        new("Open", WeighmentStatus.Open),
        new("Cancelled", WeighmentStatus.Cancelled),
    ];

    public ObservableCollection<ReportGridRow> Rows { get; } = [];

    public ObservableCollection<ReportTypeTotalRow> TypeTotals { get; } = [];

    // Both dates start empty (no date limit), so the first report is every slip, as before; Slip History starts at today instead.
    [ObservableProperty] private DateTime? _fromDate;
    [ObservableProperty] private DateTime? _toDate;
    [ObservableProperty] private VehicleTypeOption? _selectedVehicleType;
    [ObservableProperty] private string _fromSlip = string.Empty;
    [ObservableProperty] private string _toSlip = string.Empty;
    [ObservableProperty] private StatusOption _selectedStatus;
    [ObservableProperty] private string _summary = "Choose the filters and press Show report.";
    [ObservableProperty] private string _totalsText = string.Empty;
    [ObservableProperty] private string? _statusMessage;
    [ObservableProperty] private bool _hasRows;
    [ObservableProperty] private string _unitLabel = DisplayFormat.Default.UnitLabel;

    /// <summary>Printing and Excel need the Export reports permission; the buttons are hidden without it.</summary>
    public bool CanExport => _session.IsSignedIn && _session.Permissions.Contains(Permission.ExportReports);

    /// <summary>File name offered when saving: the chosen dates (today when none) and, when one is chosen, the vehicle type.</summary>
    public string SuggestedExportName
    {
        get
        {
            var type = SelectedVehicleType?.Id is null ? string.Empty : "-" + SelectedVehicleType.Label.Replace(' ', '-');
            var dates = (FromDate, ToDate) switch
            {
                ({ } from, { } to) => $"{from:yyyyMMdd}-{to:yyyyMMdd}",
                ({ } from, null) => $"from-{from:yyyyMMdd}",
                (null, { } to) => $"to-{to:yyyyMMdd}",
                _ => $"{DateTime.Today:yyyyMMdd}",
            };
            var name = $"Weighment-report{type}-{dates}";
            return string.Concat(name.Split(Path.GetInvalidFileNameChars())) + ".xlsx";
        }
    }

    /// <summary>Called after sign-in and after the site settings changed.</summary>
    public async Task LoadAsync(SiteContext site)
    {
        ArgumentNullException.ThrowIfNull(site);
        _site = site;
        _format = site.Format;
        UnitLabel = _format.UnitLabel;
        OnPropertyChanged(nameof(CanExport));

        // A different user may have signed in: never show the previous user's report.
        if (_session.IsSignedIn && _lastUserId != _session.UserId)
        {
            _lastUserId = _session.UserId;
            ClearReport("Choose the filters and press Show report.");
        }

        await LoadVehicleTypesAsync().ConfigureAwait(true);
    }

    /// <summary>Called when the page is opened, so vehicle types added since are in the filter.</summary>
    public Task OpenAsync() => LoadVehicleTypesAsync();

    private async Task LoadVehicleTypesAsync()
    {
        IReadOnlyList<VehicleTypeSummary> types = [];
        if (!await RunAsync<WeighmentReportService>(async s => types = await s.ListVehicleTypesAsync().ConfigureAwait(true)).ConfigureAwait(true))
        {
            return;
        }

        var keep = SelectedVehicleType?.Id;
        VehicleTypes.Clear();
        VehicleTypes.Add(new VehicleTypeOption(null, AllVehicleTypes));
        foreach (var type in types)
        {
            VehicleTypes.Add(new VehicleTypeOption(type.Id, type.IsActive ? type.Name : type.Name + " (inactive)"));
        }

        SelectedVehicleType = VehicleTypes.FirstOrDefault(o => o.Id == keep) ?? VehicleTypes[0];
    }

    [RelayCommand]
    private async Task ShowReportAsync()
    {
        StatusMessage = null;

        if (ReportDateRange.Validate(FromDate, ToDate) is { } dateError)
        {
            ErrorMessage = dateError;
            return;
        }

        // Whole days at the site, converted the way Slip History does: from the start of the From day up to the start of the day after To.
        DateTimeOffset? fromUtc = FromDate is { } fromDay ? _format.DayRangeUtc(fromDay).StartUtc : null;
        DateTimeOffset? toUtc = ToDate is { } toDay ? _format.DayRangeUtc(toDay).EndUtc : null;
        var filter = new WeighmentReportFilter(SelectedVehicleType?.Id, FromSlip.Trim(), ToSlip.Trim(), SelectedStatus.Status, fromUtc, toUtc);

        if (SlipNumberRange.Validate(filter.FromSlip, filter.ToSlip) is { } rangeError)
        {
            ErrorMessage = rangeError;
            return;
        }

        // Worded now, from what was asked for, so print and Excel always show the filters the report on screen was run with.
        var filterText = DescribeFilter(filter);
        WeighmentReport? report = null;
        if (!await RunAsync<WeighmentReportService>(async s => report = await s.RunAsync(filter).ConfigureAwait(true)).ConfigureAwait(true) || report is null)
        {
            ClearReport("No report to show.");
            return;
        }

        Display(report, filterText);
    }

    [RelayCommand]
    private void ClearFilters()
    {
        FromDate = null;
        ToDate = null;
        SelectedVehicleType = VehicleTypes[0];
        FromSlip = string.Empty;
        ToSlip = string.Empty;
        SelectedStatus = StatusOptions[0];
        ErrorMessage = null;
        StatusMessage = null;
        ClearReport("Choose the filters and press Show report.");
    }

    /// <summary>Renders the report on screen to the default printer.</summary>
    [RelayCommand]
    private async Task PrintAsync()
    {
        StatusMessage = null;
        if (_report is null || _report.Rows.Count == 0)
        {
            ErrorMessage = "There is nothing to print. Show a report with at least one slip first.";
            return;
        }

        if (!await AuthorizeExportAsync().ConfigureAwait(true))
        {
            return;
        }

        var report = _report;
        var info = BuildPrintInfo();
        IReadOnlyList<byte[]> pages;
        IsBusy = true;
        try
        {
            pages = await Task.Run(() => _renderer.RenderImages(report, info)).ConfigureAwait(true);
        }
#pragma warning disable CA1031 // A report that cannot be drawn is reported to the user, not allowed to crash the screen.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.Error(ex, "Rendering the report for printing failed");
            ErrorMessage = "The report could not be prepared for printing. Details were written to the log.";
            return;
        }
        finally
        {
            IsBusy = false;
        }

        var result = _printer.Print(pages, info.Title);
        ErrorMessage = result.Error;
        StatusMessage = result.Note;
    }

    /// <summary>Writes the report on screen to an Excel file (same layout as the Slip History operator summary).</summary>
    public async Task ExportToExcelAsync(string path)
    {
        ErrorMessage = null;
        StatusMessage = null;
        if (_report is null || _report.Rows.Count == 0)
        {
            ErrorMessage = "There is nothing to export. Show a report with at least one slip first.";
            return;
        }

        if (!await AuthorizeExportAsync().ConfigureAwait(true))
        {
            return;
        }

        try
        {
            var bytes = WeighmentReportExport.Build(_report, _format.WeightValue, _format.UnitLabel, _format.Time, _reportFilterText);
            await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(true);
            StatusMessage = "Excel report saved to " + path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "Could not save the file: " + ex.Message;
        }
    }

    private Task<bool> AuthorizeExportAsync() =>
        RunAsync<WeighmentReportService>(s =>
        {
            s.RequireExport();
            return Task.CompletedTask;
        });

    private void Display(WeighmentReport report, string filterText)
    {
        _report = report;
        _reportFilterText = filterText;

        Rows.Clear();
        foreach (var row in report.Rows)
        {
            Rows.Add(new ReportGridRow(row, _format));
        }

        TypeTotals.Clear();
        foreach (var type in report.ByVehicleType)
        {
            TypeTotals.Add(new ReportTypeTotalRow(type, _format));
        }

        HasRows = report.Rows.Count > 0;
        var t = report.Totals;
        if (t.Count == 0)
        {
            Summary = "No slips match these filters.";
            TotalsText = string.Empty;
            return;
        }

        Summary = "Showing " + filterText;
        TotalsText = string.Create(
            CultureInfo.CurrentCulture,
            $"TOTAL: {t.Count} slip(s) · {t.Completed} completed · {t.Open} open · {t.Cancelled} cancelled · Net weight of completed slips: {_format.WeightWithUnit(t.NetKg)}");
    }

    private void ClearReport(string summary)
    {
        _report = null;
        _reportFilterText = string.Empty;
        Rows.Clear();
        TypeTotals.Clear();
        HasRows = false;
        TotalsText = string.Empty;
        Summary = summary;
    }

    private string DescribeFilter(WeighmentReportFilter filter) =>
        $"Date: {ReportDateRange.Describe(FromDate, ToDate, _format.Date)} · Vehicle type: {SelectedVehicleType?.Label ?? AllVehicleTypes} · Slip no: {SlipNumberRange.Describe(filter.FromSlip, filter.ToSlip)} · Status: {SelectedStatus.Label}";

    private ReportPrintInfo BuildPrintInfo()
    {
        var site = _site ?? throw new InvalidOperationException("The site settings have not been loaded.");
        return new ReportPrintInfo(
            "Weighment report",
            site.Client.Name,
            $"{site.Site.Code} – {site.Site.Name}",
            _reportFilterText,
            _format.UnitLabel,
            kg => _format.Weight(kg),
            _format.Time,
            _session.User.DisplayName,
            _format.Time(DateTimeOffset.UtcNow));
    }
}
