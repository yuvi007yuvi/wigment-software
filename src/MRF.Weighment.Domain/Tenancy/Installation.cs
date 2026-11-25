using MRF.Weighment.Domain.Common;

namespace MRF.Weighment.Domain.Tenancy;

public enum InstallationStatus
{
    Active = 0,
    Revoked = 1,
}

/// <summary>
/// One registered desktop installation (one PC at one site). Its <see cref="Code"/> is
/// unique within the site and feeds the {INST} slip token so offline installations never
/// issue the same slip number.
/// </summary>
public sealed class Installation : Entity, ISiteEntity
{
    public const int CodeMinLength = 1;
    public const int CodeMaxLength = 4;

    private Installation()
    {
        Code = string.Empty;
        MachineName = string.Empty;
    }

    private Installation(Guid id, Guid clientId, Guid siteId, string code, string machineName, DateTimeOffset atUtc)
        : base(id)
    {
        ClientId = clientId;
        SiteId = siteId;
        Code = code;
        MachineName = machineName;
        Status = InstallationStatus.Active;
        RegisteredAtUtc = atUtc;
        Revision = 1;
    }

    public Guid ClientId { get; private set; }

    public Guid SiteId { get; private set; }

    public string Code { get; private set; }

    public string MachineName { get; private set; }

    public InstallationStatus Status { get; private set; }

    public DateTimeOffset RegisteredAtUtc { get; private set; }

    public DateTimeOffset? RevokedAtUtc { get; private set; }

    public int Revision { get; private set; }

    public static Installation Register(Guid id, Site site, string code, string machineName, DateTimeOffset atUtc)
    {
        ArgumentNullException.ThrowIfNull(site);
        if (!site.IsActive)
        {
            throw new DomainException("installation.site_inactive", "Installations cannot be registered to an inactive site.");
        }

        return new Installation(
            id,
            site.ClientId,
            site.Id,
            Codes.Normalize(code, CodeMinLength, CodeMaxLength, "installation"),
            Codes.RequireText(machineName, 100, "installation.machine_required", "Machine name"),
            atUtc);
    }

    public void Revoke(DateTimeOffset atUtc)
    {
        if (Status == InstallationStatus.Revoked)
        {
            return;
        }

        Status = InstallationStatus.Revoked;
        RevokedAtUtc = atUtc;
        Revision++;
    }
}
