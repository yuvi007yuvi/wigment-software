using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Tenancy;

namespace MRF.Weighment.Desktop.Services;

/// <summary>The current site's record and effective configuration, loaded after sign-in.</summary>
public sealed record SiteContext(Site Site, EffectiveConfiguration Configuration, DisplayFormat Format);

public sealed class SiteContextLoader
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ISessionContext _session;

    public SiteContextLoader(IServiceScopeFactory scopes, ISessionContext session)
    {
        _scopes = scopes;
        _session = session;
    }

    public async Task<SiteContext> LoadAsync()
    {
        await using var scope = _scopes.CreateAsyncScope();
        var site = await scope.ServiceProvider.GetRequiredService<ISiteRepository>().FindAsync(_session.ClientId, _session.SiteId, default).ConfigureAwait(true)
            ?? throw new InvalidOperationException("This installation's site was not found.");
        var configuration = await scope.ServiceProvider.GetRequiredService<ConfigurationService>().GetEffectiveAsync(site.Id).ConfigureAwait(true);
        return new SiteContext(site, configuration, new DisplayFormat(configuration.General, site.TimeZone));
    }
}
