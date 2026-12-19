namespace MRF.Weighment.Application.Reports;

/// <summary>
/// The inclusive From/To slip-number range used by the Reports screen.
///
/// Slip numbers are text built from a configurable pattern ("S1/2026/A1/00042", or just "42"), so plain
/// string order is wrong ("9" sorts after "10"). Two kinds of bound are understood:
/// <list type="bullet">
/// <item>a whole slip number ("S1/2026/A1/00100"): compared with the slip number in natural order, where
/// every run of digits counts by its value and text is compared ignoring case;</item>
/// <item>just the running number ("100", digits only): compared with the last run of digits of the slip
/// number, so it works whatever prefix, site or year the number carries.</item>
/// </list>
/// A blank bound is open on that side. Both bounds are inclusive.
/// </summary>
public static class SlipNumberRange
{
    /// <summary>Natural slip-number order, for sorting a report.</summary>
    public static IComparer<string> Order { get; } = Comparer<string>.Create(Compare);

    /// <summary>The message to show when From is after To; null when the range is usable (or a bound is blank).</summary>
    public static string? Validate(string? from, string? to)
    {
        var low = Clean(from);
        var high = Clean(to);
        if (low is null || high is null)
        {
            return null;
        }

        var lowPlain = IsPlainNumber(low);
        var highPlain = IsPlainNumber(high);
        int? order = (lowPlain, highPlain) switch
        {
            (true, true) => CompareDigits(low, high),
            (false, false) => Compare(low, high),
            (true, false) => TrailingNumber(high) is { } highNumber ? CompareDigits(low, highNumber) : null,
            (false, true) => TrailingNumber(low) is { } lowNumber ? CompareDigits(lowNumber, high) : null,
        };

        return order > 0
            ? $"The From slip number ({low}) is after the To slip number ({high}). Enter the lower slip number in From and the higher one in To."
            : null;
    }

    /// <summary>The range in words for report headings: "all slip numbers", "from 100", "up to 200" or "100 to 200".</summary>
    public static string Describe(string? from, string? to) => (Clean(from), Clean(to)) switch
    {
        (null, null) => "all slip numbers",
        ({ } low, null) => "from " + low,
        (null, { } high) => "up to " + high,
        ({ } low, { } high) => low + " to " + high,
    };

    /// <summary>True when the slip number lies between the bounds, both inclusive. A blank bound does not limit.</summary>
    public static bool Contains(string slipNumber, string? from, string? to)
    {
        ArgumentNullException.ThrowIfNull(slipNumber);
        return AtLeast(slipNumber, Clean(from)) && AtMost(slipNumber, Clean(to));
    }

    /// <summary>Natural order: digit runs by value, other text ignoring case, digits before text.</summary>
    public static int Compare(string? a, string? b)
    {
        a ??= string.Empty;
        b ??= string.Empty;
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            var aDigit = char.IsAsciiDigit(a[i]);
            var bDigit = char.IsAsciiDigit(b[j]);
            if (aDigit && bDigit)
            {
                var aEnd = RunEnd(a, i);
                var bEnd = RunEnd(b, j);
                var byValue = CompareDigits(a.AsSpan(i, aEnd - i), b.AsSpan(j, bEnd - j));
                if (byValue != 0)
                {
                    return byValue;
                }

                i = aEnd;
                j = bEnd;
            }
            else if (aDigit != bDigit)
            {
                return aDigit ? -1 : 1;
            }
            else
            {
                var byChar = char.ToUpperInvariant(a[i]).CompareTo(char.ToUpperInvariant(b[j]));
                if (byChar != 0)
                {
                    return byChar;
                }

                i++;
                j++;
            }
        }

        return (a.Length - i).CompareTo(b.Length - j);
    }

    private static bool AtLeast(string slip, string? from) =>
        from is null || (IsPlainNumber(from)
            ? TrailingNumber(slip) is { } number && CompareDigits(number, from) >= 0
            : Compare(slip, from) >= 0);

    private static bool AtMost(string slip, string? to) =>
        to is null || (IsPlainNumber(to)
            ? TrailingNumber(slip) is { } number && CompareDigits(number, to) <= 0
            : Compare(slip, to) <= 0);

    private static string? Clean(string? bound) => string.IsNullOrWhiteSpace(bound) ? null : bound.Trim();

    private static bool IsPlainNumber(string bound) => bound.All(char.IsAsciiDigit);

    /// <summary>The last run of digits ("00042" in "S1/2026/A1/00042"), or null when there is none.</summary>
    private static string? TrailingNumber(string slip)
    {
        var end = slip.Length;
        while (end > 0 && !char.IsAsciiDigit(slip[end - 1]))
        {
            end--;
        }

        if (end == 0)
        {
            return null;
        }

        var start = end;
        while (start > 0 && char.IsAsciiDigit(slip[start - 1]))
        {
            start--;
        }

        return slip[start..end];
    }

    private static int RunEnd(string text, int start)
    {
        var end = start;
        while (end < text.Length && char.IsAsciiDigit(text[end]))
        {
            end++;
        }

        return end;
    }

    /// <summary>Compares two digit strings by value without parsing, so any length works.</summary>
    private static int CompareDigits(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        a = a.TrimStart('0');
        b = b.TrimStart('0');
        return a.Length != b.Length ? a.Length.CompareTo(b.Length) : a.SequenceCompareTo(b);
    }
}
