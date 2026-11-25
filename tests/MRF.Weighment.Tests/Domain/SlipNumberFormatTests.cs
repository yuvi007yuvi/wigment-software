using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Slips;

namespace MRF.Weighment.Tests.Domain;

public class SlipNumberFormatTests
{
    private static readonly SlipNumberContext Context = new("MRF", "S01", "A1", new DateOnly(2026, 3, 7));

    [Fact]
    public void Formats_prd_example()
    {
        var format = new SlipNumberFormat("{PREFIX}/{YYYY}/{SEQ:5}", SequenceResetPolicy.Yearly);
        Assert.Equal("MRF/2026/00001", format.Format(Context, 1));
    }

    [Fact]
    public void Formats_all_tokens()
    {
        var format = new SlipNumberFormat("{SITE}-{INST}-{YY}{MM}{DD}-{SEQ:4}", SequenceResetPolicy.Daily);
        Assert.Equal("S01-A1-260307-0042", format.Format(Context, 42));
    }

    [Fact]
    public void Unpadded_sequence_grows_freely()
    {
        var format = new SlipNumberFormat("W{SEQ}", SequenceResetPolicy.Never);
        Assert.Equal("W1234567", format.Format(Context, 1_234_567));
    }

    [Fact]
    public void Sequence_overflowing_width_is_rejected_instead_of_truncated()
    {
        var format = new SlipNumberFormat("{SEQ:3}", SequenceResetPolicy.Never);
        var ex = Assert.Throws<DomainException>(() => format.Format(Context, 1000));
        Assert.Equal("slip.sequence_overflow", ex.Code);
    }

    [Theory]
    [InlineData("{PREFIX}/{YYYY}", "slip.pattern_seq")]
    [InlineData("{SEQ}/{SEQ}", "slip.pattern_seq")]
    [InlineData("{FOO}/{SEQ}", "slip.token_unknown")]
    [InlineData("{YYYY:2}/{SEQ}", "slip.token_width")]
    [InlineData("{SEQ:0}", "slip.token_width")]
    [InlineData("{SEQ:11}", "slip.token_width")]
    [InlineData("{SEQ}}", "slip.pattern_malformed")]
    [InlineData("{seq}", "slip.pattern_malformed")]
    public void Invalid_patterns_are_rejected(string pattern, string code)
    {
        var ex = Assert.Throws<DomainException>(() => new SlipNumberFormat(pattern, SequenceResetPolicy.Never));
        Assert.Equal(code, ex.Code);
    }

    [Theory]
    [InlineData("{SEQ}", SequenceResetPolicy.Yearly)]
    [InlineData("{YYYY}/{SEQ}", SequenceResetPolicy.Monthly)]
    [InlineData("{YYYY}{MM}/{SEQ}", SequenceResetPolicy.Daily)]
    public void Reset_policy_without_matching_date_tokens_is_rejected(string pattern, SequenceResetPolicy policy)
    {
        // Resetting the counter without the period in the number would reissue old numbers.
        var ex = Assert.Throws<DomainException>(() => new SlipNumberFormat(pattern, policy));
        Assert.Equal("slip.reset_without_period", ex.Code);
    }

    [Theory]
    [InlineData(SequenceResetPolicy.Never, "{SEQ}", "ALL")]
    [InlineData(SequenceResetPolicy.Yearly, "{YYYY}{SEQ}", "2026")]
    [InlineData(SequenceResetPolicy.Monthly, "{YYYY}{MM}{SEQ}", "2026-03")]
    [InlineData(SequenceResetPolicy.Daily, "{YYYY}{MM}{DD}{SEQ}", "2026-03-07")]
    public void Period_key_follows_reset_policy(SequenceResetPolicy policy, string pattern, string expected)
    {
        Assert.Equal(expected, new SlipNumberFormat(pattern, policy).PeriodKey(Context.Date));
    }

    [Fact]
    public void Reports_whether_numbers_are_unique_across_installations()
    {
        Assert.False(new SlipNumberFormat("{PREFIX}/{YYYY}/{SEQ:5}", SequenceResetPolicy.Yearly).IsUniqueAcrossInstallations);
        Assert.True(new SlipNumberFormat("{PREFIX}/{YYYY}/{INST}/{SEQ:5}", SequenceResetPolicy.Yearly).IsUniqueAcrossInstallations);
    }

    [Fact]
    public void Missing_installation_code_is_an_error()
    {
        var format = new SlipNumberFormat("{INST}/{SEQ}", SequenceResetPolicy.Never);
        var ex = Assert.Throws<DomainException>(() => format.Format(Context with { InstallationCode = "" }, 1));
        Assert.Equal("slip.value_missing", ex.Code);
    }
}
