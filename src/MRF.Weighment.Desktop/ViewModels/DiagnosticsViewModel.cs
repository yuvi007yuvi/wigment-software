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
    [ObservableProperty] private string _rawSummary = string.Empty;
    [ObservableProperty] private string _testPort = string.Empty;
    [ObservableProperty] private string _portReport = string.Empty;
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private string? _scanSummary;
    [ObservableProperty] private ScanAttempt? _selectedAttempt;
    [ObservableProperty] private string? _lastResult;

    public void Load(SiteContext site)
    {
        _site = site;
        if (string.IsNullOrWhiteSpace(TestPort))
        {
            TestPort = site.Configuration.Hardware.Serial.PortName;
        }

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
    private Task ScanAsync() => RunScanAsync(deep: false);

    /// <summary>Slower and wider: other data formats, handshake settings and speeds. Listens only.</summary>
    [RelayCommand]
    private Task DeepScanAsync() => RunScanAsync(deep: true);

    private async Task RunScanAsync(bool deep)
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
        ScanSummary = deep
            ? "Deep scan… this takes several minutes (about 50 tries per port). Keep a load (or a person) on the weighbridge if possible. The live indicator connection is paused."
            : "Scanning… keep a load (or a person) on the weighbridge if possible. The live indicator connection is paused.";
        _scan = new CancellationTokenSource();
        try
        {
            // A COM port can only be opened once: release it for the scan.
            await _monitor.StopAsync().ConfigureAwait(true);
            var progress = new Progress<ScanAttempt>(Attempts.Add);
            var ports = Ports.ToList();
            var token = _scan.Token;
            var result = deep
                ? await Task.Run(() => new ComPortScanner().DeepScanAsync(ports, TimeSpan.FromSeconds(2), progress, token)).ConfigureAwait(true)
                : await Task.Run(() => new ComPortScanner().ScanAsync(ports, TimeSpan.FromSeconds(3), progress, token)).ConfigureAwait(true);

            SelectedAttempt = result.Best;
            if (result.Best is { } best)
            {
                ScanSummary = $"Weighbridge found on {best.Label}. Sample weights: {string.Join(", ", best.SampleWeights.Select(w => w.ToString(CultureInfo.CurrentCulture)))}. Select it and press 'Use selected'.";
            }
            else if (result.Attempts.FirstOrDefault(a => a.Bytes > 0) is { } heard)
            {
                ScanSummary = $"Data arrives on {heard.Label} ({heard.Bytes} bytes, e.g. \"{heard.SampleText}\") but it was not read as a weight. The indicator uses a format the app does not know yet: send a photo of this table and of the Raw indicator data.";
            }
            else
            {
                ScanSummary = deep
                    ? "Nothing arrived on any combination. Use 'Check port and lines' and the loopback test below to tell a PC fault from a cable or indicator fault, and check the indicator's serial output setting."
                    : "No port sent readable weight data. Try the Deep scan, check the cable (a crossed null-modem cable may be needed) and set the indicator's serial output to CONTINUOUS.";
            }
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

    /// <summary>Opens the chosen port and watches its signal lines and incoming bytes for a few seconds.</summary>
    [RelayCommand]
    private Task CheckPortAsync() => RunPortTestAsync(loopback: false);

    /// <summary>Sends a test text and expects it back; needs the sending and receiving pins joined.</summary>
    [RelayCommand]
    private Task LoopbackAsync() => RunPortTestAsync(loopback: true);

    private async Task RunPortTestAsync(bool loopback)
    {
        if (_site is null || IsScanning)
        {
            return;
        }

        var port = string.IsNullOrWhiteSpace(TestPort) ? _site.Configuration.Hardware.Serial.PortName : TestPort.Trim().ToUpperInvariant();
        if (!ScanGate.TryEnter())
        {
            PortReport = "A scan is running. Wait for it to finish, or cancel it.";
            return;
        }

        IsScanning = true;
        PortReport = loopback ? $"Loopback test on {port}…" : $"Checking {port}: watching for 5 seconds…";
        _scan = new CancellationTokenSource();
        try
        {
            await _monitor.StopAsync().ConfigureAwait(true);
            var settings = _site.Configuration.Hardware.Serial with { PortName = port };
            var token = _scan.Token;
            var tester = new SerialPortTester();
            var check = await Task.Run(() => loopback
                ? tester.LoopbackAsync(settings, TimeSpan.FromSeconds(2), token)
                : tester.CheckAsync(settings, TimeSpan.FromSeconds(5), token)).ConfigureAwait(true);
            PortReport = check.Report;
        }
        catch (OperationCanceledException)
        {
            PortReport = "Test cancelled.";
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
        var bytes = 0;
        foreach (var chunk in _monitor.RecentRaw.TakeLast(25).Reverse())
        {
            RawChunks.Add(chunk);
            bytes += chunk.Hex.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        }

        RawSummary = RawChunks.Count == 0
            ? "Nothing received yet. Anything the indicator sends appears here at once."
            : $"{RawChunks.Count} chunk(s), {bytes} byte(s) in the list below.";
    }
}
