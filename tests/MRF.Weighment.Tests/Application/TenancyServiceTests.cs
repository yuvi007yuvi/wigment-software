using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Application.Tenancy;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Configuration;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Tenancy;
using MRF.Weighment.Domain.Weighing;
using MRF.Weighment.Tests.Domain;
using MRF.Weighment.Tests.Fakes;

namespace MRF.Weighment.Tests.Application;

public class TenancyServiceTests
{
    private readonly FakeClock _clock = new();
    private readonly InMemoryTenancyStore _store = new();

    private (ClientAdministrationService Clients, SiteManagementService Sites, ConfigurationService Config) Services(FakeSession session)
    {
        var recorder = new ChangeRecorder(session, _store, _store, _clock);
        var config = new ConfigurationService(session, _store, _store, _store, _store, recorder);
        return (
            new ClientAdministrationService(session, _store, _store, _store, recorder),
            new SiteManagementService(session, _store, config, _store, recorder),
            config);
    }

    private async Task<FakeSession> RegisterClientAndAdminAsync(string code = "ACME")
    {
        var superAdmin = new FakeSession(UserRole.SuperAdmin);
        var client = await Services(superAdmin).Clients.RegisterAsync(
            new RegisterClientCommand(code, "Client " + code, TenancyTests.Address, TenancyTests.Contact, TenancyTests.OpenLicense));
        return new FakeSession(UserRole.ClientAdmin) { ClientId = client.Id };
    }

    private static CreateSiteCommand NewSite(string code) => new(code, "Site " + code, TenancyTests.Address, "India Standard Time");

    [Fact]
    public async Task Registering_client_creates_default_configuration_and_audit()
    {
        var admin = await RegisterClientAndAdminAsync();

        var client = Assert.Single(_store.Clients);
        Assert.Equal(admin.ClientId, client.Id);
        Assert.True(_store.Profiles.ContainsKey(client.Id));
        Assert.Equal([AuditAction.ClientRegistered, AuditAction.ConfigurationChanged], _store.Audit.Select(a => a.Action));
        Assert.All(_store.Audit, a => Assert.Equal(client.Id, a.ClientId));
        Assert.Equal(2, _store.Outbox.Count);
    }

    [Fact]
    public async Task Only_super_admin_can_register_clients()
    {
        var admin = new FakeSession(UserRole.ClientAdmin);
        await Assert.ThrowsAsync<AccessDeniedException>(() => Services(admin).Clients.RegisterAsync(
            new RegisterClientCommand("X1", "X", TenancyTests.Address, TenancyTests.Contact, TenancyTests.OpenLicense)));
        Assert.Empty(_store.Clients);
    }

    [Fact]
    public async Task Duplicate_client_code_is_rejected()
    {
        await RegisterClientAndAdminAsync("ACME");
        var ex = await Assert.ThrowsAsync<DomainException>(() => RegisterClientAndAdminAsync("acme"));
        Assert.Equal("client.code_taken", ex.Code);
    }

    [Fact]
    public async Task Client_admin_manages_sites_of_own_client_only()
    {
        var adminA = await RegisterClientAndAdminAsync("AAA");
        var adminB = await RegisterClientAndAdminAsync("BBB");

        var siteA = await Services(adminA).Sites.CreateAsync(NewSite("S1"));
        await Services(adminB).Sites.CreateAsync(NewSite("S1")); // same code, different client: allowed

        Assert.Single(await Services(adminA).Sites.ListAsync());
        await Assert.ThrowsAsync<NotFoundException>(() =>
            Services(adminB).Sites.UpdateAsync(new UpdateSiteCommand(siteA.Id, siteA.Revision, "Hijack", TenancyTests.Address, "UTC")));
    }

    [Fact]
    public async Task Duplicate_site_code_within_client_is_rejected()
    {
        var admin = await RegisterClientAndAdminAsync();
        await Services(admin).Sites.CreateAsync(NewSite("S1"));
        var ex = await Assert.ThrowsAsync<DomainException>(() => Services(admin).Sites.CreateAsync(NewSite("s1")));
        Assert.Equal("site.code_taken", ex.Code);
    }

