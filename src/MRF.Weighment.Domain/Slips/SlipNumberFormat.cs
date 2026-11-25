using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MRF.Weighment.Domain.Common;

namespace MRF.Weighment.Domain.Slips;

public enum SequenceResetPolicy
{
    Never = 0,
    Yearly = 1,
    Monthly = 2,
    Daily = 3,
}

/// <summary>Values substituted into a slip number pattern.</summary>
public sealed record SlipNumberContext(string Prefix, string SiteCode, string InstallationCode, DateOnly Date);

/// <summary>
/// Configurable slip numbering, e.g. "{PREFIX}/{YYYY}/{INST}-{SEQ:5}" -> "MRF/2026/A1-00001".
///
/// Supported tokens: {PREFIX} {SITE} {INST} {YYYY} {YY} {MM} {DD} {SEQ} {SEQ:n} (n = zero-pad width, 1-10).
///
/// Uniqueness across offline installations: sequences are allocated locally per installation,
/// so a pattern used by more than one installation of a site must contain {INST}; otherwise two
/// offline installations could issue the same number. <see cref="IsUniqueAcrossInstallations"/>
/// lets configuration validation enforce that.
/// </summary>
public sealed partial class SlipNumberFormat
{
    public const int MaxSequenceWidth = 10;

    private static readonly HashSet<string> KnownTokens =
        ["PREFIX", "SITE", "INST", "YYYY", "YY", "MM", "DD", "SEQ"];

    private readonly List<Segment> _segments;

    public SlipNumberFormat(string pattern, SequenceResetPolicy resetPolicy)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            throw new DomainException("slip.pattern_required", "Slip number pattern is required.");
        }

        Pattern = pattern;
        ResetPolicy = resetPolicy;
        _segments = ParsePattern(pattern);

        if (_segments.Count(s => s.Token == "SEQ") != 1)
        {
            throw new DomainException("slip.pattern_seq", "Slip number pattern must contain exactly one {SEQ} token.");
        }

        ValidateResetPolicyHasPeriodToken();
    }

    public string Pattern { get; }

    public SequenceResetPolicy ResetPolicy { get; }

    public bool IsUniqueAcrossInstallations => _segments.Any(s => s.Token == "INST");

    /// <summary>
    /// The key under which the running sequence is stored. A new key starts a new sequence at 1.
    /// </summary>
    public string PeriodKey(DateOnly date) => ResetPolicy switch
    {
        SequenceResetPolicy.Never => "ALL",
        SequenceResetPolicy.Yearly => date.ToString("yyyy", CultureInfo.InvariantCulture),
        SequenceResetPolicy.Monthly => date.ToString("yyyy-MM", CultureInfo.InvariantCulture),
        SequenceResetPolicy.Daily => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        _ => throw new DomainException("slip.reset_policy", $"Unknown reset policy {ResetPolicy}."),
    };

    public string Format(SlipNumberContext context, long sequence)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (sequence < 1)
        {
            throw new DomainException("slip.sequence_range", "Slip sequence must start at 1.");
        }

        var builder = new StringBuilder();
        foreach (var segment in _segments)
        {
            builder.Append(segment.Token switch
            {
                null => segment.Literal,
                "PREFIX" => context.Prefix,
                "SITE" => RequireValue(context.SiteCode, "site code"),
                "INST" => RequireValue(context.InstallationCode, "installation code"),
                "YYYY" => context.Date.ToString("yyyy", CultureInfo.InvariantCulture),
                "YY" => context.Date.ToString("yy", CultureInfo.InvariantCulture),
                "MM" => context.Date.ToString("MM", CultureInfo.InvariantCulture),
                "DD" => context.Date.ToString("dd", CultureInfo.InvariantCulture),
                "SEQ" => FormatSequence(sequence, segment.Width),
                _ => throw new DomainException("slip.token_unknown", $"Unknown token {segment.Token}."),
            });
        }

        return builder.ToString();
    }

    private static string FormatSequence(long sequence, int width)
    {
        var text = sequence.ToString(CultureInfo.InvariantCulture);
        if (width > 0 && text.Length > width)
        {
            throw new DomainException("slip.sequence_overflow", $"Slip sequence {sequence} exceeds the configured width of {width} digits.");
        }

        return width > 0 ? text.PadLeft(width, '0') : text;
    }

    private static string RequireValue(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new DomainException("slip.value_missing", $"The slip pattern needs a {name}, but none is configured.");
        }

        return value.Trim();
    }

    private void ValidateResetPolicyHasPeriodToken()
    {
        bool Has(string token) => _segments.Any(s => s.Token == token);

        var ok = ResetPolicy switch
        {
            SequenceResetPolicy.Never => true,
            SequenceResetPolicy.Yearly => Has("YYYY") || Has("YY"),
            SequenceResetPolicy.Monthly => (Has("YYYY") || Has("YY")) && Has("MM"),
            SequenceResetPolicy.Daily => (Has("YYYY") || Has("YY")) && Has("MM") && Has("DD"),
            _ => false,
        };

        if (!ok)
        {
            // Without the period in the number, a reset would reissue numbers already used.
            throw new DomainException(
                "slip.reset_without_period",
                $"A {ResetPolicy} sequence reset requires the matching date tokens in the pattern, otherwise slip numbers would repeat.");
        }
    }

    private static List<Segment> ParsePattern(string pattern)
    {
        var segments = new List<Segment>();
        var position = 0;
        foreach (Match match in TokenRegex().Matches(pattern))
        {
            if (match.Index > position)
            {
                segments.Add(Segment.ForLiteral(pattern[position..match.Index]));
            }

            var token = match.Groups["name"].Value;
            if (!KnownTokens.Contains(token))
            {
                throw new DomainException("slip.token_unknown", $"Unknown slip pattern token {{{token}}}.");
            }

            var width = 0;
            if (match.Groups["width"].Success)
            {
                if (token != "SEQ")
                {
                    throw new DomainException("slip.token_width", $"Only {{SEQ}} accepts a width, not {{{token}}}.");
                }

                width = int.Parse(match.Groups["width"].Value, CultureInfo.InvariantCulture);
                if (width is < 1 or > MaxSequenceWidth)
                {
                    throw new DomainException("slip.token_width", $"Sequence width must be between 1 and {MaxSequenceWidth}.");
                }
            }

            segments.Add(Segment.ForToken(token, width));
            position = match.Index + match.Length;
        }

        if (position < pattern.Length)
        {
            segments.Add(Segment.ForLiteral(pattern[position..]));
        }

        if (segments.Any(s => s.Token is null && (s.Literal.Contains('{', StringComparison.Ordinal) || s.Literal.Contains('}', StringComparison.Ordinal))))
        {
            throw new DomainException("slip.pattern_malformed", "Slip number pattern has unbalanced or malformed braces.");
        }

        return segments;
    }

    [GeneratedRegex(@"\{(?<name>[A-Z]+)(?::(?<width>\d+))?\}", RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();

    private sealed record Segment(string? Token, string Literal, int Width)
    {
        public static Segment ForLiteral(string literal) => new(null, literal, 0);

        public static Segment ForToken(string token, int width) => new(token, string.Empty, width);
    }
}
