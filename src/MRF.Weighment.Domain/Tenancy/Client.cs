using MRF.Weighment.Domain.Common;

namespace MRF.Weighment.Domain.Tenancy;

public enum ClientStatus
{
    Active = 0,
    Suspended = 1,
    Deactivated = 2,
}

/// <summary>
/// A tenant: one company using the platform. A client's Id is its ClientId, so it
/// implements <see cref="ITenantEntity"/> pointing at itself.
/// </summary>
public sealed class Client : Entity, ITenantEntity
{
    public const int CodeMinLength = 2;
    public const int CodeMaxLength = 12;

    private Client()
    {
        Code = string.Empty;
        Name = string.Empty;
        Address = null!;
        Contact = null!;
        License = null!;
    }

    private Client(Guid id, string code, string name, PostalAddress address, ContactDetails contact, License license, DateTimeOffset atUtc)
        : base(id)
    {
        Code = code;
        Name = name;
        Address = address;
        Contact = contact;
        License = license;
        Status = ClientStatus.Active;
        CreatedAtUtc = atUtc;
        UpdatedAtUtc = atUtc;
        Revision = 1;
    }

    public Guid ClientId => Id;

    public string Code { get; private set; }

    public string Name { get; private set; }

    public PostalAddress Address { get; private set; }

    public ContactDetails Contact { get; private set; }

    public ClientLogo? Logo { get; private set; }

    public ClientStatus Status { get; private set; }

    public License License { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public int Revision { get; private set; }

    public static Client Register(
        Guid id,
        string code,
        string name,
        PostalAddress address,
        ContactDetails contact,
        License license,
        DateTimeOffset atUtc)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(contact);
        ArgumentNullException.ThrowIfNull(license);
        address.EnsureValid();
        contact.EnsureValid();
        license.EnsureValid();

        return new Client(
            id,
            Codes.Normalize(code, CodeMinLength, CodeMaxLength, "client"),
            Codes.RequireText(name, 200, "client.name_required", "Company name"),
            address,
            contact,
            license,
            atUtc);
    }

    public void UpdateProfile(string name, PostalAddress address, ContactDetails contact, DateTimeOffset atUtc)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(contact);
        address.EnsureValid();
        contact.EnsureValid();

        Name = Codes.RequireText(name, 200, "client.name_required", "Company name");
        Address = address;
        Contact = contact;
        Touch(atUtc);
    }

    public void SetLogo(ClientLogo? logo, DateTimeOffset atUtc)
    {
        Logo = logo;
        Touch(atUtc);
    }

    public void ChangeStatus(ClientStatus status, DateTimeOffset atUtc)
    {
        if (Status == ClientStatus.Deactivated && status != ClientStatus.Deactivated)
        {
            // Deactivation is terminal through normal workflows; data is retained for audit.
            throw new DomainException("client.deactivated", "A deactivated client cannot be reactivated.");
        }

        if (Status == status)
        {
            return;
        }

        Status = status;
        Touch(atUtc);
    }

    public void ChangeLicense(License license, DateTimeOffset atUtc)
    {
        ArgumentNullException.ThrowIfNull(license);
        license.EnsureValid();
        License = license;
        Touch(atUtc);
    }

    /// <summary>Throws unless the client may perform weighments on <paramref name="today"/>.</summary>
    public void EnsureOperational(DateOnly today)
    {
        switch (Status)
        {
            case ClientStatus.Suspended:
                throw new DomainException("client.suspended", "This client account is suspended. Contact your administrator.");
            case ClientStatus.Deactivated:
                throw new DomainException("client.deactivated", "This client account has been deactivated.");
        }

        if (!License.IsValidOn(today))
        {
            throw new DomainException("client.license_invalid", "The licence for this client has expired or is not active.");
        }
    }

    private void Touch(DateTimeOffset atUtc)
    {
        UpdatedAtUtc = atUtc;
        Revision++;
    }
}