    [Fact]
    public async Task Operator_cannot_manage_sites_or_settings()
    {
        var admin = await RegisterClientAndAdminAsync();
        var op = new FakeSession(UserRole.Operator) { ClientId = admin.ClientId };

        await Assert.ThrowsAsync<AccessDeniedException>(() => Services(op).Sites.CreateAsync(NewSite("S1")));
        await Assert.ThrowsAsync<AccessDeniedException>(() => Services(op).Config.UpdateDefaultsAsync(new ConfigurationSections(), 1, null));
    }

    [Fact]
    public async Task Site_deactivation_requires_reason_and_is_audited()
    {
        var admin = await RegisterClientAndAdminAsync();
        var site = await Services(admin).Sites.CreateAsync(NewSite("S1"));

        await Assert.ThrowsAsync<DomainException>(() => Services(admin).Sites.SetActiveAsync(site.Id, site.Revision, false, " "));
        var updated = await Services(admin).Sites.SetActiveAsync(site.Id, site.Revision, false, "Plant closed");

        Assert.False(updated.IsActive);
        Assert.Equal("Plant closed", _store.Audit.Last().Reason);
        Assert.Equal(AuditAction.SiteActivationChanged, _store.Audit.Last().Action);
    }

    [Fact]
    public async Task Site_override_changes_effective_rules_for_that_site_only()
    {
        var admin = await RegisterClientAndAdminAsync();
        var (_, sites, config) = Services(admin);
        var s1 = await sites.CreateAsync(NewSite("S1"));
        var s2 = await sites.CreateAsync(NewSite("S2"));

        var profile = await config.GetProfileAsync();
        await config.SetSiteOverrideAsync(
            s1.Id,
            new SiteOverride { Weighment = new WeighmentRules { DefaultSequence = WeighmentSequence.TareFirst, AllowSequenceOverride = false } },
            profile.Revision,
            "Site 1 weighs empty trucks first");

        var provider = new ConfigurationSiteRulesProvider(_store, _store);
        Assert.Equal(WeighmentSequence.TareFirst, (await provider.GetAsync(admin.ClientId, s1.Id, default)).Rules.DefaultSequence);
        Assert.Equal(WeighmentSequence.GrossFirst, (await provider.GetAsync(admin.ClientId, s2.Id, default)).Rules.DefaultSequence);
        Assert.Equal("India Standard Time", (await provider.GetAsync(admin.ClientId, s1.Id, default)).TimeZone.Id);
    }

    [Fact]
    public async Task Invalid_defaults_are_rejected_with_per_site_issues_and_nothing_saved()
    {
        var admin = await RegisterClientAndAdminAsync();
        var (_, sites, config) = Services(admin);
        var site = await sites.CreateAsync(NewSite("S1"));
        _store.ActiveInstallations[site.Id] = 2;

        var profile = await config.GetProfileAsync();
        var bad = profile.Defaults with { Slip = new SlipSettings { NumberPattern = "{PREFIX}/{YYYY}/{SEQ:5}", Prefix = "MRF" } };

        var ex = await Assert.ThrowsAsync<ConfigurationInvalidException>(() => config.UpdateDefaultsAsync(bad, profile.Revision, null));
        var issue = Assert.Single(ex.Issues);
        Assert.Equal("S1", issue.SiteCode);
        Assert.Equal("slip.inst_token_required", issue.Issue.Code);
        Assert.Equal(profile.Revision, (await config.GetProfileAsync()).Revision);
    }

