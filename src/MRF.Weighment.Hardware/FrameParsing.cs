using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MRF.Weighment.ClientConfiguration;

namespace MRF.Weighment.Hardware;

/// <summary>
/// Splits an indicator byte stream into frames on the configured terminator. Frames are decoded
/// as Latin-1 (indicators send 7/8-bit ASCII); control characters such as STX are stripped.
/// Oversized garbage is discarded so a wrong baud rate cannot grow memory without bound.
/// </summary>
public sealed class FrameSplitter
{
    public const int MaxFrameLength = 512;

    private readonly string[] _terminators;
    private readonly StringBuilder _buffer = new();

    /// <param name="configuredTerminator">One terminator, or alternatives separated by '|' (escapes allowed).</param>
    public FrameSplitter(string configuredTerminator)
    {
        _terminators = (configuredTerminator ?? string.Empty).Split('|').Select(Unescape).ToArray();
        if (_terminators.Any(t => t.Length == 0))
        {
            throw new ArgumentException("Frame terminator cannot be empty.", nameof(configuredTerminator));
        }
    }

    public IEnumerable<string> Push(ReadOnlySpan<byte> bytes)
    {
        _buffer.Append(Encoding.Latin1.GetString(bytes));
        var frames = new List<string>();

        while (true)
        {
            var text = _buffer.ToString();

            // Earliest occurrence of any terminator.
            var index = -1;
            var length = 0;
            foreach (var terminator in _terminators)
            {
                var at = text.IndexOf(terminator, StringComparison.Ordinal);
                if (at >= 0 && (index < 0 || at < index))
                {
                    index = at;
                    length = terminator.Length;
                }
            }

            if (index < 0)
            {
                if (_buffer.Length > MaxFrameLength)
                {
                    _buffer.Clear();
                }

                break;
            }

            var frame = Clean(text[..index]);
            _buffer.Remove(0, index + length);
            if (frame.Length > 0 && frame.Length <= MaxFrameLength)
            {
                frames.Add(frame);
            }
        }

        return frames;
    }

    internal static string Unescape(string value) => Regex.Unescape(value ?? string.Empty);

    private static string Clean(string frame)
    {
        var builder = new StringBuilder(frame.Length);
        foreach (var c in frame)
        {
            if (!char.IsControl(c))
            {
                builder.Append(c);
            }
        }

        return builder.ToString().Trim();
    }
}

/// <summary>Extracts a weight from a frame using the configured regular expression.</summary>
public sealed class RegexFrameParser
{
    private readonly Regex _regex;
    private readonly FrameParserSettings _settings;
    private readonly HashSet<string> _stableValues;
    private readonly bool _hasStatus;
    private readonly bool _hasSign;

    public RegexFrameParser(FrameParserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        _regex = new Regex(settings.Pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        var groups = _regex.GetGroupNames();
        if (!groups.Contains("weight"))
        {
            throw new ArgumentException("Frame pattern must contain a (?<weight>…) group.", nameof(settings));
        }

        _hasStatus = groups.Contains("status");
        _hasSign = groups.Contains("sign");
        _stableValues = new HashSet<string>(settings.StableStatusValues.Select(v => v.Trim()), StringComparer.OrdinalIgnoreCase);
    }

    public bool TryParse(string frame, out ParsedReading reading)
    {
        reading = default;
        Match match;
        try
        {
            match = _regex.Match(frame);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }

        if (!match.Success)
        {
            return false;
        }

        var weightText = match.Groups["weight"].Value;
        if (_settings.ReverseDigits)
        {
            var chars = weightText.ToCharArray();
            Array.Reverse(chars);
            weightText = new string(chars);
        }

        if (!decimal.TryParse(weightText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
        {
            return false;
        }

        if (_settings.ImpliedDecimals > 0 && !weightText.Contains('.', StringComparison.Ordinal))
        {
            for (var i = 0; i < _settings.ImpliedDecimals; i++)
            {
                value /= 10m;
            }
        }

        if (_hasSign && match.Groups["sign"].Value == "-")
        {
            value = -value;
        }

        var kilograms = _settings.Unit switch
        {
            WeightUnitOnWire.Tonne => value * 1000m,
            WeightUnitOnWire.Gram => value / 1000m,
            _ => value,
        };

        bool? stable = _hasStatus && match.Groups["status"].Success
            ? _stableValues.Contains(match.Groups["status"].Value.Trim())
            : null;

        reading = new ParsedReading(decimal.Round(kilograms, 3, MidpointRounding.AwayFromZero), stable);
        return true;
    }
}
