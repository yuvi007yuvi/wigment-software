using System.Globalization;
using System.IO.Ports;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Desktop.Services;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>Weighbridge indicator settings for the current site (Configure Hardware permission).</summary>
public sealed partial class HardwareSettingsViewModel : ViewModelBase
{
    private SiteContext? _site;
    private HardwareSettings _loaded = new();

    public HardwareSettingsViewModel(IServiceScopeFactory scopes)
        : base(scopes)
    {
    }

    public event EventHandler? Saved;

    public IReadOnlyList<IndicatorConnection> Connections { get; } = Enum.GetValues<IndicatorConnection>();

    public IReadOnlyList<int> BaudRates { get; } = [1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200];

    public IReadOnlyList<SerialParity> Parities { get; } = Enum.GetValues<SerialParity>();

    public IReadOnlyList<SerialStopBits> StopBitOptions { get; } = Enum.GetValues<SerialStopBits>();

    public IReadOnlyList<WeightUnitOnWire> Units { get; } = Enum.GetValues<WeightUnitOnWire>();

    public IReadOnlyList<StabilitySource> StabilitySources { get; } = Enum.GetValues<StabilitySource>();

    public IReadOnlyList<string> AvailablePorts { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSerial), nameof(IsTcp), nameof(UsesParser))]
    private IndicatorConnection _connection;

    [ObservableProperty] private bool _autoDetect = true;
    [ObservableProperty] private string _portName = "COM1";
    [ObservableProperty] private int _baudRate = 9600;
    [ObservableProperty] private string _dataBits = "8";
    [ObservableProperty] private SerialParity _parity;
    [ObservableProperty] private SerialStopBits _stopBits = SerialStopBits.One;
    [ObservableProperty] private string _host = string.Empty;
    [ObservableProperty] private string _tcpPort = "4001";
    [ObservableProperty] private string _frameTerminator = string.Empty;
    [ObservableProperty] private string _pattern = string.Empty;
    [ObservableProperty] private string _stableValues = string.Empty;
    [ObservableProperty] private WeightUnitOnWire _unit;
    [ObservableProperty] private string _impliedDecimals = "0";
    [ObservableProperty] private StabilitySource _stabilitySource;
    [ObservableProperty] private string _thresholdKg = "20";
    [ObservableProperty] private string _windowMs = "2000";
    [ObservableProperty] private string _minimumSamples = "4";
    [ObservableProperty] private bool _dtrEnable = true;
    [ObservableProperty] private bool _rtsEnable = true;
    [ObservableProperty] private bool _reverseDigits;
    [ObservableProperty] private string _pollCommand = string.Empty;
    [ObservableProperty] private string _pollIntervalMs = "500";
    [ObservableProperty] private string? _lastResult;

    public bool IsSerial => Connection == IndicatorConnection.Serial;

    public bool IsTcp => Connection == IndicatorConnection.Tcp;

    /// <summary>The simulator always speaks the default format, so only real hardware uses the parser fields.</summary>
    public bool UsesParser => Connection is IndicatorConnection.Serial or IndicatorConnection.Tcp;

    public void Load(SiteContext site)
    {
        ArgumentNullException.ThrowIfNull(site);
        _site = site;
        _loaded = site.Configuration.Hardware;
        AvailablePorts = SerialPort.GetPortNames().Order(StringComparer.OrdinalIgnoreCase).ToList();
        OnPropertyChanged(nameof(AvailablePorts));

        var h = _loaded;
        Connection = h.Connection;
        PortName = h.Serial.PortName;
        BaudRate = h.Serial.BaudRate;
        DataBits = h.Serial.DataBits.ToString(CultureInfo.InvariantCulture);
        Parity = h.Serial.Parity;
        StopBits = h.Serial.StopBits;
        Host = h.Tcp.Host;
        TcpPort = h.Tcp.Port.ToString(CultureInfo.InvariantCulture);
        FrameTerminator = h.Parser.FrameTerminator;
        Pattern = h.Parser.Pattern;
        StableValues = string.Join(", ", h.Parser.StableStatusValues);
        Unit = h.Parser.Unit;
        ImpliedDecimals = h.Parser.ImpliedDecimals.ToString(CultureInfo.InvariantCulture);
        StabilitySource = h.Stability.Source;
        ThresholdKg = h.Stability.ThresholdKg.ToString(CultureInfo.InvariantCulture);
        WindowMs = h.Stability.WindowMilliseconds.ToString(CultureInfo.InvariantCulture);
        MinimumSamples = h.Stability.MinimumSamples.ToString(CultureInfo.InvariantCulture);
        DtrEnable = h.Serial.DtrEnable;
        RtsEnable = h.Serial.RtsEnable;
        ReverseDigits = h.Parser.ReverseDigits;
        PollCommand = h.PollCommand;
        AutoDetect = h.AutoDetect;
        PollIntervalMs = h.PollIntervalMilliseconds.ToString(CultureInfo.InvariantCulture);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        LastResult = null;
        if (_site is null)
        {
            return;
        }

        if (!TryInt(DataBits, out var dataBits) || !TryInt(TcpPort, out var tcpPort) || !TryInt(ImpliedDecimals, out var implied)
            || !TryInt(WindowMs, out var window) || !TryInt(MinimumSamples, out var samples) || !TryInt(PollIntervalMs, out var pollInterval)
            || !decimal.TryParse(ThresholdKg, NumberStyles.Number, CultureInfo.InvariantCulture, out var threshold))
        {
            ErrorMessage = "Numeric fields must contain whole numbers (threshold: a decimal number).";
            return;
        }

        var settings = _loaded with
        {
            Connection = Connection,
            AutoDetect = AutoDetect,
            Serial = new SerialSettings { PortName = PortName.Trim().ToUpperInvariant(), BaudRate = BaudRate, DataBits = dataBits, Parity = Parity, StopBits = StopBits, DtrEnable = DtrEnable, RtsEnable = RtsEnable },
            PollCommand = PollCommand,
            PollIntervalMilliseconds = pollInterval,
            Tcp = _loaded.Tcp with { Host = Host.Trim(), Port = tcpPort },
            Parser = new FrameParserSettings
            {
                FrameTerminator = FrameTerminator,
                Pattern = Pattern,
                StableStatusValues = StableValues.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                Unit = Unit,
                ImpliedDecimals = implied,
                ReverseDigits = ReverseDigits,
            },
            Stability = new StabilitySettings { Source = StabilitySource, ThresholdKg = threshold, WindowMilliseconds = window, MinimumSamples = samples },
        };

        var siteId = _site.Site.Id;
        if (await RunAsync<ConfigurationService>(async config =>
            {
                var profile = await config.GetProfileAsync().ConfigureAwait(true);
                await config.SetSiteHardwareAsync(siteId, settings, profile.Revision, null).ConfigureAwait(true);
            }).ConfigureAwait(true))
        {
            _loaded = settings;
            LastResult = "Hardware settings saved. The indicator connection has been restarted.";
            Saved?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>"First number in each frame", split on CR/LF/STX/ETX - works for many indicators (WSMS agent default).</summary>
    [RelayCommand]
    private void UseGenericFormat()
    {
        FrameTerminator = FrameParserSettings.AnyControlTerminator;
        Pattern = FrameParserSettings.GenericPattern;
        StableValues = string.Empty;
        StabilitySource = StabilitySource.Software;
        ImpliedDecimals = "0";
    }

    [RelayCommand]
    private void ResetParserToSimulatorFormat()
    {
        var defaults = new FrameParserSettings();
        FrameTerminator = defaults.FrameTerminator;
        Pattern = defaults.Pattern;
        StableValues = string.Join(", ", defaults.StableStatusValues);
        Unit = defaults.Unit;
        ImpliedDecimals = "0";
    }

    private static bool TryInt(string text, out int value) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
}
