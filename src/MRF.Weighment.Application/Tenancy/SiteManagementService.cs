using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Tenancy;

namespace MRF.Weighment.Application.Tenancy;

public sealed record CreateSiteCommand(string Code, string Name, PostalAddress Address, string TimeZoneId);

public sealed record UpdateSiteCommand(Guid SiteId, int ExpectedRevision, string Name, PostalAddress Address, string TimeZoneId);

public sealed record SiteSummary(Guid Id, string Code, string Name, string TimeZoneId, bool IsActive, int Revision)
{
    public static SiteSummary From(Site site)
    {
        ArgumentNullException.ThrowIfNull(site);
        return new(site.Id, site.Code, site.Name, site.TimeZoneId, site.IsActive, site.Revision);
    }
}

/// <summary>Client Admin management of the signed-in client's MRF sites.</summary>
public sealed class SiteManagementService
{
    public const string EntityType = "site";

    private readonly ISessionContext _session;
    private readonly ISiteRepository _sites;
    private readonly ConfigurationService _configuration;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ChangeRecorder _recorder;

    public SiteManagementService(
        ISessionContext session,
        ISiteRepository sites,
        ConfigurationService configuration,
        IUnitOfWork unitOfWork,
        ChangeRecorder recorder)
    {
        _session = session;
        _sites = sites;
        _configuration = configuration;
        _unitOfWork = unitOfWork;
        _recorder = recorder;
    }

    public async Task<IReadOnlyList<SiteSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        var sites = await _sites.ListAsync(_session.ClientId, cancellationToken).ConfigureAwait(false);
        return sites.OrderBy(s => s.Code, StringComparer.Ordinal).Select(SiteSummary.From).ToList();
    }

    public async Task<SiteSummary> CreateAsync(CreateSiteCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        _recorder.Require(Permission.ManageSites);

        var now = _recorder.Now;
        var site = Site.Create(Entity.NewId(), _session.ClientId, command.Code, command.Name, command.Address, command.TimeZoneId, now);

        if (await _sites.CodeExistsAsync(_session.ClientId, site.Code, cancellationToken).ConfigureAwait(false))
        {
            throw new DomainException("site.code_taken", $"Site code {site.Code} is already used by another site of this client.");
        }

        // The new site inherits the client defaults; make sure they are valid for it.
        var profile = await _configuration.GetProfileAsync(cancellationToken).ConfigureAwait(false);
        await _configuration.ValidateAsync(profile, site.Id, cancellationToken, extraSite: site).ConfigureAwait(false);

        _sites.Add(site);
        _recorder.Record(AuditAction.SiteCreated, site.ClientId, site.Id, EntityType, site.Id, site.Revision, null, ChangeRecorder.Snapshot(SiteSummary.From(site)), null, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return SiteSummary.From(site);
    }

    public async Task<SiteSummary> UpdateAsync(UpdateSiteCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        _recorder.Require(Permission.ManageSites);

        var site = await LoadAsync(command.SiteId, command.ExpectedRevision, cancellationToken).ConfigureAwait(false);
        var previous = ChangeRecorder.Snapshot(SiteSummary.From(site));
        var now = _recorder.Now;
        site.Update(command.Name, command.Address, command.TimeZoneId, now);

        _recorder.Record(AuditAction.SiteUpdated, site.ClientId, site.Id, EntityType, site.Id, site.Revision, previous, ChangeRecorder.Snapshot(SiteSummary.From(site)), null, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return SiteSummary.From(site);
    }

    public async Task<SiteSummary> SetActiveAsync(Guid siteId, int expectedRevision, bool active, string reason, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageSites);
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new DomainException("site.reason_required", "A reason is required to activate or deactivate a site.");
        }

        var site = await LoadAsync(siteId, expectedRevision, cancellationToken).ConfigureAwait(false);
        var previous = ChangeRecorder.Snapshot(SiteSummary.From(site));
        var now = _recorder.Now;
        site.SetActive(active, now);

        if (active)
        {
            var profile = await _configuration.GetProfileAsync(cancellationToken).ConfigureAwait(false);
            await _configuration.ValidateAsync(profile, site.Id, cancellationToken).ConfigureAwait(false);
        }

        _recorder.Record(AuditAction.SiteActivationChanged, site.ClientId, site.Id, EntityType, site.Id, site.Revision, previous, ChangeRecorder.Snapshot(SiteSummary.From(site)), reason, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return SiteSummary.From(site);
    }

    private async Task<Site> LoadAsync(Guid siteId, int expectedRevision, CancellationToken cancellationToken)
    {
        var site = await _sites.FindAsync(_session.ClientId, siteId, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("Site", siteId);
        ChangeRecorder.EnsureRevision(EntityType, siteId, expectedRevision, site.Revision);
        return site;
    }
}
