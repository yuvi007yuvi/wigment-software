using System.Text;
using MRF.Weighment.Domain.Common;

namespace MRF.Weighment.Domain.Weighing;

/// <summary>
/// Vehicle registration number normalized to uppercase letters and digits, so
/// "mh 12-ab 1234" and "MH12AB1234" are the same vehicle. Region-specific format
/// rules are configuration, not part of this type.
/// </summary>
public sealed record VehicleNumber
{
    public const int MinLength = 2;
    public const int MaxLength = 20;

    private VehicleNumber(string value) => Value = value;

    public string Value { get; }

    public static VehicleNumber Parse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            throw new DomainException("vehicle.required", "Vehicle number is required.");
        }

        var builder = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (char.IsWhiteSpace(ch) || ch is '-' or '.' or '/')
            {
                continue;
            }

            if (!char.IsAsciiLetterOrDigit(ch))
            {
                throw new DomainException("vehicle.invalid_character", $"Vehicle number contains an invalid character '{ch}'.");
            }

            builder.Append(char.ToUpperInvariant(ch));
        }

        if (builder.Length is < MinLength or > MaxLength)
        {
            throw new DomainException("vehicle.length", $"Vehicle number must be {MinLength}-{MaxLength} letters or digits.");
        }

        return new VehicleNumber(builder.ToString());
    }

    public override string ToString() => Value;
}
