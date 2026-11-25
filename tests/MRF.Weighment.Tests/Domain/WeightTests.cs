using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Tests.Domain;

public class WeightTests
{
    [Fact]
    public void Subtraction_is_exact_with_decimal_values()
    {
        var gross = Weight.FromKilograms(24_560.120m);
        var tare = Weight.FromKilograms(9_870.005m);

        Assert.Equal(14_690.115m, (gross - tare).Kilograms);
    }

    [Fact]
    public void Negative_weight_is_rejected()
    {
        var ex = Assert.Throws<DomainException>(() => Weight.FromKilograms(-1m));
        Assert.Equal("weight.negative", ex.Code);
    }

    [Fact]
    public void Sub_gram_precision_is_rejected()
    {
        var ex = Assert.Throws<DomainException>(() => Weight.FromKilograms(1.0001m));
        Assert.Equal("weight.precision", ex.Code);
    }

    [Fact]
    public void Subtraction_that_would_go_negative_is_rejected()
    {
        Assert.Throws<DomainException>(() => Weight.FromKilograms(10m) - Weight.FromKilograms(11m));
    }

    [Theory]
    [InlineData(14_690.115, WeightUnit.Kilogram, 0, "14690")]
    [InlineData(14_690.5, WeightUnit.Kilogram, 0, "14691")]
    [InlineData(14_690.115, WeightUnit.Tonne, 3, "14.690")]
    [InlineData(14_690.5, WeightUnit.Tonne, 2, "14.69")]
    public void Formats_in_configured_unit_and_precision(double kg, WeightUnit unit, int decimals, string expected)
    {
        var weight = Weight.FromKilograms((decimal)kg);
        Assert.Equal(expected, weight.Format(unit, decimals, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Grams_and_tonnes_round_trip()
    {
        Assert.Equal(Weight.FromKilograms(12.345m), Weight.FromGrams(12_345));
        Assert.Equal(Weight.FromKilograms(12_500m), Weight.FromTonnes(12.5m));
    }
}
