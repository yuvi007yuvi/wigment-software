using Microsoft.EntityFrameworkCore;
using MRF.Weighment.Application.Reports;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.LocalDatabase;

/// <summary>
/// Read-only query behind the Reports screen. The site's slips are narrowed by status and date in SQL; the vehicle
/// type (resolved through the vehicle master) and the slip-number range are applied in memory, because slip
/// numbers are text that needs natural ordering (see <see cref="SlipNumberRange"/>) and SQLite cannot do
/// that. Only a few light columns per slip are read first; the full rows are read for the matches only.
/// </summary>
public sealed class WeighmentReportQueries : IWeighmentReportQueries
{
    private const int FetchBatchSize = 500;

    private readonly WeighmentDbContext _db;

    public WeighmentReportQueries(WeighmentDbContext db)
    {
        _db = db;
    }

    public async Task<WeighmentReportData> QueryAsync(WeighmentReportQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        // The vehicle master decides a slip's vehicle type: by the linked vehicle, else by the vehicle number.
        var vehicles = await _db.Vehicles.AsNoTracking()
            .Where(v => v.ClientId == query.ClientId)
            .Select(v => new { v.Id, v.Number, v.VehicleTypeId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var typeNames = (await _db.VehicleTypes.AsNoTracking()
            .Where(t => t.ClientId == query.ClientId)
            .Select(t => new { t.Id, t.Name })
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(t => t.Id, t => t.Name);
        var typeByVehicleId = vehicles.ToDictionary(v => v.Id, v => v.VehicleTypeId);
        var typeByNumber = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var vehicle in vehicles)
        {
            typeByNumber.TryAdd(vehicle.Number.Value, vehicle.VehicleTypeId);
        }

        var slips = _db.WeighmentTransactions.AsNoTracking().Where(t => t.ClientId == query.ClientId && t.SiteId == query.SiteId);
        if (query.Status is { } status)
        {
            slips = slips.Where(t => t.Status == status);
        }

        // The same bounds Slip History uses: from the start of the first day, up to (not including) the start of the day after the last.
        if (query.FromUtc is { } from)
        {
            slips = slips.Where(t => t.CreatedAtUtc >= from);
        }

        if (query.ToUtc is { } to)
        {
            slips = slips.Where(t => t.CreatedAtUtc < to);
        }

        var candidates = await slips
            .Select(t => new { t.Id, t.SlipNumber, t.CreatedAtUtc, t.VehicleId, t.VehicleNumber })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var matches = new List<(Guid Id, string SlipNumber, DateTimeOffset At, Guid? TypeId)>();
        foreach (var c in candidates)
        {
            Guid? typeId = c.VehicleId is { } vehicleId && typeByVehicleId.TryGetValue(vehicleId, out var linked)
                ? linked
                : typeByNumber.TryGetValue(c.VehicleNumber.Value, out var byNumber) ? byNumber : null;

            if (query.VehicleTypeId is { } wanted && typeId != wanted)
            {
                continue;
            }

            if (!SlipNumberRange.Contains(c.SlipNumber, query.FromSlip, query.ToSlip))
            {
                continue;
            }

            matches.Add((c.Id, c.SlipNumber, c.CreatedAtUtc, typeId));
        }

        var ordered = matches.OrderBy(m => m.SlipNumber, SlipNumberRange.Order).ThenBy(m => m.At).ToList();
        var truncated = ordered.Count > query.Limit;
        if (truncated)
        {
            ordered.RemoveRange(query.Limit, ordered.Count - query.Limit);
        }

        var rows = new Dictionary<Guid, WeighmentReportRow>(ordered.Count);
        foreach (var batch in ordered.Chunk(FetchBatchSize))
        {
            var ids = batch.Select(m => m.Id).ToList();
            var typeOf = batch.ToDictionary(m => m.Id, m => m.TypeId);
            var found = await Project(_db.WeighmentTransactions.AsNoTracking()
                    .Where(t => t.ClientId == query.ClientId && t.SiteId == query.SiteId && ids.Contains(t.Id)))
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            foreach (var row in found)
            {
                var typeId = typeOf[row.Transaction.Id];
                rows[row.Transaction.Id] = Map(row, typeId, typeId is { } id ? typeNames.GetValueOrDefault(id) : null);
            }
        }

        return new WeighmentReportData(ordered.Where(m => rows.ContainsKey(m.Id)).Select(m => rows[m.Id]).ToList(), truncated);
    }

    // Left joins throughout: a missing party, source or destination never drops a slip from the report.
    private IQueryable<Row> Project(IQueryable<WeighmentTransaction> transactions) =>
        from t in transactions
        join m in _db.Materials on t.MaterialId equals m.Id into materials
        from m in materials.DefaultIfEmpty()
        join p in _db.Parties on t.PartyId equals (Guid?)p.Id into parties
        from p in parties.DefaultIfEmpty()
        join s in _db.Sources on t.SourceId equals (Guid?)s.Id into sources
        from s in sources.DefaultIfEmpty()
        join d in _db.Destinations on t.DestinationId equals (Guid?)d.Id into destinations
        from d in destinations.DefaultIfEmpty()
        select new Row(t, m == null ? null : m.Name, p == null ? null : p.Name, s == null ? null : s.Name, d == null ? null : d.Name);

    private static WeighmentReportRow Map(Row row, Guid? vehicleTypeId, string? vehicleTypeName)
    {
        var t = row.Transaction;
        return new WeighmentReportRow(
            t.Id,
            t.SlipNumber,
            t.CreatedAtUtc,
            t.VehicleNumber.Value,
            vehicleTypeId,
            vehicleTypeName,
            row.MaterialName ?? string.Empty,
            row.PartyName,
            row.SourceName,
            row.DestinationName,
            t.Direction,
            t.GrossReading?.Weight.Kilograms,
            t.TareReading?.Weight.Kilograms,
            t.NetWeight?.Kilograms,
            t.DriverName,
            t.Status,
            t.Status == WeighmentStatus.Cancelled ? "Cancelled: " + t.CancellationReason : t.Remarks);
    }

    private sealed record Row(WeighmentTransaction Transaction, string? MaterialName, string? PartyName, string? SourceName, string? DestinationName);
}
