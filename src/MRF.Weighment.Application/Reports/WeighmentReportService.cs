using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Application.Masters;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Application.Reports;

/// <summary>What the report query needs. Client and site are always required, so a report never leaves the current site.</summary>
public sealed record WeighmentReportQuery(
    Guid ClientId,
    Guid SiteId,
    Guid? VehicleTypeId,
    WeighmentStatus? Status,
    string? FromSlip,
    string? ToSlip,
    int Limit,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null);

/// <summary>Matching slips in slip-number order. <see cref="Truncated"/> is true when more than the limit matched.</summary>
public sealed record WeighmentReportData(IReadOnlyList<WeighmentReportRow> Rows, bool Truncated);

public interface IWeighmentReportQueries
{
    Task<WeighmentReportData> QueryAsync(WeighmentReportQuery query, CancellationToken cancellationToken);
}

/// <summary>
/// The Reports screen: a detailed report of the current site's slips by date, vehicle type and slip-number range.
/// Needs <see cref="Permission.ViewReports"/>; printing and Excel export need <see cref="Permission.ExportReports"/>.
/// </summary>
public sealed class WeighmentReportService
{
    /// <summary>More slips than this are refused (rather than cut off), so a report never shows partial totals.</summary>
    public const int MaxRows = 20_000;

    private readonly ISessionContext _session;
    private readonly IWeighmentReportQueries _queries;
    private readonly IMasterRepository _masters;

    public WeighmentReportService(ISessionContext session, IWeighmentReportQueries queries, IMasterRepository masters)
    {
        _session = session;
        _queries = queries;
        _masters = masters;
    }

    /// <summary>Every vehicle type, inactive ones too: older slips may belong to a type that is no longer used.</summary>
    public async Task<IReadOnlyList<VehicleTypeSummary>> ListVehicleTypesAsync(CancellationToken cancellationToken = default)
    {
        Require(Permission.ViewReports);
        var types = await _masters.ListVehicleTypesAsync(_session.ClientId, cancellationToken).ConfigureAwait(false);
        return types.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).Select(VehicleTypeSummary.From).ToList();
    }

    public async Task<WeighmentReport> RunAsync(WeighmentReportFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        Require(Permission.ViewReports);

        if (SlipNumberRange.Validate(filter.FromSlip, filter.ToSlip) is { } rangeError)
        {
            throw new DomainException("report.slip_range", rangeError);
        }

        if (ReportDateRange.ValidateLimits(filter.FromUtc, filter.ToUtc) is { } dateError)
        {
            throw new DomainException("report.date_range", dateError);
        }

        var data = await _queries.QueryAsync(
            new WeighmentReportQuery(_session.ClientId, _session.SiteId, filter.VehicleTypeId, filter.Status, filter.FromSlip, filter.ToSlip, MaxRows, filter.FromUtc, filter.ToUtc),
            cancellationToken).ConfigureAwait(false);

        if (data.Truncated)
        {
            throw new DomainException(
                "report.too_large",
                $"More than {MaxRows:N0} slips match. Narrow the report with a date range, a vehicle type, a status or a slip number range.");
        }

        return WeighmentReport.From(data.Rows);
    }

    /// <summary>Throws unless the user may print or export reports.</summary>
    public void RequireExport() => Require(Permission.ExportReports);

    private void Require(Permission permission)
    {
        if (!_session.Permissions.Contains(permission))
        {
            throw new AccessDeniedException(permission);
        }
    }
}
