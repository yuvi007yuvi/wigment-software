using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Tenancy;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Domain.Masters;

/// <summary>
/// Shared behaviour of client master records (materials, suppliers/customers). A master can be
/// available at all of the client's sites (empty <see cref="SiteIds"/>) or only at listed sites.
/// Masters are never deleted, only deactivated, because historical weighments reference them.
/// </summary>
public abstract class MasterRecord : Entity, ITenantEntity
{
    public const int CodeMaxLength = 20;

    protected MasterRecord()
    {
        Code = string.Empty;
        Name = string.Empty;
        SiteIds = [];
    }

    protected MasterRecord(Guid id, Guid clientId, string code, string name, IEnumerable<Guid>? siteIds, DateTimeOffset atUtc)
        : base(id)
    {
        if (clientId == Guid.Empty)
        {
            throw new DomainException("master.client_required", "A master record must belong to a client.");
        }

        ClientId = clientId;
        Code = NormalizeCode(code);
        Name = Codes.RequireText(name, 200, "master.name_required", "Name");
        SiteIds = NormalizeSites(siteIds);
        IsActive = true;
        CreatedAtUtc = atUtc;
        UpdatedAtUtc = atUtc;
        Revision = 1;
    }

    public Guid ClientId { get; private set; }

    /// <summary>Short code, unique per client among records of the same kind.</summary>
    public string Code { get; private set; }

    public string Name { get; private set; }

    /// <summary>Sites where the record may be used. Empty means all sites.</summary>
    public IReadOnlyList<Guid> SiteIds { get; private set; }

    public bool IsActive { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public int Revision { get; private set; }

    public bool IsAvailableAt(Guid siteId) => IsActive && (SiteIds.Count == 0 || SiteIds.Contains(siteId));

    public void SetActive(bool active, DateTimeOffset atUtc)
    {
        if (IsActive == active)
        {
            return;
        }

        IsActive = active;
        Touch(atUtc);
    }

    protected void UpdateCommon(string name, IEnumerable<Guid>? siteIds, DateTimeOffset atUtc)
    {
        Name = Codes.RequireText(name, 200, "master.name_required", "Name");
        SiteIds = NormalizeSites(siteIds);
        Touch(atUtc);
    }

    protected void Touch(DateTimeOffset atUtc)
    {
        UpdatedAtUtc = atUtc;
        Revision++;
    }

    private static string NormalizeCode(string? code)
    {
        var value = code?.Trim().ToUpperInvariant() ?? string.Empty;
        if (value.Length is 0 or > CodeMaxLength || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            throw new DomainException("master.code_invalid", $"Code must be 1-{CodeMaxLength} letters, digits, '-' or '_'.");
        }

        return value;
    }

    private static Guid[] NormalizeSites(IEnumerable<Guid>? siteIds) =>
        siteIds?.Where(s => s != Guid.Empty).Distinct().Order().ToArray() ?? [];
}

public sealed class Material : MasterRecord
{
    private Material()
    {
    }

    private Material(Guid id, Guid clientId, string code, string name, IEnumerable<Guid>? siteIds, DateTimeOffset atUtc)
        : base(id, clientId, code, name, siteIds, atUtc)
    {
    }

    public string? Category { get; private set; }

    public static Material Create(Guid id, Guid clientId, string code, string name, string? category, IEnumerable<Guid>? siteIds, DateTimeOffset atUtc) =>
        new(id, clientId, code, name, siteIds, atUtc) { Category = Normalize(category) };

    public void Update(string name, string? category, IEnumerable<Guid>? siteIds, DateTimeOffset atUtc)
    {
        Category = Normalize(category);
        UpdateCommon(name, siteIds, atUtc);
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

[Flags]
public enum PartyRoles
{
    None = 0,

    /// <summary>Sends material in (inward weighments).</summary>
    Supplier = 1,

    /// <summary>Receives material (outward weighments).</summary>
    Customer = 2,

    Both = Supplier | Customer,
}

/// <summary>A supplier and/or customer of the client.</summary>
public sealed class Party : MasterRecord
{
    private Party()
    {
    }

    private Party(Guid id, Guid clientId, string code, string name, IEnumerable<Guid>? siteIds, DateTimeOffset atUtc)
        : base(id, clientId, code, name, siteIds, atUtc)
    {
    }

    public PartyRoles Roles { get; private set; }

    public string? Phone { get; private set; }

    public string? Address { get; private set; }

    /// <summary>Optional tax/registration number; format is client-specific and not validated here.</summary>
    public string? TaxId { get; private set; }

    public static Party Create(
        Guid id,
        Guid clientId,
        string code,
        string name,
        PartyRoles roles,
        string? phone,
        string? address,
        string? taxId,
        IEnumerable<Guid>? siteIds,
        DateTimeOffset atUtc)
    {
        EnsureRoles(roles);
        return new Party(id, clientId, code, name, siteIds, atUtc)
        {
            Roles = roles,
            Phone = Normalize(phone),
            Address = Normalize(address),
            TaxId = Normalize(taxId),
        };
    }

    public void Update(string name, PartyRoles roles, string? phone, string? address, string? taxId, IEnumerable<Guid>? siteIds, DateTimeOffset atUtc)
    {
        EnsureRoles(roles);
        Roles = roles;
        Phone = Normalize(phone);
        Address = Normalize(address);
        TaxId = Normalize(taxId);
        UpdateCommon(name, siteIds, atUtc);
    }

    /// <summary>Inward weighments need a supplier, outward weighments a customer.</summary>
    public bool CanBeUsedFor(WeighmentDirection direction) =>
        Roles.HasFlag(direction == WeighmentDirection.Inward ? PartyRoles.Supplier : PartyRoles.Customer);

    private static void EnsureRoles(PartyRoles roles)
    {
        if (roles == PartyRoles.None || (roles & ~PartyRoles.Both) != 0)
        {
            throw new DomainException("party.roles_invalid", "A party must be a supplier, a customer, or both.");
        }
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
