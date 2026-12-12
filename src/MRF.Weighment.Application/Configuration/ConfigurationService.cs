using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Tenancy;

namespace MRF.Weighment.Application.Configuration;

/// <summary>
/// Reads and changes the signed-in client's configuration profile. Every change is validated
/// against every active site it affects before it is saved, so no site is ever left with an
/// invalid effective configuration.
/// </summary>
public sealed class ConfigurationService
{
    public const string EntityType = "client_configuration";

    private readonly ISessionContext _session;
    private readonly IConfigurationRepository _configurations;
    private readonly ISiteRepository _sites;
    private readonly IInstallationRepository _installations;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ChangeRecorder _recorder;

    public ConfigurationService(
        ISessionContext session,
        IConfigurationRepository configurations,
        ISiteRepository sites,
        IInstallationRepository installations,
        IUnitOfWork unitOfWork,
        ChangeRecorder recorder)
    {
        _session = session;
        _configurations = configurations;
        _sites = sites;
        _installations = installations;
        _unitOfWork = unitOfWork;
        _recorder = recorder;
    }

    public async Task<ClientConfigurationProfile> GetProfileAsync(CancellationToken cancellationToken = default) =>
        await _configurations.GetAsync(_session.ClientId, cancellationToken).ConfigureAwait(false)
        ?? ClientConfigurationProfile.CreateDefault(_session.ClientId);

    public async Task<EffectiveConfiguration> GetEffectiveAsync(Guid siteId, CancellationToken cancellationToken = default)
    {
        _ = await _sites.FindAsync(_session.ClientId, siteId, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("Site", siteId);
        var profile = await GetProfileAsync(cancellationToken).ConfigureAwait(false);
        return profile.ResolveFor(siteId);
    }

    public async Task<ClientConfigurationProfile> UpdateDefaultsAsync(
        ConfigurationSections defaults,
        int expectedRevision,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        _recorder.Require(Permission.ManageClientSettings);

        var current = await LoadAsync(expectedRevision, cancellationToken).ConfigureAwait(false);
        var updated = current.WithDefaults(defaults);
        await ValidateAsync(updated, onlySiteId: null, cancellationToken).ConfigureAwait(false);
        return await SaveAsync(current, updated, siteId: null, reason, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sets (or with null/empty, clears) the override for one site.</summary>
    public async Task<ClientConfigurationProfile> SetSiteOverrideAsync(
        Guid siteId,
        SiteOverride? siteOverride,
        int expectedRevision,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageClientSettings);
        _ = await _sites.FindAsync(_session.ClientId, siteId, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("Site", siteId);

        var current = await LoadAsync(expectedRevision, cancellationToken).ConfigureAwait(false);
        var updated = current.WithSiteOverride(siteId, siteOverride);
        await ValidateAsync(updated, onlySiteId: siteId, cancellationToken).ConfigureAwait(false);
        return await SaveAsync(current, updated, siteId, reason, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Turns manual weight entry on or off for one site (the weighing-screen shortcut). Any user who may enter
    /// manual weights can do it; nothing else in the configuration is touched.
    /// </summary>
    public async Task<ClientConfigurationProfile> SetSiteManualEntryAsync(
        Guid siteId,
        bool allowed,
        CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.EnterManualWeight);
        _ = await _sites.FindAsync(_session.ClientId, siteId, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("Site", siteId);

        var current = await GetProfileAsync(cancellationToken).ConfigureAwait(false);
        var existing = current.SiteOverrides.GetValueOrDefault(siteId) ?? new SiteOverride();
        var weighment = (existing.Weighment ?? current.ResolveFor(siteId).Weighment) with { ManualEntryAllowed = allowed };
        var updated = current.WithSiteOverride(siteId, existing with { Weighment = weighment });
        await ValidateAsync(updated, onlySiteId: siteId, cancellationToken).ConfigureAwait(false);
        return await SaveAsync(current, updated, siteId, allowed ? "Manual weight entry turned on (shortcut)" : "Manual weight entry turned off (shortcut)", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets the weighbridge indicator settings for one site. Uses its own permission
    /// (<see cref="Permission.ConfigureHardware"/>) so hardware can be set up without full settings rights.
    /// </summary>
    public async Task<ClientConfigurationProfile> SetSiteHardwareAsync(
        Guid siteId,
        HardwareSettings hardware,
        int expectedRevision,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        _recorder.Require(Permission.ConfigureHardware);
        _ = await _sites.FindAsync(_session.ClientId, siteId, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("Site", siteId);

        var current = await LoadAsync(expectedRevision, cancellationToken).ConfigureAwait(false);
        var existing = current.SiteOverrides.GetValueOrDefault(siteId) ?? new SiteOverride();
        var updated = current.WithSiteOverride(siteId, existing with { Hardware = hardware });
        await ValidateAsync(updated, onlySiteId: siteId, cancellationToken).ConfigureAwait(false);
        return await SaveAsync(current, updated, siteId, reason ?? "Hardware settings changed", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates the profile for every active site (or just one). Also used by site and
    /// installation changes that alter the facts validation depends on.
    /// </summary>
    internal async Task ValidateAsync(ClientConfigurationProfile profile, Guid? onlySiteId, CancellationToken cancellationToken, Site? extraSite = null)
    {
        var sites = (await _sites.ListAsync(profile.ClientId, cancellationToken).ConfigureAwait(false)).ToList();
        if (extraSite is not null && sites.All(s => s.Id != extraSite.Id))
        {
            sites.Add(extraSite);
        }

        var issues = new List<SiteConfigurationIssue>();
        foreach (var site in sites.Where(s => s.IsActive && (onlySiteId is null || s.Id == onlySiteId)))
        {
            var installations = await _installations.CountActiveAsync(profile.ClientId, site.Id, cancellationToken).ConfigureAwait(false);
            var context = new SiteValidationContext(site.Id, site.Code, installations);
            issues.AddRange(ConfigurationValidator.Validate(profile.ResolveFor(site.Id), context)
                .Select(issue => new SiteConfigurationIssue(site.Id, site.Code, issue)));
        }

        if (issues.Count > 0)
        {
            throw new ConfigurationInvalidException(issues);
        }
    }

    private async Task<ClientConfigurationProfile> LoadAsync(int expectedRevision, CancellationToken cancellationToken)
    {
        var current = await GetProfileAsync(cancellationToken).ConfigureAwait(false);
        ChangeRecorder.EnsureRevision(EntityType, _session.ClientId, expectedRevision, current.Revision);
        return current;
    }

    private async Task<ClientConfigurationProfile> SaveAsync(
        ClientConfigurationProfile previous,
        ClientConfigurationProfile updated,
        Guid? siteId,
        string? reason,
        CancellationToken cancellationToken)
    {
        _configurations.Save(updated);
        _recorder.Record(
            AuditAction.ConfigurationChanged,
            updated.ClientId,
            siteId,
            EntityType,
            updated.ClientId,
            updated.Revision,
            ConfigurationJson.Serialize(previous),
            ConfigurationJson.Serialize(updated),
            reason,
            _recorder.Now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return updated;
    }
}
