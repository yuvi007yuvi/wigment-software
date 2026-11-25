using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.ClientConfiguration;

namespace MRF.Weighment.Application.Configuration;

/// <summary>Supplies weighment rules and the time zone for a site from its effective configuration.</summary>
public sealed class ConfigurationSiteRulesProvider : ISiteRulesProvider
{
    private readonly IConfigurationRepository _configurations;
    private readonly ISiteRepository _sites;

    public ConfigurationSiteRulesProvider(IConfigurationRepository configurations, ISiteRepository sites)
    {
        _configurations = configurations;
        _sites = sites;
    }

    public async Task<SiteOperatingContext> GetAsync(Guid clientId, Guid siteId, CancellationToken cancellationToken)
    {
        var site = await _sites.FindAsync(clientId, siteId, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("Site", siteId);

        if (!site.IsActive)
        {
            throw new Domain.Common.DomainException("site.inactive", $"Site {site.Code} is not active.");
        }

        var profile = await _configurations.GetAsync(clientId, cancellationToken).ConfigureAwait(false)
            ?? ClientConfigurationProfile.CreateDefault(clientId);

        return new SiteOperatingContext(profile.ResolveFor(siteId).Weighment, site.TimeZone);
    }
}
