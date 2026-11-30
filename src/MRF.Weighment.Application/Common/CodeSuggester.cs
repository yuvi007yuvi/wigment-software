using System.Globalization;
using System.Text;

namespace MRF.Weighment.Application.Common;

/// <summary>
/// Suggests short uppercase codes from names, for auto-fill in setup and when an imported
/// master row has no code. "Recity Network Pvt Ltd" → "RNPL", "Mathura MRF" → "MATHURAM".
/// </summary>
public static class CodeSuggester
{
    public static string FromName(string? name, int maxLength, bool allowDashes = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 1);
        var words = (name ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => Clean(w, allowDashes))
            .Where(w => w.Length > 0)
            .ToList();
        if (words.Count == 0)
        {
            return string.Empty;
        }

        // Three or more words read best as initials; one or two as the words run together.
        var code = words.Count >= 3
            ? string.Concat(words.Select(w => w[0]))
            : string.Concat(words);
        return code.Length > maxLength ? code[..maxLength] : code;
    }

    private static string Clean(string word, bool allowDashes)
    {
        var sb = new StringBuilder(word.Length);
        foreach (var c in word.ToUpperInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c) || (allowDashes && c is '-' or '_'))
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>Country name for the PC's region (e.g. "India"), or empty when Windows has none set.</summary>
    public static string CurrentCountry()
    {
        try
        {
            return RegionInfo.CurrentRegion.EnglishName;
        }
        catch (ArgumentException)
        {
            return string.Empty;
        }
    }
}
