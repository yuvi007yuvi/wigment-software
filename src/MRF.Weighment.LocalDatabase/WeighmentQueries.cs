using Microsoft.EntityFrameworkCore;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.LocalDatabase;

/// <summary>Read-only weighment lists joined with material, party and user names.</summary>
public sealed class WeighmentQueries : IWeighmentQueries
{
    private readonly WeighmentDbContext _db;

    public WeighmentQueries(WeighmentDbContext db)
    {
        _db = db;
    }

    public async Task<IReadOnlyList<WeighmentListItem>> ListAsync(WeighmentQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        // Vehicle numbers are value-converted, so a substring match is done in SQL directly
        // (parameterized; the fragment is already reduced to letters and digits).
        var source = string.IsNullOrEmpty(query.VehicleContains)
            ? _db.WeighmentTransactions
            : _db.WeighmentTransactions.FromSql($"SELECT * FROM weighment_transactions WHERE vehicle_number LIKE {"%" + query.VehicleContains + "%"}");

        var filtered = source.AsNoTracking().Where(t => t.ClientId == query.ClientId && t.SiteId == query.SiteId);
        if (query.FromUtc is { } from)
        {
            filtered = filtered.Where(t => t.CreatedAtUtc >= from);
        }

        if (query.ToUtc is { } to)
        {
            filtered = filtered.Where(t => t.CreatedAtUtc < to);
        }

        if (query.Status is { } status)
        {
            filtered = filtered.Where(t => t.Status == status);
        }

        if (query.CreatedByUserId is { } userId)
        {
            filtered = filtered.Where(t => t.CreatedByUserId == userId);
        }

        var rows = await Project(filtered.OrderByDescending(t => t.CreatedAtUtc).Take(query.Limit))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(Map).ToList();
    }

    public async Task<WeighmentListItem?> GetAsync(Guid clientId, Guid siteId, Guid id, CancellationToken cancellationToken)
    {
        var row = await Project(_db.WeighmentTransactions.AsNoTracking().Where(t => t.Id == id && t.ClientId == clientId && t.SiteId == siteId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : Map(row);
    }

    private IQueryable<Row> Project(IQueryable<WeighmentTransaction> transactions) =>
        from t in transactions
        join m in _db.Materials on t.MaterialId equals m.Id
        join p in _db.Parties on t.PartyId equals (Guid?)p.Id into parties
        from p in parties.DefaultIfEmpty()
        join u in _db.Users on t.CreatedByUserId equals u.Id into users
        from u in users.DefaultIfEmpty()
        select new Row(t, m.Name, p == null ? null : p.Name, u == null ? null : u.DisplayName);

    private static WeighmentListItem Map(Row row)
    {
        var t = row.Transaction;
        return new WeighmentListItem(
            t.Id,
            t.SlipNumber,
            t.Direction,
            t.Sequence,
            t.Status,
            t.VehicleNumber.Value,
            t.MaterialId,
            row.MaterialName,
            t.PartyId,
            row.PartyName,
            t.DriverName,
            t.DriverMobile,
            t.Remarks,
            t.FirstReading.Weight.Kilograms,
            t.FirstReading.CapturedAtUtc,
            t.FirstReading.Mode,
            t.SecondReading?.Weight.Kilograms,
            t.SecondReading?.CapturedAtUtc,
            t.SecondReading?.Mode,
            t.CreatedByUserId,
            row.CreatedByName ?? "(unknown user)",
            t.CancellationReason,
            t.Revision);
    }

    private sealed record Row(WeighmentTransaction Transaction, string MaterialName, string? PartyName, string? CreatedByName);
}
