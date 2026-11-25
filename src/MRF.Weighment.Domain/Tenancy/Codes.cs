using MRF.Weighment.Domain.Common;

namespace MRF.Weighment.Domain.Tenancy;

/// <summary>Short uppercase alphanumeric codes used for clients, sites and installations.</summary>
public static class Codes
{
    public static string Normalize(string? value, int minLength, int maxLength, string kind)
    {
        var trimmed = value?.Trim().ToUpperInvariant() ?? string.Empty;
        if (trimmed.Length < minLength || trimmed.Length > maxLength || !trimmed.All(char.IsAsciiLetterOrDigit))
        {
            throw new DomainException(
                $"{kind}.code_invalid",
                $"The {kind} code must be {minLength}-{maxLength} letters or digits.");
        }

        return trimmed;
    }

    public static string RequireText(string? value, int maxLength, string code, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new DomainException(code, $"{field} is required.");
        }

        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
        {
            throw new DomainException(code, $"{field} cannot exceed {maxLength} characters.");
        }

        return trimmed;
    }
}
