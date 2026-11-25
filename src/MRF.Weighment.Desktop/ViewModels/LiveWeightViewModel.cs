using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Desktop.Services;
using MRF.Weighment.Hardware;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>
/// Live indicator display and, in simulator mode, a control to "drive a vehicle" onto the
/// simulated weighbridge. Display only: captures always go through
/// <see cref="IndicatorMonitor.TryGetCapturableWeight"/>.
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

    [ObservableProperty] private string _weightText = "-----";
    [ObservableProperty] private string _unitLabel = "kg";
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private bool _isStable;
    [ObservableProperty] private bool _isReceiving;
    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private bool _isSimulator;
    [ObservableProperty] private string _simulatorTargetText = "0";
    [ObservableProperty] private string? _simulatorError;

    public IndicatorMonitor Monitor => _monitor;

    public async Task StartAsync(HardwareSettings hardware, DisplayFormat format)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        _format = format;
        UnitLabel = format.UnitLabel;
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
        IsStable = IsReceiving && live.IsStable;
        WeightText = IsReceiving && live.Kilograms is { } kg ? FormatSigned(kg) : "-----";
        StatusText = live.State switch
        {
            IndicatorState.Disabled => "No indicator configured – manual entry",
            IndicatorState.Receiving => (live.IsStable ? "STABLE" : "MOTION") + $" · {live.Source}",
            _ => live.Message ?? live.State.ToString(),
        };
    }

    private string FormatSigned(decimal kg) => kg < 0 ? "-" + _format.Weight(-kg) : _format.Weight(kg);
}
