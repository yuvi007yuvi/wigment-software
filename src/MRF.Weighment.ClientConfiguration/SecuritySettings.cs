using System.Collections.Frozen;
using System.Collections.Immutable;
using MRF.Weighment.Domain.Security;

namespace MRF.Weighment.ClientConfiguration;

/// <summary>
/// Client-wide security settings: password policy, lockout and role permission overrides.
/// A role without an override uses <see cref="DefaultRolePermissions"/>.
/// </summary>
public sealed record SecuritySettings
{
    public const int AbsoluteMinimumPasswordLength = 8;

    /// <summary>Permissions only the platform (Super Admin) may hold.</summary>
    public static readonly FrozenSet<Permission> PlatformPermissions =
        new[] { Permission.ManageClients, Permission.ManageSoftwareVersions, Permission.MonitorAllSync }.ToFrozenSet();

    public int MinimumPasswordLength { get; init; } = 10;

    public int MaxFailedSignIns { get; init; } = 5;

    public int LockoutMinutes { get; init; } = 15;

    public ImmutableDictionary<UserRole, ImmutableArray<Permission>> RolePermissions { get; init; } =
        ImmutableDictionary<UserRole, ImmutableArray<Permission>>.Empty;

    /// <summary>Client-defined roles (e.g. "Gate Supervisor"): a name, a tier for the role hierarchy, and their own permissions.</summary>
    public ImmutableArray<CustomRole> CustomRoles { get; init; } = [];

    public const int MaxCustomRoles = 50;

    /// <summary>Permissions of a user: their custom role's if they have one that still exists, else their built-in role's.</summary>
    public IReadOnlySet<Permission> PermissionsFor(UserRole role, Guid? customRoleId)
    {
        if (customRoleId is { } id && role != UserRole.SuperAdmin && CustomRoles.FirstOrDefault(r => r.Id == id) is { } custom)
        {
            return custom.Permissions.ToFrozenSet();
        }

        return PermissionsFor(role);
    }

    public IReadOnlySet<Permission> PermissionsFor(UserRole role) =>
        role != UserRole.SuperAdmin && RolePermissions.TryGetValue(role, out var granted)
            ? granted.ToFrozenSet()
            : DefaultRolePermissions.For(role);

    internal IEnumerable<ConfigurationIssue> Validate()
    {
        if (MinimumPasswordLength is < AbsoluteMinimumPasswordLength or > 128)
        {
            yield return new("security", "security.password_length", $"Minimum password length must be between {AbsoluteMinimumPasswordLength} and 128.");
        }

        if (MaxFailedSignIns is < 1 or > 20)
        {
            yield return new("security", "security.max_failed", "Maximum failed sign-ins must be between 1 and 20.");
        }

        if (LockoutMinutes is < 1 or > 1440)
        {
            yield return new("security", "security.lockout_minutes", "Lockout must be between 1 and 1440 minutes.");
        }

        if (CustomRoles.Length > MaxCustomRoles)
        {
            yield return new("security", "security.too_many_roles", $"A client can have at most {MaxCustomRoles} custom roles.");
        }

        foreach (var custom in CustomRoles)
        {
            if (custom.Id == Guid.Empty || string.IsNullOrWhiteSpace(custom.Name) || custom.Name.Trim().Length > 50)
            {
                yield return new("security", "security.role_name", "Every custom role needs an id and a name of up to 50 characters.");
            }

            if (custom.Tier is not (UserRole.Operator or UserRole.Supervisor))
            {
                yield return new("security", "security.role_tier", $"Custom role '{custom.Name}' must be at Operator or Supervisor level.");
            }

            if (custom.Permissions.IsDefault || custom.Permissions.Any(PlatformPermissions.Contains))
            {
                yield return new("security", "security.role_permissions", $"Custom role '{custom.Name}' has no permission list or holds platform-level permissions.");
            }
        }

        if (CustomRoles.Select(r => r.Id).Distinct().Count() != CustomRoles.Length
            || CustomRoles.Select(r => (r.Name ?? string.Empty).Trim().ToUpperInvariant()).Distinct().Count() != CustomRoles.Length)
        {
            yield return new("security", "security.role_duplicate", "Custom role names and ids must be unique.");
        }

        foreach (var (role, permissions) in RolePermissions)
        {
            if (role == UserRole.SuperAdmin)
            {
                yield return new("security", "security.super_admin_fixed", "Super Admin permissions cannot be changed.");
                continue;
            }

            if (!permissions.IsDefault && permissions.Any(PlatformPermissions.Contains))
            {
                yield return new("security", "security.platform_permission", $"{role} cannot be granted platform-level permissions.");
            }

            if (role == UserRole.ClientAdmin && (permissions.IsDefault || !permissions.Contains(Permission.ManageUsers) || !permissions.Contains(Permission.ManageClientSettings)))
            {
                // Otherwise the client could lock itself out of its own administration.
                yield return new("security", "security.admin_lockout", "Client Admin must keep the Manage Users and Manage Client Settings permissions.");
            }
        }
    }
}
