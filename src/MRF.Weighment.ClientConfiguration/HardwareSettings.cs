using System.Text.RegularExpressions;

namespace MRF.Weighment.ClientConfiguration;

public enum IndicatorConnection
{
    /// <summary>No indicator: weights are entered manually.</summary>
    None = 0,

    /// <summary>Built-in simulated weighbridge, for development, testing and training.</summary>
    Simulator = 1,

    /// <summary>RS-232 or USB-serial (virtual COM port).</summary>
    Serial = 2,

    /// <summary>Indicator or serial-to-Ethernet converter reachable over TCP.</summary>
    Tcp = 3,
}

public enum SerialParity
{
    None = 0,
    Odd = 1,
    Even = 2,
    Mark = 3,
    Space = 4,
}

public enum SerialStopBits
{
    One = 1,
    Two = 2,
    OnePointFive = 3,
}

public enum WeightUnitOnWire
{
    Kilogram = 0,
    Tonne = 1,
    Gram = 2,
}

public enum StabilitySource
{
    /// <summary>Stable when consecutive readings stay within the threshold for the window.</summary>
    Software = 0,

    /// <summary>Trust the indicator's own stable/motion flag.</summary>
    IndicatorFlag = 1,

    /// <summary>Both the indicator flag and the software check must agree (strictest).</summary>
    Both = 2,
}

public sealed record SerialSettings
{
    public string PortName { get; init; } = "COM1";

    public int BaudRate { get; init; } = 9600;

    public int DataBits { get; init; } = 8;

    public SerialParity Parity { get; init; } = SerialParity.None;

    public SerialStopBits StopBits { get; init; } = SerialStopBits.One;

    /// <summary>Raise DTR after opening. Many USB-serial indicator cables send nothing without it.</summary>
    public bool DtrEnable { get; init; } = true;

    /// <summary>Raise RTS after opening.</summary>
    public bool RtsEnable { get; init; } = true;
}

public sealed record TcpSettings
{
    public string Host { get; init; } = string.Empty;

    public int Port { get; init; } = 4001;

    public int ConnectTimeoutSeconds { get; init; } = 5;
}

/// <summary>
/// How to read a weight out of each frame the indicator sends. Indicators differ by brand and
/// model, so this is configuration (a regular expression), never code. The defaults match the
/// built-in simulator only; each real indicator's format must be confirmed from its manual and
/// a captured sample before going live.
/// </summary>
public sealed record FrameParserSettings
{
    /// <summary>Generic pattern: the first (optionally signed) number in the frame. Works for many indicators.</summary>
    public const string GenericPattern = @"(?<sign>[-+])?\s*(?<weight>\d+(?:\.\d+)?)";

    /// <summary>Splits on any of CR, LF, STX or ETX, the usual indicator frame boundaries.</summary>
    public const string AnyControlTerminator = "\\r|\\n|\\x02|\\x03";

    /// <summary>
    /// Character(s) ending each frame. Escapes \r, \n, \x02 and \x03 are accepted; several
    /// alternatives may be given separated by '|' (e.g. "\r|\n|\x03").
    /// </summary>
    public string FrameTerminator { get; init; } = "\\r\\n";

    /// <summary>Some indicators send the digits backwards (e.g. "=0021000" for 1200). Reverses the weight digits.</summary>
    public bool ReverseDigits { get; init; }

    /// <summary>
    /// Regex applied to each frame. Must contain a named group "weight" (digits, optional decimal
    /// point). Optional groups: "sign" (+/-) and "status" (compared with <see cref="StableStatusValues"/>).
    /// </summary>
    public string Pattern { get; init; } = @"^(?<status>ST|US),GS,(?<sign>[+-])(?<weight>\d+(?:\.\d+)?)\s*kg\s*$";

    /// <summary>Values of the "status" group that mean the indicator reports a stable weight.</summary>
    public IReadOnlyList<string> StableStatusValues { get; init; } = ["ST"];

    public WeightUnitOnWire Unit { get; init; } = WeightUnitOnWire.Kilogram;

    /// <summary>For indicators that send an integer with an implied decimal point (e.g. 2 → 12345 means 123.45).</summary>
    public int ImpliedDecimals { get; init; }
}

public sealed record StabilitySettings
{
    public StabilitySource Source { get; init; } = StabilitySource.Software;

    /// <summary>Maximum spread (kg) of readings within the window to count as stable.</summary>
    public decimal ThresholdKg { get; init; } = 20m;

    public int WindowMilliseconds { get; init; } = 2000;

    public int MinimumSamples { get; init; } = 4;
}

/// <summary>Weighbridge indicator connection for a site (sites may override the client default).</summary>
public sealed record HardwareSettings
{
    public IndicatorConnection Connection { get; init; } = IndicatorConnection.None;

    /// <summary>
    /// Look for the indicator by itself: when none is set up, or a serial one sends nothing, the app scans the
    /// COM ports (administrator signed in) and saves the port that gives readable weights.
    /// </summary>
    public bool AutoDetect { get; init; } = true;

    public SerialSettings Serial { get; init; } = new();

    public TcpSettings Tcp { get; init; } = new();

    public FrameParserSettings Parser { get; init; } = new();

    public StabilitySettings Stability { get; init; } = new();

    /// <summary>
    /// For indicators in demand/print mode: text sent to request a reading (escapes \r \n \xNN).
    /// Empty for indicators that stream continuously.
    /// </summary>
    public string PollCommand { get; init; } = string.Empty;

    public int PollIntervalMilliseconds { get; init; } = 500;

