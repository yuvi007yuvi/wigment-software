using MRF.Weighment.Domain.Common;

namespace MRF.Weighment.Domain.Tenancy;

public sealed record PostalAddress(
    string Line1,
    string? Line2,
    string City,
    string? State,
    string? PostalCode,
    string Country)
{
    public void EnsureValid()
    {
        Codes.RequireText(Line1, 200, "address.line1_required", "Address line 1");
        Codes.RequireText(City, 100, "address.city_required", "City");
        Codes.RequireText(Country, 100, "address.country_required", "Country");
    }
}

public sealed record ContactDetails(string? ContactPerson, string? Phone, string? Email)
{
    public void EnsureValid()
    {
        if (string.IsNullOrWhiteSpace(Phone) && string.IsNullOrWhiteSpace(Email))
        {
            throw new DomainException("contact.required", "At least a phone number or an email address is required.");
        }

        if (!string.IsNullOrWhiteSpace(Email))
        {
            var at = Email.IndexOf('@', StringComparison.Ordinal);
            if (at <= 0 || at == Email.Length - 1 || Email.Contains(' ', StringComparison.Ordinal))
            {
                throw new DomainException("contact.email_invalid", "The email address is not valid.");
            }
        }
    }
}

public enum LicenseStatus
{
    Trial = 0,
    Active = 1,
    Expired = 2,
    Revoked = 3,
}

/// <summary>Commercial licence for a client. <see cref="ValidUntil"/> is inclusive; null means no end date.</summary>
public sealed record License(LicenseStatus Status, DateOnly? ValidUntil, int MaxInstallations)
{
    public void EnsureValid()
    {
        if (MaxInstallations < 1)
        {
            throw new DomainException("license.max_installations", "A licence must allow at least one installation.");
        }

        if (Status == LicenseStatus.Trial && ValidUntil is null)
        {
            throw new DomainException("license.trial_end", "A trial licence needs an end date.");
        }
    }

    public bool IsValidOn(DateOnly date) =>
        Status is LicenseStatus.Trial or LicenseStatus.Active
        && (ValidUntil is null || date <= ValidUntil.Value);
}

/// <summary>Company logo. Only PNG and JPEG are accepted, up to <see cref="MaxBytes"/>.</summary>
public sealed record ClientLogo
{
    public const int MaxBytes = 1024 * 1024;

    private ClientLogo(ReadOnlyMemory<byte> content, string contentType)
    {
        Content = content;
        ContentType = contentType;
    }

    public ReadOnlyMemory<byte> Content { get; }

    public string ContentType { get; }

    public static ClientLogo FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            throw new DomainException("logo.empty", "The logo file is empty.");
        }

        if (bytes.Length > MaxBytes)
        {
            throw new DomainException("logo.too_large", $"The logo cannot exceed {MaxBytes / 1024} KB.");
        }

        string contentType;
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            contentType = "image/png";
        }
        else if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
        {
            contentType = "image/jpeg";
        }
        else
        {
            throw new DomainException("logo.format", "The logo must be a PNG or JPEG image.");
        }

        return new ClientLogo(bytes.ToArray(), contentType);
    }
}
