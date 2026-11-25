using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Tenancy;

namespace MRF.Weighment.Tests.Domain;

public class TenancyTests
{
    internal static readonly PostalAddress Address = new("Plot 1, Industrial Area", null, "Pune", "MH", "411001", "India");
    internal static readonly ContactDetails Contact = new("Ops Manager", "+91 90000 00000", "ops@example.com");
    internal static readonly License OpenLicense = new(LicenseStatus.Active, null, 5);
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static Client NewClient(License? license = null) =>
        Client.Register(Guid.CreateVersion7(), " acme01 ", "Test Client", Address, Contact, license ?? OpenLicense, T0);

    [Fact]
    public void Client_code_is_normalized_and_client_is_its_own_tenant()
    {
        var client = NewClient();
        Assert.Equal("ACME01", client.Code);
        Assert.Equal(client.Id, client.ClientId);
        Assert.Equal(ClientStatus.Active, client.Status);
    }

    [Theory]
    [InlineData("A")]
    [InlineData("TOO-LONG")]
    [InlineData("ABCDEFGHIJKLM")]
    public void Invalid_client_codes_are_rejected(string code)
    {
        var ex = Assert.Throws<DomainException>(() => Client.Register(Guid.CreateVersion7(), code, "X", Address, Contact, OpenLicense, T0));
        Assert.Equal("client.code_invalid", ex.Code);
    }

    [Fact]
    public void Contact_requires_phone_or_email_and_valid_email()
    {
        Assert.Equal("contact.required", Assert.Throws<DomainException>(() => new ContactDetails("x", null, " ").EnsureValid()).Code);
        Assert.Equal("contact.email_invalid", Assert.Throws<DomainException>(() => new ContactDetails(null, null, "not-an-email").EnsureValid()).Code);
        new ContactDetails(null, "123", null).EnsureValid();
    }

    [Fact]
    public void Licence_validity_is_inclusive_of_end_date()
    {
        var license = new License(LicenseStatus.Trial, new DateOnly(2026, 6, 30), 1);
        Assert.True(license.IsValidOn(new DateOnly(2026, 6, 30)));
        Assert.False(license.IsValidOn(new DateOnly(2026, 7, 1)));
        Assert.False((license with { Status = LicenseStatus.Revoked }).IsValidOn(new DateOnly(2026, 1, 1)));
        Assert.Throws<DomainException>(() => new License(LicenseStatus.Trial, null, 1).EnsureValid());
    }

    [Fact]
    public void Suspended_or_unlicensed_client_is_not_operational()
    {
        var client = NewClient(new License(LicenseStatus.Active, new DateOnly(2026, 12, 31), 2));
        client.EnsureOperational(new DateOnly(2026, 12, 31));
        Assert.Equal("client.license_invalid", Assert.Throws<DomainException>(() => client.EnsureOperational(new DateOnly(2027, 1, 1))).Code);

        client.ChangeStatus(ClientStatus.Suspended, T0);
        Assert.Equal("client.suspended", Assert.Throws<DomainException>(() => client.EnsureOperational(new DateOnly(2026, 6, 1))).Code);
    }

    [Fact]
    public void Deactivation_is_terminal()
    {
        var client = NewClient();
        client.ChangeStatus(ClientStatus.Deactivated, T0);
        Assert.Throws<DomainException>(() => client.ChangeStatus(ClientStatus.Active, T0));
    }

    [Fact]
    public void Revision_increments_on_change_but_not_on_no_op()
    {
        var client = NewClient();
        client.ChangeStatus(ClientStatus.Active, T0);
        Assert.Equal(1, client.Revision);
        client.ChangeStatus(ClientStatus.Suspended, T0);
        Assert.Equal(2, client.Revision);
    }

    [Fact]
    public void Logo_accepts_png_and_jpeg_only()
    {
        Assert.Equal("image/png", ClientLogo.FromBytes([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00]).ContentType);
        Assert.Equal("image/jpeg", ClientLogo.FromBytes([0xFF, 0xD8, 0xFF, 0xE0]).ContentType);
        Assert.Equal("logo.format", Assert.Throws<DomainException>(() => ClientLogo.FromBytes("GIF89a"u8)).Code);
        Assert.Equal("logo.too_large", Assert.Throws<DomainException>(() => ClientLogo.FromBytes(new byte[ClientLogo.MaxBytes + 1])).Code);
    }

    [Fact]
    public void Site_validates_time_zone_and_computes_local_date()
    {
        var site = Site.Create(Guid.CreateVersion7(), Guid.CreateVersion7(), "s1", "Site One", Address, "India Standard Time", T0);
        Assert.Equal("S1", site.Code);

        // 20:00 UTC on 31 Dec is already 1 Jan in India (UTC+05:30).
        Assert.Equal(new DateOnly(2027, 1, 1), site.LocalDate(new DateTimeOffset(2026, 12, 31, 20, 0, 0, TimeSpan.Zero)));

        var ex = Assert.Throws<DomainException>(() => Site.Create(Guid.CreateVersion7(), Guid.CreateVersion7(), "S2", "X", Address, "Mars/Olympus", T0));
        Assert.Equal("site.timezone_invalid", ex.Code);
    }

    [Fact]
    public void Site_accepts_iana_time_zone_ids()
    {
        var site = Site.Create(Guid.CreateVersion7(), Guid.CreateVersion7(), "S1", "Site", Address, "Asia/Kolkata", T0);
        Assert.Equal("Asia/Kolkata", site.TimeZoneId);
    }

    [Fact]
    public void Installation_cannot_register_to_inactive_site()
    {
        var site = Site.Create(Guid.CreateVersion7(), Guid.CreateVersion7(), "S1", "Site", Address, "UTC", T0);
        var installation = Installation.Register(Guid.CreateVersion7(), site, "a1", "WB-PC-01", T0);
        Assert.Equal("A1", installation.Code);
        Assert.Equal(site.ClientId, installation.ClientId);

        site.SetActive(false, T0);
        Assert.Equal("installation.site_inactive", Assert.Throws<DomainException>(() => Installation.Register(Guid.CreateVersion7(), site, "A2", "PC", T0)).Code);
    }
}