    [Fact]
    public async Task Configuration_change_is_audited_with_before_and_after_json()
    {
        var admin = await RegisterClientAndAdminAsync();
        var (_, _, config) = Services(admin);
        var profile = await config.GetProfileAsync();

        var updated = await config.UpdateDefaultsAsync(
            profile.Defaults with { General = new GeneralSettings { WeightUnit = WeightUnit.Tonne, WeightDecimals = 2 } },
            profile.Revision,
            "Client reports in tonnes");

        Assert.Equal(profile.Revision + 1, updated.Revision);
        var audit = _store.Audit.Last();
        Assert.Equal(AuditAction.ConfigurationChanged, audit.Action);
        Assert.Equal(admin.UserId, audit.UserId);
        Assert.Equal(WeightUnit.Kilogram, ConfigurationJson.Deserialize(audit.PreviousValue!).Defaults.General.WeightUnit);
        Assert.Equal(WeightUnit.Tonne, ConfigurationJson.Deserialize(audit.NewValue!).Defaults.General.WeightUnit);
        Assert.Equal(updated.Revision, _store.Outbox.Last().Revision);
    }

    [Fact]
    public async Task Stale_configuration_revision_is_rejected()
    {
        var admin = await RegisterClientAndAdminAsync();
        var (_, _, config) = Services(admin);
        var profile = await config.GetProfileAsync();
        await config.UpdateDefaultsAsync(profile.Defaults, profile.Revision, null);

        await Assert.ThrowsAsync<ConcurrencyException>(() => config.UpdateDefaultsAsync(profile.Defaults, profile.Revision, null));
    }

    [Fact]
    public async Task Client_admin_cannot_change_status_or_licence_but_can_edit_own_profile()
    {
        var admin = await RegisterClientAndAdminAsync();
        var (clients, _, _) = Services(admin);
        var client = _store.Clients.Single();

        await Assert.ThrowsAsync<AccessDeniedException>(() => clients.ChangeStatusAsync(client.Id, client.Revision, ClientStatus.Suspended, "x"));
        await Assert.ThrowsAsync<AccessDeniedException>(() => clients.ChangeLicenseAsync(client.Id, client.Revision, TenancyTests.OpenLicense, "x"));

        var updated = await clients.UpdateOwnProfileAsync(client.Revision, "Renamed Pvt Ltd", TenancyTests.Address, TenancyTests.Contact);
        Assert.Equal("Renamed Pvt Ltd", client.Name);
        Assert.Equal(2, updated.Revision);
    }

    [Fact]
    public async Task Super_admin_suspends_client_with_reason()
    {
        await RegisterClientAndAdminAsync();
        var (clients, _, _) = Services(new FakeSession(UserRole.SuperAdmin));
        var client = _store.Clients.Single();

        await Assert.ThrowsAsync<DomainException>(() => clients.ChangeStatusAsync(client.Id, client.Revision, ClientStatus.Suspended, ""));
        var updated = await clients.ChangeStatusAsync(client.Id, client.Revision, ClientStatus.Suspended, "Payment overdue");

        Assert.Equal(ClientStatus.Suspended, updated.Status);
        Assert.Equal(AuditAction.ClientStatusChanged, _store.Audit.Last().Action);
        Assert.Equal("Payment overdue", _store.Audit.Last().Reason);
    }

    [Fact]
    public async Task Logo_upload_is_validated()
    {
        var admin = await RegisterClientAndAdminAsync();
        var (clients, _, _) = Services(admin);
        var client = _store.Clients.Single();

        await Assert.ThrowsAsync<DomainException>(() => clients.SetOwnLogoAsync(client.Revision, "not an image"u8.ToArray()));
        var updated = await clients.SetOwnLogoAsync(client.Revision, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3]);
        Assert.True(updated.HasLogo);
    }

    [Fact]
    public async Task Rules_provider_refuses_inactive_or_foreign_sites()
    {
        var adminA = await RegisterClientAndAdminAsync("AAA");
        var adminB = await RegisterClientAndAdminAsync("BBB");
        var site = await Services(adminA).Sites.CreateAsync(NewSite("S1"));
        var provider = new ConfigurationSiteRulesProvider(_store, _store);

        await Assert.ThrowsAsync<NotFoundException>(() => provider.GetAsync(adminB.ClientId, site.Id, default));

        await Services(adminA).Sites.SetActiveAsync(site.Id, site.Revision, false, "closed");
        Assert.Equal("site.inactive", (await Assert.ThrowsAsync<DomainException>(() => provider.GetAsync(adminA.ClientId, site.Id, default))).Code);
    }
}
