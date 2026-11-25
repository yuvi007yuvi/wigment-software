using System.Globalization;
using MRF.Weighment.Domain.Common;

namespace MRF.Weighment.Domain.Weighing;

public enum WeightUnit
{
    Kilogram = 0,
    Tonne = 1,
}

/// <summary>
/// A non-negative weight held as an exact decimal number of kilograms with at most
/// gram resolution. Floating-point types are never used for weights.
/// </summary>
public readonly record struct Weight : IComparable<Weight>
{
    public const int MaxKilogramDecimals = 3;

    private Weight(decimal kilograms) => Kilograms = kilograms;

    public static Weight Zero => default;

    public decimal Kilograms { get; }

    public long Grams => decimal.ToInt64(Kilograms * 1000m);

    public decimal Tonnes => Kilograms / 1000m;

    public static Weight FromKilograms(decimal kilograms)
    {
        if (kilograms < 0)
        {
            throw new DomainException("weight.negative", "Weight cannot be negative.");
        }

        if (decimal.Round(kilograms, MaxKilogramDecimals) != kilograms)
        {
            throw new DomainException("weight.precision", "Weight precision cannot exceed 1 gram.");
        }

        return new Weight(kilograms);
    }

    public static Weight FromGrams(long grams) => FromKilograms(grams / 1000m);

    public static Weight FromTonnes(decimal tonnes) => FromKilograms(tonnes * 1000m);

    public static Weight operator -(Weight left, Weight right)
    {
        if (right.Kilograms > left.Kilograms)
        {
            throw new DomainException("weight.negative_result", "Weight subtraction would produce a negative value.");
        }

        return new Weight(left.Kilograms - right.Kilograms);
    }

    public static Weight Subtract(Weight left, Weight right) => left - right;

    public static bool operator <(Weight left, Weight right) => left.Kilograms < right.Kilograms;

    public static bool operator >(Weight left, Weight right) => left.Kilograms > right.Kilograms;

    public static bool operator <=(Weight left, Weight right) => left.Kilograms <= right.Kilograms;

    public static bool operator >=(Weight left, Weight right) => left.Kilograms >= right.Kilograms;

    public int CompareTo(Weight other) => Kilograms.CompareTo(other.Kilograms);

    /// <summary>Formats using the configured display unit and precision (rounding half away from zero).</summary>
    public string Format(WeightUnit unit, int decimals, IFormatProvider? provider = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(decimals);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(decimals, 6);

        var value = unit == WeightUnit.Tonne ? Tonnes : Kilograms;
        var rounded = decimal.Round(value, decimals, MidpointRounding.AwayFromZero);
        return rounded.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), provider ?? CultureInfo.InvariantCulture);
    }

    public override string ToString() => Format(WeightUnit.Kilogram, MaxKilogramDecimals, CultureInfo.InvariantCulture) + " kg";
}