    /// <summary>
    /// Single-character commands that could zero, tare, clear, hold or change units/mode on common
    /// indicators. They are never sent automatically (learned from the WSMS cabin agent).
    /// </summary>
    public static readonly IReadOnlySet<char> UnsafeSingleCharCommands = new HashSet<char>("ZTCHKUNMztchkunm");

    /// <summary>Show "no data" if no valid frame arrives within this many seconds.</summary>
    public int NoDataTimeoutSeconds { get; init; } = 3;

    /// <summary>An automatic capture is refused if the newest reading is older than this.</summary>
    public int MaxReadingAgeMilliseconds { get; init; } = 2000;

    private static readonly int[] StandardBaudRates = [1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200];

    internal IEnumerable<ConfigurationIssue> Validate()
    {
        if (Connection == IndicatorConnection.Serial)
        {
            if (string.IsNullOrWhiteSpace(Serial.PortName) || !Regex.IsMatch(Serial.PortName, @"^COM\d{1,3}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
            {
                yield return Issue("hardware.serial_port", "Serial port must look like COM1 … COM256.");
            }

            if (!StandardBaudRates.Contains(Serial.BaudRate))
            {
                yield return Issue("hardware.baud_rate", $"Baud rate must be one of {string.Join(", ", StandardBaudRates)}.");
            }

            if (Serial.DataBits is < 5 or > 8)
            {
                yield return Issue("hardware.data_bits", "Data bits must be between 5 and 8.");
            }
        }

        if (Connection == IndicatorConnection.Tcp)
        {
            if (string.IsNullOrWhiteSpace(Tcp.Host))
            {
                yield return Issue("hardware.tcp_host", "A TCP host (IP address or name) is required.");
            }

            if (Tcp.Port is < 1 or > 65535)
            {
                yield return Issue("hardware.tcp_port", "TCP port must be between 1 and 65535.");
            }

            if (Tcp.ConnectTimeoutSeconds is < 1 or > 60)
            {
                yield return Issue("hardware.tcp_timeout", "TCP connect timeout must be between 1 and 60 seconds.");
            }
        }

        if (Connection != IndicatorConnection.None)
        {
            foreach (var issue in ValidateParser())
            {
                yield return issue;
            }

            if (Stability.ThresholdKg <= 0)
            {
                yield return Issue("hardware.stability_threshold", "Stability threshold must be greater than zero.");
            }

            if (Stability.WindowMilliseconds is < 200 or > 10_000)
            {
                yield return Issue("hardware.stability_window", "Stability window must be between 200 and 10000 ms.");
            }

            if (Stability.MinimumSamples is < 2 or > 100)
            {
                yield return Issue("hardware.stability_samples", "Minimum stable samples must be between 2 and 100.");
            }

            if (NoDataTimeoutSeconds is < 1 or > 60)
            {
                yield return Issue("hardware.no_data_timeout", "No-data timeout must be between 1 and 60 seconds.");
            }

            if (MaxReadingAgeMilliseconds is < 200 or > 10_000)
            {
                yield return Issue("hardware.max_reading_age", "Maximum reading age must be between 200 and 10000 ms.");
            }

            foreach (var issue in ValidatePoll())
            {
                yield return issue;
            }
        }
    }

    private IEnumerable<ConfigurationIssue> ValidatePoll()
    {
        if (string.IsNullOrEmpty(PollCommand))
        {
            yield break;
        }

        string command;
        string? error = null;
        try
        {
            command = Regex.Unescape(PollCommand);
        }
        catch (ArgumentException ex)
        {
            command = string.Empty;
            error = ex.Message;
        }

        if (error is not null)
        {
            yield return Issue("hardware.poll_command", "The poll command has an invalid escape sequence: " + error);
        }
        else if (command.Length is 0 or > 16)
        {
            yield return Issue("hardware.poll_command", "The poll command must be 1 to 16 characters.");
        }
        else if (command.Length == 1 && UnsafeSingleCharCommands.Contains(command[0]))
        {
            yield return Issue("hardware.poll_unsafe", $"'{command}' could zero, tare or change the indicator's mode and is never sent automatically.");
        }

        if (PollIntervalMilliseconds is < 100 or > 10_000)
        {
            yield return Issue("hardware.poll_interval", "Poll interval must be between 100 and 10000 ms.");
        }
    }

    private IEnumerable<ConfigurationIssue> ValidateParser()
    {
        Regex? regex = null;
        string? error = null;
        try
        {
            regex = new Regex(Parser.Pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
        }

        if (regex is null)
        {
            yield return Issue("hardware.parser_pattern", "The frame pattern is not a valid regular expression: " + error);
        }
        else if (!regex.GetGroupNames().Contains("weight"))
        {
            yield return Issue("hardware.parser_weight_group", "The frame pattern must contain a named group (?<weight>…).");
        }

        if (string.IsNullOrEmpty(Parser.FrameTerminator) || Parser.FrameTerminator.Split('|').Any(string.IsNullOrEmpty))
        {
            yield return Issue("hardware.parser_terminator", "A frame terminator is required (alternatives separated by '|' cannot be empty).");
        }

        if (Parser.ImpliedDecimals is < 0 or > 4)
        {
            yield return Issue("hardware.parser_decimals", "Implied decimals must be between 0 and 4.");
        }

        if (Stability.Source != StabilitySource.Software && (regex is null || !regex.GetGroupNames().Contains("status") || Parser.StableStatusValues.Count == 0))
        {
            yield return Issue("hardware.stability_flag", "Using the indicator's stable flag needs a (?<status>…) group and at least one stable status value.");
        }
    }

    private static ConfigurationIssue Issue(string code, string message) => new("hardware", code, message);
}
