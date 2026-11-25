using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Slips;

namespace MRF.Weighment.Application.Weighing;

/// <summary>
/// Issues slip numbers from the site's slip settings and this installation's counter. The
/// counter increment is staged in the unit of work, so it commits (or rolls back) together
/// with the weighment that uses the number.
/// </summary>
public sealed class SlipNumberAllocator : ISlipNumberAllocator
{
    private readonly ISessionContext _session;
    private readonly IConfigurationRepository _configurations;
    private readonly ISiteRepository _sites;
    private readonly IInstallationRepository _installations;
    private readonly ISlipCounterRepository _counters;

    public SlipNumberAllocator(
        ISessionContext session,
        IConfigurationRepository configurations,
        ISiteRepository sites,
        IInstallationRepository installations,
        ISlipCounterRepository counters)
    {
        _session = session;
        _configurations = configurations;
        _sites = sites;
        _installations = installations;
        _counters = counters;
    }

    public async Task<string> AllocateAsync(Guid siteId, DateOnly localDate, CancellationToken cancellationToken)
    {
        var site = await _sites.FindAsync(_session.ClientId, siteId, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("Site", siteId);
        var installation = await _installations.FindAsync(_session.ClientId, _session.InstallationId, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("Installation", _session.InstallationId);
        var profile = await _configurations.GetAsync(_session.ClientId, cancellationToken).ConfigureAwait(false)
            ?? ClientConfigurationProfile.CreateDefault(_session.ClientId);

        var slip = profile.ResolveFor(siteId).Slip;
        var format = slip.CreateFormat();
        var counter = await _counters.GetOrCreateAsync(siteId, installation.Id, format.PeriodKey(localDate), cancellationToken).ConfigureAwait(false);
        return format.Format(new SlipNumberContext(slip.Prefix, site.Code, installation.Code, localDate), counter.Next());
    }
}
