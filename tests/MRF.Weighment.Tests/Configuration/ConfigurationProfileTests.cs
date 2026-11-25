using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Configuration;
using MRF.Weighment.Domain.Slips;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Tests.Configuration;

public class ConfigurationProfileTests
{
    private static readonly Guid ClientId = Guid.CreateVersion7();
    private static readonly Guid SiteA = Guid.CreateVersion7();
    private static readonly Guid SiteB = Guid.CreateVersion7();

    private static SiteValidationContext Ctx(int installations = 1) => new(SiteA, "A", installations);

    [Fact]
    public void Default_profile_is_valid()
    {
        var profile = ClientConfigurationProfile.CreateDefault(ClientId);
        Assert.Empty(ConfigurationValidator.Validate(profile.ResolveFor(SiteA), Ctx(installations: 3)));
    }

    [Fact]
    public void Site_override_replaces_only_its_sections()
    {
        var profile = ClientConfigurationProfile.CreateDefault(ClientId)
            .WithSiteOverride(SiteA, new SiteOverride { Weighment = new WeighmentRules { DefaultSequence = WeighmentSequence.TareFirst } });

        var a = profile.ResolveFor(SiteA);
        var b = profile.ResolveFor(SiteB);

        Assert.Equal(WeighmentSequence.TareFirst, a.Weighment.DefaultSequence);
        Assert.Equal(WeighmentSequence.GrossFirst, b.Weighment.DefaultSequence);
        Assert.Same(profile.Defaults.Slip, a.Slip);
        Assert.Equal(2, profile.Revision);
    }

    [Fact]
    public void Empty_override_is_removed()
    {
        var profile = ClientConfigurationProfile.CreateDefault(ClientId)
            .WithSiteOverride(SiteA, new SiteOverride { Slip = new SlipSettings() })
            .WithSiteOverride(SiteA, new SiteOverride());
        Assert.Empty(profile.SiteOverrides);
        Assert.Equal(3, profile.Revision);
    }

    [Fact]
    public void Pattern_without_inst_is_rejected_for_multi_installation_site_only()
    {
        var profile = ClientConfigurationProfile.CreateDefault(ClientId).WithDefaults(new ConfigurationSections
        {
            Slip = new SlipSettings { NumberPattern = "{PREFIX}/{YYYY}/{SEQ:5}", Prefix = "MRF" },
        });

        Assert.Empty(ConfigurationValidator.Validate(profile.ResolveFor(SiteA), Ctx(installations: 1)));
        var issue = Assert.Single(ConfigurationValidator.Validate(profile.ResolveFor(SiteA), Ctx(installations: 2)));
        Assert.Equal("slip.inst_token_required", issue.Code);
    }

    [Fact]
    public void Collects_every_issue_at_once()
    {
        var effective = ClientConfigurationProfile.CreateDefault(ClientId).WithDefaults(new ConfigurationSections
        {
            General = new GeneralSettings { WeightDecimals = 5, DateFormat = "d", Language = "zz-NOTREAL" },
            Weighment = new WeighmentRules { InwardEnabled = false, OutwardEnabled = false },
            Slip = new SlipSettings { NumberPattern = "{PREFIX}/{INST}/{SEQ}", Prefix = " ", SignatureLabels = ["Operator", ""] },
        }).ResolveFor(SiteA);

        var codes = ConfigurationValidator.Validate(effective, Ctx()).Select(i => i.Code).ToHashSet();

        Assert.Contains("general.weight_decimals", codes);
        Assert.Contains("general.date_format", codes);
        Assert.Contains("general.language", codes);
        Assert.Contains("rules.no_direction", codes);
        Assert.Contains("slip.prefix_required", codes);
        Assert.Contains("slip.signature_labels", codes);
    }

    [Fact]
    public void Malformed_slip_pattern_is_reported_as_issue()
    {
        var effective = ClientConfigurationProfile.CreateDefault(ClientId).WithDefaults(new ConfigurationSections
        {
            Slip = new SlipSettings { NumberPattern = "{SEQ}", ResetPolicy = SequenceResetPolicy.Yearly },
        }).ResolveFor(SiteA);

        Assert.Equal("slip.reset_without_period", Assert.Single(ConfigurationValidator.Validate(effective, Ctx())).Code);
    }

    [Fact]
    public void Json_round_trip_preserves_profile()
    {
        var profile = ClientConfigurationProfile.CreateDefault(ClientId)
            .WithDefaults(new ConfigurationSections
            {
                General = new GeneralSettings { WeightUnit = WeightUnit.Tonne, WeightDecimals = 3 },
                Weighment = new WeighmentRules
                {
                    MinimumWeight = Weight.FromKilograms(200.5m),
                    MaximumWeight = Weight.FromKilograms(80_000m),
                    RequiredFields = WeighmentField.Party | WeighmentField.DriverName,
                },
                Slip = new SlipSettings { NumberPattern = "{PREFIX}/{YY}{MM}/{INST}-{SEQ:4}", ResetPolicy = SequenceResetPolicy.Monthly, Prefix = "WB" },
            })
            .WithSiteOverride(SiteB, new SiteOverride { Weighment = new WeighmentRules { OutwardEnabled = false } });

        var json = ConfigurationJson.Serialize(profile);
        var restored = ConfigurationJson.Deserialize(json);

        Assert.Equal(json, ConfigurationJson.Serialize(restored));
        Assert.Equal(Weight.FromKilograms(200.5m), restored.Defaults.Weighment.MinimumWeight);
        Assert.False(restored.ResolveFor(SiteB).Weighment.OutwardEnabled);
        Assert.Contains("\"weightUnit\": \"Tonne\"", json, StringComparison.Ordinal);
        Assert.Contains("\"minimumWeight\": 200.5", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"schemaVersion\": 99, \"clientId\": \"0190a0b0-0000-7000-8000-000000000000\"}", "config.schema_version")]
    [InlineData("{\"clientId\": \"0190a0b0-0000-7000-8000-000000000000\"}", "config.schema_version")]
    [InlineData("{\"schemaVersion\": 1, \"clientId\": \"0190a0b0-0000-7000-8000-000000000000\", \"unknownSetting\": true}", "config.malformed")]
    [InlineData("{\"schemaVersion\": 1, \"clientId\": \"0190a0b0-0000-7000-8000-000000000000\", \"defaults\": {\"weighment\": {\"minimumWeight\": -5}}}", "weight.negative")]
    public void Rejects_unsupported_or_malformed_documents(string json, string code)
    {
        Assert.Equal(code, Assert.Throws<DomainException>(() => ConfigurationJson.Deserialize(json)).Code);
    }
}
