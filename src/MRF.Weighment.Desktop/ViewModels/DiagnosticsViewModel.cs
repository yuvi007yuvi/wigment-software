using System.Collections.ObjectModel;
using System.Globalization;
using System.IO.Ports;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Desktop.Services;
using MRF.Weighment.Hardware;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>
/// Weighbridge diagnostics, like the WSMS Diagnostics page and the cabin agent's scan mode:
/// the raw bytes the indicator sends (hex and text), and a COM port scan that finds the port,
/// baud rate and, for demand-mode indicators, a safe request command.
/// </summary>
public sealed partial class DiagnosticsViewModel : ViewModelBase, IDisposable
{
    private readonly IndicatorMonitor _monitor;
    private readonly DispatcherTimer _timer;
    private SiteContext? _site;
    private CancellationTokenSource? _scan;

    public DiagnosticsViewModel(IServiceScopeFactory scopes, IndicatorMonitor monitor)
        : base(scopes)
    {
        _monitor = monitor;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => RefreshRaw();
    }

    public event EventHandler? Saved;

    public ObservableCollection<RawChunk> RawChunks { get; } = [];

    public ObservableCollection<ScanAttempt> Attempts { get; } = [];

    public ObservableCollection<string> Ports { get; } = [];

    [ObservableProperty] private string _connectionText = string.Empty;
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private string? _scanSummary;
    [ObservableProperty] private ScanAttempt? _selectedAttempt;
    [ObservableProperty] private string? _lastResult;

    public void Load(SiteContext site)
    {
        _site = site;
        Ports.Clear();
        foreach (var port in SerialPort.GetPortNames().Order(StringComparer.OrdinalIgnoreCase))
        {
            Ports.Add(port);
        }
    }

    /// <summary>Called when the page opens: start refreshing the raw view.</summary>
    public Task OpenAsync()
    {
        RefreshRaw();
        _timer.Start();
        return Task.CompletedTask;
    }

    public void Close() => _timer.Stop();

    public void Dispose()
    {
        _timer.Stop();
        _scan?.Cancel();
        _scan?.Dispose();
        _scan = null;
    }

    [RelayCommand]
    private async Task ScanAsync()
    {
        if (_site is null || IsScanning)
        {
            return;
        }

        if (Ports.Count == 0)
        {
            ScanSummary = "No COM ports on this PC. Check the cable and the USB-serial driver (Device Manager > Ports).";
            return;
        }

        if (!ScanGate.TryEnter())
        {
            ScanSummary = "The automatic search for the weighbridge is running. Try again in a minute.";
            return;
        }

        IsScanning = true;
        ErrorMessage = null;
        LastResult = null;
        Attempts.Clear();
        ScanSummary = "Scanning… keep a load (or a person) on the weighbridge if possible. The live indicator connection is paused.";
        _scan = new CancellationTokenSource();
        try
        {
            // A COM port can only be opened once: release it for the scan.
            await _monitor.StopAsync().ConfigureAwait(true);
            var progress = new Progress<ScanAttempt>(Attempts.Add);
            var result = await Task.Run(() => new ComPortScanner().ScanAsync(Ports.ToList(), TimeSpan.FromSeconds(3), progress, _scan.Token)).ConfigureAwait(true);

            SelectedAttempt = result.Best;
            ScanSummary = result.Best is { } best
                ? $"Weighbridge found on {best.Label}. Sample weights: {string.Join(", ", best.SampleWeights.Select(w => w.ToString(CultureInfo.CurrentCulture)))}. Select it and press 'Use selected'."
                : "No port sent readable weight data. In the indicator's setup menu set the serial output to CONTINUOUS (or find its request command in the manual), and check the cable.";
        }
        catch (OperationCanceledException)
        {
            ScanSummary = "Scan cancelled.";
        }
        finally
        {
            ScanGate.Exit();
            IsScanning = false;
            _scan.Dispose();
            _scan = null;
            await _monitor.StartAsync(_site.Configuration.Hardware).ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private void CancelScan() => _scan?.Cancel();

    [RelayCommand]
    private async Task UseSelectedAsync()
    {
        if (_site is null || SelectedAttempt is not { Readings: > 0 } chosen)
        {
            ErrorMessage = "Select a scan result that read weights.";
            return;
        }

        var settings = ComPortScanner.Apply(_site.Configuration.Hardware, chosen);
        var siteId = _site.Site.Id;
        if (await RunAsync<ConfigurationService>(async config =>
            {
                var profile = await config.GetProfileAsync().ConfigureAwait(true);
                await config.SetSiteHardwareAsync(siteId, settings, profile.Revision, $"Applied COM scan result {chosen.Label}").ConfigureAwait(true);
            }).ConfigureAwait(true))
        {
            LastResult = $"Saved: {chosen.Label}, generic frame format. Check the live weight on the Weighment page.";
            Saved?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RefreshRaw()
    {
        var live = _monitor.Current;
        ConnectionText = $"{live.State} · {live.Source}" + (live.Message is { } m ? $" · {m}" : string.Empty);
        RawChunks.Clear();
        foreach (var chunk in _monitor.RecentRaw.TakeLast(25).Reverse())
        {
            RawChunks.Add(chunk);
        }
    }
}
