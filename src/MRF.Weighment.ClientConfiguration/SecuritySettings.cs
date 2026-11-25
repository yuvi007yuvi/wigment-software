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
