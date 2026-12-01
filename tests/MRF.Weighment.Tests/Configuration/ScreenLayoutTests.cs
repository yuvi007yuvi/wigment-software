using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Configuration;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Tests.Configuration;

/// <summary>WSMS screen layouts are per-site configuration, not code that checks the client name.</summary>
public class ScreenLayoutTests
{
    private static readonly Guid ClientId = Guid.CreateVersion7();
    private static readonly Guid NatureGreen = Guid.CreateVersion7();
    private static readonly Guid Aligarh = Guid.CreateVersion7();

    [Fact]
    public void Each_site_can_have_its_own_layout_and_labels_and_they_survive_json()
    {
        var profile = ClientConfigurationProfile.CreateDefault(ClientId)
            .WithSiteOverride(NatureGreen, new SiteOverride
            {
                Weighment = new WeighmentRules { Method = WeighmentMethod.SinglePassStoredTare, ScreenLayout = WeighmentScreenLayout.Simple, SourceLabel = "Ward and Work", SourceMenuLabel = "Ward and Work" },
            })
            .WithSiteOverride(Aligarh, new SiteOverride
            {
                Weighment = new WeighmentRules { Method = WeighmentMethod.TwoPass, ScreenLayout = WeighmentScreenLayout.Simple, SourceLabel = "Customer Name", SourceMenuLabel = "Customer Master" },
            });

        var restored = ConfigurationJson.Deserialize(ConfigurationJson.Serialize(profile));

        var ng = restored.ResolveFor(NatureGreen).Weighment;
        var al = restored.ResolveFor(Aligarh).Weighment;
        Assert.Equal((WeighmentMethod.SinglePassStoredTare, WeighmentScreenLayout.Simple, "Ward and Work"), (ng.Method, ng.ScreenLayout, ng.SourceLabel));
        Assert.Equal((WeighmentMethod.TwoPass, WeighmentScreenLayout.Simple, "Customer Master"), (al.Method, al.ScreenLayout, al.SourceMenuLabel));
    }

    [Fact]
    public void Configuration_saved_before_layouts_existed_still_loads_with_the_standard_screen()
    {
        var json = ConfigurationJson.Serialize(new ClientConfigurationProfile { ClientId = ClientId })
            .Replace("\"screenLayout\":\"Standard\",", string.Empty, StringComparison.Ordinal)
            .Replace("\"ScreenLayout\":\"Standard\",", string.Empty, StringComparison.Ordinal);

        var rules = ConfigurationJson.Deserialize(json).Defaults.Weighment;

        Assert.Equal(WeighmentScreenLayout.Standard, rules.ScreenLayout);
        Assert.Null(rules.SourceLabel);
    }

    [Fact]
    public void A_new_client_starts_with_the_wsms_look_and_names()
    {
        var rules = ClientConfigurationProfile.CreateDefault(ClientId).Defaults.Weighment;

        Assert.Equal((WeighmentScreenLayout.Simple, "Customer Name", "Customer Master"), (rules.ScreenLayout, rules.SourceLabel, rules.SourceMenuLabel));
        rules.EnsureValid();
    }

    [Fact]
    public void Overlong_label_is_rejected()
    {
        var rules = new WeighmentRules { SourceLabel = new string('x', WeighmentRules.LabelMaxLength + 1) };
        Assert.Equal("rules.label_too_long", Assert.Throws<DomainException>(rules.EnsureValid).Code);
    }
}
