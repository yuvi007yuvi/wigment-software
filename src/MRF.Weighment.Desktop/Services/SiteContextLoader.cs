using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Tenancy;

namespace MRF.Weighment.Desktop.Services;

/// <summary>The current client, site and effective configuration, loaded after sign-in.</summary>
public sealed record SiteContext(Client Client, Site Site, EffectiveConfiguration Configuration, DisplayFormat Format);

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
        var client = await scope.ServiceProvider.GetRequiredService<IClientRepository>().FindAsync(_session.ClientId, default).ConfigureAwait(true)
            ?? throw new InvalidOperationException("This installation's client was not found.");
        var site = await scope.ServiceProvider.GetRequiredService<ISiteRepository>().FindAsync(_session.ClientId, _session.SiteId, default).ConfigureAwait(true)
            ?? throw new InvalidOperationException("This installation's site was not found.");
        var configuration = await scope.ServiceProvider.GetRequiredService<ConfigurationService>().GetEffectiveAsync(site.Id).ConfigureAwait(true);
        return new SiteContext(client, site, configuration, new DisplayFormat(configuration.General, site.TimeZone));
    }
}
