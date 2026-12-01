using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Hardware;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>
/// Live indicator display (WeighT360Pro style: big zero-padded digits, Conn/Read/Stab/Disc lamps,
/// under-zero warning) and, in simulator mode, a control to "drive a vehicle" on. Display only:
/// captures always go through <see cref="IndicatorMonitor.TryGetCapturableWeight"/>.
/// </summary>
public sealed partial class LiveWeightViewModel : ObservableObject
{
    private readonly IndicatorMonitor _monitor;
    private readonly SimulatedWeighbridge _simulator;
    private DisplayFormat _format = DisplayFormat.Default;

    public LiveWeightViewModel(IndicatorMonitor monitor, SimulatedWeighbridge simulator)
    {
        _monitor = monitor;
        _simulator = simulator;
        _monitor.Changed += (_, live) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Apply(live));
        Apply(_monitor.Current);
    }

    /// <summary>Raised on the UI thread after every update (the weighment summary recalculates).</summary>
    public event EventHandler? Updated;

    [ObservableProperty] private string _weightText = "-----";
    [ObservableProperty] private string _unitLabel = "KG";
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private bool _isStable;
    [ObservableProperty] private bool _isReceiving;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isDisconnected;
    [ObservableProperty] private bool _isNegative;
    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private bool _isSimulator;

    /// <summary>Progress of the automatic search for the indicator (empty when there is nothing to say).</summary>
    [ObservableProperty] private string _autoFindText = string.Empty;
    [ObservableProperty] private string _simulatorTargetText = "0";
    [ObservableProperty] private string? _simulatorError;

    /// <summary>Latest reading in kg while receiving (display/summary only).</summary>
    public decimal? Kilograms { get; private set; }

    public IndicatorMonitor Monitor => _monitor;

    public DisplayFormat Format => _format;

    public async Task StartAsync(HardwareSettings hardware, DisplayFormat format)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        _format = format;
        UnitLabel = format.UnitLabel.ToUpperInvariant();
        IsSimulator = hardware.Connection == IndicatorConnection.Simulator;
        await _monitor.StartAsync(hardware).ConfigureAwait(true);
        Apply(_monitor.Current);
    }

    [RelayCommand]
    private void ApplySimulatorTarget()
    {
        SimulatorError = null;
        if (!_format.TryParseWeight(SimulatorTargetText, out var kg, out var error)
            && !decimal.TryParse(SimulatorTargetText, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out kg))
        {
            SimulatorError = error;
            return;
        }

        _simulator.TargetKilograms = kg;
    }

    [RelayCommand]
    private void SimulatorEmpty() => _simulator.TargetKilograms = 0;

    private void Apply(LiveWeight live)
    {
        IsEnabled = live.State != IndicatorState.Disabled;
        IsReceiving = live.State == IndicatorState.Receiving;
        IsConnected = live.State is IndicatorState.Receiving or IndicatorState.NoData;
        IsDisconnected = live.State is IndicatorState.Disconnected or IndicatorState.Connecting;
        IsStable = IsReceiving && live.IsStable;
        Kilograms = IsReceiving ? live.Kilograms : null;
        IsNegative = Kilograms < 0;
        WeightText = Kilograms is { } kg ? Pad(kg < 0 ? "-" + _format.Weight(-kg) : _format.Weight(kg)) : "-----";
        StatusText = live.State switch
        {
            IndicatorState.Disabled => "No indicator configured – manual entry",
            IndicatorState.Receiving => (live.IsStable ? "STABLE" : "MOTION") + $" · {live.Source}",
            _ => live.Message ?? live.State.ToString(),
        };
        Updated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>WSMS shows at least five digits (e.g. 00980) like a physical indicator.</summary>
    private static string Pad(string text) => text.StartsWith('-') || text.Contains('.', StringComparison.Ordinal) || text.Contains(',', StringComparison.Ordinal) ? text : text.PadLeft(5, '0');
}
