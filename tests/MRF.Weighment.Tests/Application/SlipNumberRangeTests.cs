using MRF.Weighment.Application.Reports;

namespace MRF.Weighment.Tests.Application;

public class SlipNumberRangeTests
{
    private const string Prefix = "S1/2026/A1/";

    [Theory]
    // Whole slip numbers as bounds: both ends are inclusive.
    [InlineData(Prefix + "00003", Prefix + "00002", Prefix + "00004", true)]
    [InlineData(Prefix + "00002", Prefix + "00002", Prefix + "00004", true)]
    [InlineData(Prefix + "00004", Prefix + "00002", Prefix + "00004", true)]
    [InlineData(Prefix + "00001", Prefix + "00002", Prefix + "00004", false)]
    [InlineData(Prefix + "00005", Prefix + "00002", Prefix + "00004", false)]
    // Blank bounds do not limit; one blank bound leaves that side open.
    [InlineData(Prefix + "00003", null, null, true)]
    [InlineData(Prefix + "00003", "", "  ", true)]
    [InlineData(Prefix + "00003", Prefix + "00003", null, true)]
    [InlineData(Prefix + "00002", Prefix + "00003", null, false)]
    [InlineData(Prefix + "00003", null, Prefix + "00003", true)]
    [InlineData(Prefix + "00004", null, Prefix + "00003", false)]
    // Just the running number matches the end of the slip number, whatever the prefix.
    [InlineData(Prefix + "00150", "100", "200", true)]
    [InlineData(Prefix + "00100", "100", "200", true)]
    [InlineData(Prefix + "00200", "100", "200", true)]
    [InlineData(Prefix + "00099", "100", "200", false)]
    [InlineData(Prefix + "00201", "100", "200", false)]
    [InlineData(Prefix + "00005", " 5 ", " 5 ", true)]
    // Digits are compared by value, not as text: 9 comes before 10, and 00005 equals 5.
    [InlineData("9", "9", "10", true)]
    [InlineData("10", "9", "10", true)]
    [InlineData("100", "9", "10", false)]
    [InlineData("8", "9", "10", false)]
    [InlineData("00005", "5", "5", true)]
    // Whole-number bounds ignore case; the year in the number counts.
    [InlineData("s1/2026/a1/00003", Prefix + "00002", null, true)]
    [InlineData("S1/2027/A1/00001", Prefix + "00001", Prefix + "99999", false)]
    [InlineData("S1/2025/A1/00500", null, Prefix + "00001", true)]
    // A slip number with no digits can never be inside a running-number range.
    [InlineData("MANUAL", "1", "9", false)]
    public void Contains_follows_the_inclusive_range(string slip, string? from, string? to, bool expected) =>
        Assert.Equal(expected, SlipNumberRange.Contains(slip, from, to));

    [Theory]
    [InlineData("3", "5")]
    [InlineData("5", "5")]
    [InlineData("", "5")]
    [InlineData("5", "")]
    [InlineData("  ", "  ")]
    [InlineData(null, null)]
    [InlineData(Prefix + "00002", Prefix + "00009")]
    [InlineData("100", Prefix + "00200")]
    [InlineData(Prefix + "00100", "200")]
    public void Validate_accepts_a_usable_range(string? from, string? to) =>
        Assert.Null(SlipNumberRange.Validate(from, to));

    [Theory]
    [InlineData("5", "3")]
    [InlineData("10", "9")]
    [InlineData(Prefix + "00009", Prefix + "00002")]
    [InlineData("300", Prefix + "00200")]
    [InlineData(Prefix + "00200", "100")]
    public void Validate_rejects_from_after_to_with_a_clear_message(string from, string to)
    {
        var message = SlipNumberRange.Validate(from, to);

        Assert.NotNull(message);
        Assert.Contains("From", message, StringComparison.Ordinal);
        Assert.Contains("To", message, StringComparison.Ordinal);
        Assert.Contains(from, message, StringComparison.Ordinal);
        Assert.Contains(to, message, StringComparison.Ordinal);
    }

    [Fact]
    public void Order_sorts_digits_by_value_and_years_before_numbers()
    {
        var plain = new[] { "10", "9", "1", "100", "2" }.OrderBy(s => s, SlipNumberRange.Order);
        Assert.Equal(["1", "2", "9", "10", "100"], plain);

        var formatted = new[] { Prefix + "00010", "S1/2025/A1/00099", Prefix + "00002" }.OrderBy(s => s, SlipNumberRange.Order);
        Assert.Equal(["S1/2025/A1/00099", Prefix + "00002", Prefix + "00010"], formatted);
    }

    [Theory]
    [InlineData(null, null, "all slip numbers")]
    [InlineData("100", null, "from 100")]
    [InlineData("", "200", "up to 200")]
    [InlineData(" 100 ", " 200 ", "100 to 200")]
    public void Describe_puts_the_range_in_words(string? from, string? to, string expected) =>
        Assert.Equal(expected, SlipNumberRange.Describe(from, to));
}
