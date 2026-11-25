using MRF.Weighment.Domain.Common;

namespace MRF.Weighment.Domain.Tenancy;

/// <summary>An MRF site of a client. Each site has its own weighbridge, masters and settings.</summary>
public sealed class Site : Entity, ISiteEntity
{
    public const int CodeMinLength = 1;
    public const int CodeMaxLength = 8;

    private Site()
    {
        Code = string.Empty;
        Name = string.Empty;
        TimeZoneId = string.Empty;
        Address = null!;
    }

    private Site(Guid id, Guid clientId, string code, string name, PostalAddress address, string timeZoneId, DateTimeOffset atUtc)
        : base(id)
    {
        ClientId = clientId;
        Code = code;
        Name = name;
        Address = address;
        TimeZoneId = timeZoneId;
        IsActive = true;
        CreatedAtUtc = atUtc;
        UpdatedAtUtc = atUtc;
        Revision = 1;
    }

    public Guid ClientId { get; private set; }

    public Guid SiteId => Id;

    /// <summary>Short code used in slip numbers ({SITE}); unique within the client.</summary>
    public string Code { get; private set; }

    public string Name { get; private set; }

    public PostalAddress Address { get; private set; }

    /// <summary>Windows or IANA time zone id; defines the site's business day.</summary>
    public string TimeZoneId { get; private set; }

    public bool IsActive { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public int Revision { get; private set; }

    public static Site Create(Guid id, Guid clientId, string code, string name, PostalAddress address, string timeZoneId, DateTimeOffset atUtc)
    {
        if (clientId == Guid.Empty)
        {
            throw new DomainException("site.client_required", "A site must belong to a client.");
        }

        ArgumentNullException.ThrowIfNull(address);
        address.EnsureValid();

        return new Site(
            id,
            clientId,
            Codes.Normalize(code, CodeMinLength, CodeMaxLength, "site"),
            Codes.RequireText(name, 200, "site.name_required", "Site name"),
            address,
            ValidateTimeZone(timeZoneId),
            atUtc);
    }

    public void Update(string name, PostalAddress address, string timeZoneId, DateTimeOffset atUtc)
    {
        ArgumentNullException.ThrowIfNull(address);
        address.EnsureValid();
        Name = Codes.RequireText(name, 200, "site.name_required", "Site name");
        Address = address;
        TimeZoneId = ValidateTimeZone(timeZoneId);
        Touch(atUtc);
    }

    public void SetActive(bool active, DateTimeOffset atUtc)
    {
        if (IsActive == active)
        {
            return;
        }

        IsActive = active;
        Touch(atUtc);
    }

    public TimeZoneInfo TimeZone => TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId);

    public DateOnly LocalDate(DateTimeOffset utc) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utc, TimeZone).DateTime);

    private static string ValidateTimeZone(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId) || !TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId.Trim(), out _))
        {
            throw new DomainException("site.timezone_invalid", $"Unknown time zone '{timeZoneId}'.");
        }

        return timeZoneId.Trim();
    }

    private void Touch(DateTimeOffset atUtc)
    {
        UpdatedAtUtc = atUtc;
        Revision++;
    }
}
