using System.Collections.Immutable;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;

namespace MRF.Weighment.Application.Security;

/// <summary>One selectable role: a built-in role (possibly with edited permissions) or a client-defined one.</summary>
public sealed record RoleInfo(
    Guid? CustomRoleId,
    UserRole Tier,
    string Name,
    IReadOnlySet<Permission> Permissions,
    bool IsCustom,
    bool HasOverride,
    int UserCount)
{
    public override string ToString() => Name;
}

/// <summary>
/// RBAC administration: edit what each built-in role may do, and create, change and delete the
/// client's own roles. It rides on the client configuration, so every change is validated,
/// audited and synchronised exactly like other settings, and a Super Admin can also set it from the cloud.
/// Changes apply to a user the next time they sign in.
/// </summary>
public sealed class RoleManagementService
{
    /// <summary>The built-in roles a client can see and edit (Super Admin is fixed and platform-only).</summary>
    public static readonly UserRole[] BuiltInRoles = [UserRole.Operator, UserRole.Supervisor, UserRole.ClientAdmin];

    private readonly ISessionContext _session;
    private readonly ConfigurationService _configuration;
    private readonly IUserRepository _users;
    private readonly ChangeRecorder _recorder;

    public RoleManagementService(ISessionContext session, ConfigurationService configuration, IUserRepository users, ChangeRecorder recorder)
    {
        _session = session;
        _configuration = configuration;
        _users = users;
        _recorder = recorder;
    }

    /// <summary>Permissions a client can hand out: everything except platform-level ones.</summary>
    public static IReadOnlyList<Permission> AssignablePermissions { get; } =
        [.. Enum.GetValues<Permission>().Where(p => !SecuritySettings.PlatformPermissions.Contains(p))];

    /// <summary>Roles for the user form. Needs Manage Users or Manage Client Settings.</summary>
    public async Task<IReadOnlyList<RoleInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        if (!_session.Permissions.Contains(Permission.ManageUsers) && !_session.Permissions.Contains(Permission.ManageClientSettings))
        {
            _recorder.Require(Permission.ManageUsers);
        }

        var security = (await _configuration.GetProfileAsync(cancellationToken).ConfigureAwait(false)).Defaults.Security;
        var users = await _users.ListAsync(_session.ClientId, cancellationToken).ConfigureAwait(false);

        var roles = new List<RoleInfo>();
        foreach (var role in BuiltInRoles)
        {
            roles.Add(new RoleInfo(
                null,
                role,
                role == UserRole.ClientAdmin ? "Client Admin" : role.ToString(),
                security.PermissionsFor(role),
                IsCustom: false,
                HasOverride: security.RolePermissions.ContainsKey(role),
                users.Count(u => u.Role == role && u.CustomRoleId is null)));
        }

        foreach (var custom in security.CustomRoles.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            roles.Add(new RoleInfo(custom.Id, custom.Tier, custom.Name, custom.Permissions.ToHashSet(), IsCustom: true, HasOverride: false, users.Count(u => u.CustomRoleId == custom.Id)));
        }

        return roles;
    }

    /// <summary>Sets the permissions of a built-in role, or restores its defaults when <paramref name="permissions"/> is null.</summary>
    public async Task SaveBuiltInAsync(UserRole role, IReadOnlyCollection<Permission>? permissions, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageClientSettings);
        if (!BuiltInRoles.Contains(role))
        {
            throw new DomainException("role.fixed", "This role cannot be changed.");
        }

        await UpdateSecurityAsync(
            security => security with
            {
                RolePermissions = permissions is null
                    ? security.RolePermissions.Remove(role)
                    : security.RolePermissions.SetItem(role, Normalize(permissions)),
            },
            $"Permissions of {role} changed",
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates (id null) or changes a client-defined role.</summary>
    public async Task<Guid> SaveCustomAsync(Guid? id, string name, UserRole tier, IReadOnlyCollection<Permission> permissions, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        _recorder.Require(Permission.ManageClientSettings);
        var roleId = id ?? Entity.NewId();
        var role = new CustomRole(roleId, (name ?? string.Empty).Trim(), tier, Normalize(permissions));

        await UpdateSecurityAsync(
            security =>
            {
                var existing = security.CustomRoles.FirstOrDefault(r => r.Id == roleId);
                if (id is not null && existing is null)
                {
                    throw new DomainException("role.not_found", "That role no longer exists.");
                }

                return security with
                {
                    CustomRoles = existing is null ? security.CustomRoles.Add(role) : security.CustomRoles.Replace(existing, role),
                };
            },
            id is null ? $"Role '{role.Name}' created" : $"Role '{role.Name}' changed",
            cancellationToken).ConfigureAwait(false);
        return roleId;
    }

    /// <summary>Deletes a custom role. Refused while any user still has it, so nobody silently changes permissions.</summary>
    public async Task DeleteCustomAsync(Guid id, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageClientSettings);
        var assigned = (await _users.ListAsync(_session.ClientId, cancellationToken).ConfigureAwait(false)).Count(u => u.CustomRoleId == id);
        if (assigned > 0)
        {
            throw new DomainException("role.in_use", $"{assigned} user(s) still have this role. Give them another role first.");
        }

        await UpdateSecurityAsync(
            security => security with { CustomRoles = [.. security.CustomRoles.Where(r => r.Id != id)] },
            "Custom role deleted",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task UpdateSecurityAsync(Func<SecuritySettings, SecuritySettings> change, string reason, CancellationToken cancellationToken)
    {
        var profile = await _configuration.GetProfileAsync(cancellationToken).ConfigureAwait(false);
        var security = change(profile.Defaults.Security);
        await _configuration.UpdateDefaultsAsync(profile.Defaults with { Security = security }, profile.Revision, reason, cancellationToken).ConfigureAwait(false);
    }

    private static ImmutableArray<Permission> Normalize(IEnumerable<Permission> permissions) =>
        [.. permissions.Distinct().Order()];
}
