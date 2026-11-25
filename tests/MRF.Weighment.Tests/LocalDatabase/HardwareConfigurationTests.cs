using MRF.Weighment.Application.Configuration;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Application.Security;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Security;

namespace MRF.Weighment.Tests.LocalDatabase;

public class HardwareConfigurationTests
{
    [Fact]
    public async Task Site_hardware_is_saved_validated_and_permissioned()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var siteId = h.Session.SiteId;
        var profile = await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.GetProfileAsync());

        var tcp = new HardwareSettings { Connection = IndicatorConnection.Tcp, Tcp = new TcpSettings { Host = "192.168.1.50", Port = 4001 } };
        var saved = await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.SetSiteHardwareAsync(siteId, tcp, profile.Revision, null));
        Assert.Equal(IndicatorConnection.Tcp, saved.ResolveFor(siteId).Hardware.Connection);
        Assert.Equal(IndicatorConnection.None, saved.Defaults.Hardware.Connection);

        var invalid = tcp with { Tcp = new TcpSettings { Host = "", Port = 0 } };
        var ex = await Assert.ThrowsAsync<ConfigurationInvalidException>(() =>
            h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.SetSiteHardwareAsync(siteId, invalid, saved.Revision, null)));
        Assert.Contains(ex.Issues, i => i.Issue.Code == "hardware.tcp_host");

        // Operators cannot change hardware.
        await h.RunAsync<UserManagementService, UserSummary>(u => u.CreateAsync(new CreateUserCommand("op1", "Op", UserRole.Operator, [], "operator-pass-1")));
        await h.SignInAsync("op1", "operator-pass-1");
        await Assert.ThrowsAsync<AccessDeniedException>(() =>
            h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.SetSiteHardwareAsync(siteId, new HardwareSettings(), saved.Revision, null)));
    }
}
