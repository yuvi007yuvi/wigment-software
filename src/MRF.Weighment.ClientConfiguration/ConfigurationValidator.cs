using System.Globalization;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Slips;

namespace MRF.Weighment.ClientConfiguration;

public sealed record ConfigurationIssue(string Section, string Code, string Message);

/// <summary>Facts about a site that configuration rules depend on.</summary>
public sealed record SiteValidationContext(Guid SiteId, string SiteCode, int ActiveInstallationCount);

/// <summary>
/// Validates an effective site configuration and returns every problem found (not just the first),
/// so an administrator can fix them all in one pass.
/// </summary>
public static class ConfigurationValidator
{
    public const int MaxWeightDecimals = 3;

    private static readonly Lazy<HashSet<string>> KnownCultureNames = new(() =>
        CultureInfo.GetCultures(CultureTypes.AllCultures).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase));

    public static IReadOnlyList<ConfigurationIssue> Validate(EffectiveConfiguration configuration, SiteValidationContext site)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(site);

        var issues = new List<ConfigurationIssue>();
        ValidateGeneral(configuration.General, issues);
        Capture(issues, "weighment", configuration.Weighment.EnsureValid);
        ValidateSlip(configuration.Slip, site, issues);
        issues.AddRange(configuration.Hardware.Validate());
        issues.AddRange(configuration.Security.Validate());
        return issues;
    }

    private static void ValidateGeneral(GeneralSettings general, List<ConfigurationIssue> issues)
    {
        if (general.WeightDecimals is < 0 or > MaxWeightDecimals)
        {
            issues.Add(new("general", "general.weight_decimals", $"Weight decimals must be between 0 and {MaxWeightDecimals}."));
        }

        if (!IsValidDateTimeFormat(general.DateFormat))
        {
            issues.Add(new("general", "general.date_format", $"'{general.DateFormat}' is not a valid date format."));
        }

        if (!IsValidDateTimeFormat(general.TimeFormat))
        {
            issues.Add(new("general", "general.time_format", $"'{general.TimeFormat}' is not a valid time format."));
        }

        // ICU accepts arbitrary well-formed tags, so check against the cultures actually shipped.
        if (string.IsNullOrWhiteSpace(general.Language) || general.Language == CultureInfo.InvariantCulture.Name
            || !KnownCultureNames.Value.Contains(general.Language))
        {
            issues.Add(new("general", "general.language", $"'{general.Language}' is not a recognised language."));
        }
    }

    private static void ValidateSlip(SlipSettings slip, SiteValidationContext site, List<ConfigurationIssue> issues)
    {
        SlipNumberFormat? format = null;
        try
        {
            format = slip.CreateFormat();
        }
        catch (DomainException ex)
        {
            // Keep going: the remaining slip checks don't depend on a parsable pattern.
            issues.Add(new("slip", ex.Code, ex.Message));
        }

        if (format is not null && site.ActiveInstallationCount > 1 && !format.IsUniqueAcrossInstallations)
        {
            issues.Add(new(
                "slip",
                "slip.inst_token_required",
                $"This site has {site.ActiveInstallationCount} installations. The slip number pattern must include {{INST}} so installations working offline never issue the same number."));
        }

        if (slip.NumberPattern.Contains("{PREFIX}", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(slip.Prefix))
        {
            issues.Add(new("slip", "slip.prefix_required", "The slip number pattern uses {PREFIX}, but no prefix is set."));
        }

        if (slip.Prefix.Length > 20)
        {
            issues.Add(new("slip", "slip.prefix_length", "The slip prefix cannot exceed 20 characters."));
        }

        if (slip.SignatureLabels.IsDefault || slip.SignatureLabels.Any(string.IsNullOrWhiteSpace))
        {
            issues.Add(new("slip", "slip.signature_labels", "Signature labels cannot be blank."));
        }
        else if (slip.SignatureLabels.Length > 4)
        {
            issues.Add(new("slip", "slip.signature_count", "A slip can have at most 4 signature fields."));
        }

        if (string.IsNullOrWhiteSpace(slip.Title) || slip.Title.Length > 60)
        {
            issues.Add(new("slip", "slip.title", "Slip title is required and cannot exceed 60 characters."));
        }

        if (slip.FooterText.Length > 500)
        {
            issues.Add(new("slip", "slip.footer_length", "Slip footer cannot exceed 500 characters."));
        }

        if (slip.CopiesPerPrint is < 1 or > 3)
        {
            issues.Add(new("slip", "slip.copies", "Copies per print must be between 1 and 3."));
        }

        if (string.IsNullOrWhiteSpace(slip.ReprintWatermark) || slip.ReprintWatermark.Length > 20)
        {
            issues.Add(new("slip", "slip.watermark", "The reprint watermark is required and cannot exceed 20 characters."));
        }
    }

    private static bool IsValidDateTimeFormat(string format)
    {
        if (string.IsNullOrWhiteSpace(format) || format.Length > 40)
        {
            return false;
        }

        try
        {
            var sample = new DateTime(2026, 12, 31, 23, 59, 58, DateTimeKind.Unspecified);
            var text = sample.ToString(format, CultureInfo.InvariantCulture);

            // Single-character strings are standard format specifiers; reject them so the
            // stored format is always an explicit custom pattern.
            return format.Length > 1 && text != format;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static void Capture(List<ConfigurationIssue> issues, string section, Action validate)
    {
        try
        {
            validate();
        }
        catch (DomainException ex)
        {
            issues.Add(new(section, ex.Code, ex.Message));
        }
    }
}
