using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Application.Weighing;

public sealed record WeighmentFilter(DateTimeOffset? FromUtc = null, DateTimeOffset? ToUtc = null, WeighmentStatus? Status = null, string? Vehicle = null, int Limit = 500);

/// <summary>
/// Read side for weighments at the current site.
/// - Open weighments are visible to anyone who can create weighments: the second weight is
///   often captured by a different operator than the first.
/// - History is limited to the user's own weighments unless they can view the whole site.
/// </summary>
public sealed class WeighmentQueryService
{
    public const int MaxLimit = 5000;

    private readonly ISessionContext _session;
    private readonly IWeighmentQueries _queries;

    public WeighmentQueryService(ISessionContext session, IWeighmentQueries queries)
    {
        _session = session;
        _queries = queries;
    }

    public Task<IReadOnlyList<WeighmentListItem>> ListOpenAsync(CancellationToken cancellationToken = default)
    {
        if (!_session.Permissions.Contains(Permission.CreateWeighment) && !_session.Permissions.Contains(Permission.ViewSiteTransactions))
        {
            throw new AccessDeniedException(Permission.CreateWeighment);
        }

        return _queries.ListAsync(new WeighmentQuery(_session.ClientId, _session.SiteId, Status: WeighmentStatus.Open), cancellationToken);
    }

    public Task<IReadOnlyList<WeighmentListItem>> ListAsync(WeighmentFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var ownOnly = RequireHistoryAccess();

        return _queries.ListAsync(
            new WeighmentQuery(
                _session.ClientId,
                _session.SiteId,
                filter.FromUtc,
                filter.ToUtc,
                filter.Status,
                string.IsNullOrWhiteSpace(filter.Vehicle) ? null : NormalizeVehicleFragment(filter.Vehicle),
                ownOnly ? _session.UserId : null,
                Math.Clamp(filter.Limit, 1, MaxLimit)),
            cancellationToken);
    }

    public async Task<WeighmentListItem> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var item = await _queries.GetAsync(_session.ClientId, _session.SiteId, id, cancellationToken).ConfigureAwait(false);
        return item is not null && CanSee(item) ? item : throw new NotFoundException("Weighment", id);
    }

    /// <summary>Open weighments are shared work; closed ones follow the history rule.</summary>
    private bool CanSee(WeighmentListItem item)
    {
        var p = _session.Permissions;
        // Every role that may open Slip History sees all of the site's slips, not just its own.
        if (p.Contains(Permission.ViewSiteTransactions) || p.Contains(Permission.ViewOwnTransactions))
        {
            return true;
        }

        if (item.Status == WeighmentStatus.Open && p.Contains(Permission.CreateWeighment))
        {
            return true;
        }

        return false;
    }

    private bool RequireHistoryAccess()
    {
        if (_session.Permissions.Contains(Permission.ViewSiteTransactions) || _session.Permissions.Contains(Permission.ViewOwnTransactions))
        {
            return false;
        }

        throw new AccessDeniedException(Permission.ViewOwnTransactions);
    }

    /// <summary>Same normalization as <see cref="VehicleNumber"/> so "mh 12" finds "MH12AB1234".</summary>
    private static string NormalizeVehicleFragment(string value) =>
        new(value.Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
}
