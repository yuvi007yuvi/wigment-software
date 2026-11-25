using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Common;

namespace MRF.Weighment.Application.Security;

/// <summary>Length-based password policy (NIST SP 800-63B style: long passwords, no composition rules).</summary>
public static class PasswordPolicy
{
    public const int MaxLength = 128;

    public static void EnsureAcceptable(string? password, string username, SecuritySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (string.IsNullOrEmpty(password) || password.Length < settings.MinimumPasswordLength)
        {
            throw new DomainException("password.too_short", $"Password must be at least {settings.MinimumPasswordLength} characters.");
        }

        if (password.Length > MaxLength)
        {
            throw new DomainException("password.too_long", $"Password cannot exceed {MaxLength} characters.");
        }

        if (password.Trim().Length == 0 || password.Distinct().Count() < 3)
        {
            throw new DomainException("password.too_simple", "Password is too simple.");
        }

        if (!string.IsNullOrEmpty(username) && password.Contains(username, StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainException("password.contains_username", "Password cannot contain the username.");
        }
    }
}
