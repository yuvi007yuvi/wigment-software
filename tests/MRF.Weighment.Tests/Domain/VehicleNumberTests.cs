using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Tests.Domain;

public class VehicleNumberTests
{
    [Theory]
    [InlineData("mh 12-ab 1234", "MH12AB1234")]
    [InlineData("  KA.01/X.9  ", "KA01X9")]
    public void Normalizes_separators_and_case(string input, string expected)
    {
        Assert.Equal(expected, VehicleNumber.Parse(input).Value);
    }

    [Fact]
    public void Equal_after_normalization()
    {
        Assert.Equal(VehicleNumber.Parse("mh12ab1234"), VehicleNumber.Parse("MH 12 AB 1234"));
    }

    [Theory]
    [InlineData(null, "vehicle.required")]
    [InlineData("   ", "vehicle.required")]
    [InlineData("MH12#AB", "vehicle.invalid_character")]
    [InlineData("A", "vehicle.length")]
    public void Rejects_invalid_input(string? input, string code)
    {
        var ex = Assert.Throws<DomainException>(() => VehicleNumber.Parse(input));
        Assert.Equal(code, ex.Code);
    }
}
