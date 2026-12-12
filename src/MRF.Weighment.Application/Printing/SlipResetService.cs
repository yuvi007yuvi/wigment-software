using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Slips;

namespace MRF.Weighment.Application.Printing;

/// <summary>
/// Clears a site's slips and restarts numbering at plain 1, 2, 3 (no prefix, site or year in the
/// number). Needs <see cref="Permission.ManageClientSettings"/>. The configuration change is audited.
/// </summary>
public sealed class SlipResetService
{
    public const string PlainNumberPattern = "{SEQ}";

    private readonly ISessionContext _session;
    private readonly ConfigurationService _configuration;
    private readonly ISlipResetStore _store;
    private readonly ChangeRecorder _recorder;

    public SlipResetService(ISessionContext session, ConfigurationService configuration, ISlipResetStore store, ChangeRecorder recorder)
    {
        _session = session;
        _configuration = configuration;
        _store = store;
        _recorder = recorder;
    }

    /// <summary>Returns how many weighments (slips) were deleted.</summary>
    public async Task<int> DeleteAllAndRestartAsync(Guid siteId, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageClientSettings);

        // Configuration first: validation may refuse the plain pattern (e.g. several installations
        // at the site), and then nothing must have been deleted.
        var profile = await _configuration.GetProfileAsync(cancellationToken).ConfigureAwait(false);
        var existing = profile.SiteOverrides.GetValueOrDefault(siteId) ?? new SiteOverride();
        var slip = (existing.Slip ?? profile.ResolveFor(siteId).Slip) with
        {
            NumberPattern = PlainNumberPattern,
            ResetPolicy = SequenceResetPolicy.Never,
            Prefix = string.Empty,
        };

        await _configuration.SetSiteOverrideAsync(siteId, existing with { Slip = slip }, profile.Revision, "All slips deleted; slip numbering restarted at 1", cancellationToken).ConfigureAwait(false);
        return await _store.DeleteAllSlipsAsync(_session.ClientId, siteId, cancellationToken).ConfigureAwait(false);
    }
}
