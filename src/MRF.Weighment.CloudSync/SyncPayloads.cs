using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using MRF.Weighment.LocalDatabase;

namespace MRF.Weighment.CloudSync;

/// <summary>
/// Builds the cloud JSON snapshot of a local record. Secrets never leave the PC: users are sent
/// without their password hash, and the client logo is not uploaded (only whether one exists).
/// </summary>
internal static class SyncPayloads
{
    public const string AuditEntryType = "audit_entry";

    private static readonly JsonSerializerOptions Options = CreateOptions();

    public sealed record Built(JsonNode Payload, int Revision, Guid? SiteId);

    public static async Task<Built?> BuildAsync(WeighmentDbContext db, string entityType, Guid id, CancellationToken ct)
    {
        switch (entityType)
        {
            case "weighment_transaction":
                var t = await db.WeighmentTransactions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
                return t is null ? null : new Built(ToNode(t), t.Revision, t.SiteId);
            case "slip_print":
                var p = await db.SlipPrints.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
                return p is null ? null : new Built(ToNode(p), 1, p.SiteId);
            case "material":
                var m = await db.Materials.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
                return m is null ? null : new Built(ToNode(m), m.Revision, null);
            case "party":
                var pa = await db.Parties.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
                return pa is null ? null : new Built(ToNode(pa), pa.Revision, null);
            case "vehicle":
                var v = await db.Vehicles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
                return v is null ? null : new Built(ToNode(v), v.Revision, null);
            case "vehicle_type":
                var vt = await db.VehicleTypes.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
                return vt is null ? null : new Built(ToNode(vt), vt.Revision, null);
            case "source":
                var s = await db.Sources.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
                return s is null ? null : new Built(ToNode(s), s.Revision, null);
            case "destination":
                var d = await db.Destinations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
                return d is null ? null : new Built(ToNode(d), d.Revision, null);
            case "installation":
                var i = await db.Installations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
                return i is null ? null : new Built(ToNode(i), i.Revision, i.SiteId);
            case "site":
                var site = await db.Sites.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
                return site is null ? null : new Built(
                    ToNode(new { site.Id, site.ClientId, site.Code, site.Name, site.Address, site.TimeZoneId, site.IsActive, site.CreatedAtUtc, site.UpdatedAtUtc, site.Revision }),
                    site.Revision,
                    site.Id);
            case "client":
                var c = await db.Clients.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
                return c is null ? null : new Built(
                    ToNode(new { c.Id, c.Code, c.Name, c.Address, c.Contact, c.Status, c.License, HasLogo = c.Logo is not null, c.CreatedAtUtc, c.UpdatedAtUtc, c.Revision }),
                    c.Revision,
                    null);
            case "user":
                var u = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
                return u is null ? null : new Built(
                    ToNode(new { u.Id, u.ClientId, u.Username, u.DisplayName, u.Role, u.CustomRoleId, u.SiteIds, u.IsActive, u.CreatedAtUtc, u.UpdatedAtUtc, u.Revision }),
                    u.Revision,
                    null);
            case "client_configuration":
                var cfg = await db.ConfigurationProfiles.AsNoTracking().FirstOrDefaultAsync(x => x.ClientId == id, ct).ConfigureAwait(false);
                return cfg is null ? null : new Built(JsonNode.Parse(cfg.Json)!, cfg.Revision, null);
            case AuditEntryType:
                var a = await db.AuditEntries.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
                return a is null ? null : new Built(ToNode(a), 1, a.SiteId);
            default:
                return null;
        }
    }

    public static JsonNode ToNode<T>(T value) => JsonSerializer.SerializeToNode(value, Options)!;

    public static string Hash(JsonNode payload) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload.ToJsonString())));

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        };
        options.Converters.Add(new JsonStringEnumConverter());
        options.MakeReadOnly();
        return options;
    }
}
