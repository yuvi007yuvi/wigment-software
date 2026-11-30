using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;

namespace MRF.Weighment.Application.Security;

public sealed record CreateUserCommand(string Username, string DisplayName, UserRole Role, IReadOnlyList<Guid> SiteIds, string InitialPassword, Guid? CustomRoleId = null);

public sealed record UpdateUserCommand(Guid UserId, int ExpectedRevision, string DisplayName, UserRole Role, IReadOnlyList<Guid> SiteIds, Guid? CustomRoleId = null);

public sealed record UserSummary(
    Guid Id,
    string Username,
    string DisplayName,
    UserRole Role,
    IReadOnlyList<Guid> SiteIds,
    bool IsActive,
    bool MustChangePassword,
    DateTimeOffset? LastSignInAtUtc,
    int Revision,
    Guid? CustomRoleId = null)
{
    public static UserSummary From(User u)
    {
        ArgumentNullException.ThrowIfNull(u);
        return new(u.Id, u.Username, u.DisplayName, u.Role, u.SiteIds, u.IsActive, u.MustChangePassword, u.LastSignInAtUtc, u.Revision, u.CustomRoleId);
    }
}

/// <summary>
/// Client Admin management of local users. Guards: nobody can grant a role above their own,
/// change their own role or status, or remove the client's last active Client Admin.
/// </summary>
public sealed class UserManagementService
{
    private readonly ISessionContext _session;
    private readonly IUserRepository _users;
    private readonly ISiteRepository _sites;
    private readonly IConfigurationRepository _configurations;
    private readonly IPasswordHasher _hasher;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ChangeRecorder _recorder;

    public UserManagementService(
        ISessionContext session,
        IUserRepository users,
        ISiteRepository sites,
        IConfigurationRepository configurations,
        IPasswordHasher hasher,
        IUnitOfWork unitOfWork,
        ChangeRecorder recorder)
    {
        _session = session;
        _users = users;
        _sites = sites;
        _configurations = configurations;
        _hasher = hasher;
        _unitOfWork = unitOfWork;
        _recorder = recorder;
    }

    public async Task<IReadOnlyList<UserSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageUsers);
        var users = await _users.ListAsync(_session.ClientId, cancellationToken).ConfigureAwait(false);
        return users.OrderBy(u => u.Username, StringComparer.Ordinal).Select(UserSummary.From).ToList();
    }

    public async Task<UserSummary> CreateAsync(CreateUserCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        _recorder.Require(Permission.ManageUsers);
        var security = await GetSecurityAsync(cancellationToken).ConfigureAwait(false);
        var role = ResolveRole(security, command.Role, command.CustomRoleId);
        await EnsureSitesBelongToClientAsync(command.SiteIds, cancellationToken).ConfigureAwait(false);

        var username = User.NormalizeUsername(command.Username);
        if (await _users.FindByUsernameAsync(_session.ClientId, username, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw new DomainException("user.username_taken", $"Username '{username}' is already in use.");
        }

        PasswordPolicy.EnsureAcceptable(command.InitialPassword, username, security);

        var now = _recorder.Now;
        var user = User.Create(Entity.NewId(), _session.ClientId, username, command.DisplayName, role, _hasher.Hash(command.InitialPassword), command.SiteIds, now, customRoleId: command.CustomRoleId);
        _users.Add(user);
        _recorder.Record(AuditAction.UserCreated, user.ClientId, null, AuthenticationService.UserEntityType, user.Id, user.Revision, null, ChangeRecorder.Snapshot(UserSummary.From(user)), null, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return UserSummary.From(user);
    }

    public async Task<UserSummary> UpdateAsync(UpdateUserCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        _recorder.Require(Permission.ManageUsers);

        var user = await LoadAsync(command.UserId, command.ExpectedRevision, cancellationToken).ConfigureAwait(false);
        EnsureCanManage(user);
        var role = ResolveRole(await GetSecurityAsync(cancellationToken).ConfigureAwait(false), command.Role, command.CustomRoleId);
        await EnsureSitesBelongToClientAsync(command.SiteIds, cancellationToken).ConfigureAwait(false);

        if (user.Id == _session.UserId && (role != user.Role || command.CustomRoleId != user.CustomRoleId))
        {
            throw new DomainException("user.self_role", "You cannot change your own role.");
        }

        if (user.Role == UserRole.ClientAdmin && role != UserRole.ClientAdmin)
        {
            await EnsureAnotherActiveAdminAsync(user, cancellationToken).ConfigureAwait(false);
        }

        var previous = ChangeRecorder.Snapshot(UserSummary.From(user));
        var now = _recorder.Now;
        user.Update(command.DisplayName, role, command.SiteIds, now, command.CustomRoleId);
        _recorder.Record(AuditAction.UserUpdated, user.ClientId, null, AuthenticationService.UserEntityType, user.Id, user.Revision, previous, ChangeRecorder.Snapshot(UserSummary.From(user)), null, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return UserSummary.From(user);
    }

    public async Task<UserSummary> SetActiveAsync(Guid userId, int expectedRevision, bool active, string reason, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageUsers);
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new DomainException("user.reason_required", "A reason is required to activate or deactivate a user.");
        }

        var user = await LoadAsync(userId, expectedRevision, cancellationToken).ConfigureAwait(false);
        EnsureCanManage(user);
        if (user.Id == _session.UserId)
        {
            throw new DomainException("user.self_deactivate", "You cannot deactivate your own account.");
        }

        if (!active && user.Role == UserRole.ClientAdmin)
        {
            await EnsureAnotherActiveAdminAsync(user, cancellationToken).ConfigureAwait(false);
        }

        var previous = ChangeRecorder.Snapshot(UserSummary.From(user));
        var now = _recorder.Now;
        user.SetActive(active, now);
        _recorder.Record(AuditAction.UserActivationChanged, user.ClientId, null, AuthenticationService.UserEntityType, user.Id, user.Revision, previous, ChangeRecorder.Snapshot(UserSummary.From(user)), reason, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return UserSummary.From(user);
    }

    /// <summary>Sets a temporary password; the user must change it at next sign-in.</summary>
    public async Task<UserSummary> ResetPasswordAsync(Guid userId, int expectedRevision, string temporaryPassword, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageUsers);
        var user = await LoadAsync(userId, expectedRevision, cancellationToken).ConfigureAwait(false);
        EnsureCanManage(user);

        var security = await GetSecurityAsync(cancellationToken).ConfigureAwait(false);
        PasswordPolicy.EnsureAcceptable(temporaryPassword, user.Username, security);

        var now = _recorder.Now;
        user.ChangePassword(_hasher.Hash(temporaryPassword), mustChangeOnNextSignIn: true, now);
        _recorder.Record(AuditAction.UserPasswordReset, user.ClientId, null, AuthenticationService.UserEntityType, user.Id, user.Revision, null, null, "Reset by administrator", now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return UserSummary.From(user);
    }

    /// <summary>
    /// The role a user will hold: a custom role's tier, or the built-in role. Nobody can hand out a
    /// tier above their own, nor a custom role holding permissions they do not have themselves.
    /// </summary>
    private UserRole ResolveRole(SecuritySettings security, UserRole requested, Guid? customRoleId)
    {
        if (customRoleId is null)
        {
            EnsureCanGrant(requested);
            return requested;
        }

        var custom = security.CustomRoles.FirstOrDefault(r => r.Id == customRoleId)
            ?? throw new DomainException("user.custom_role_unknown", "That role no longer exists.");
        EnsureCanGrant(custom.Tier);
        if (_session.Role != UserRole.ClientAdmin && custom.Permissions.Any(p => !_session.Permissions.Contains(p)))
        {
            throw new AccessDeniedException("You cannot assign a role with permissions you do not have yourself.");
        }

        return custom.Tier;
    }

    private void EnsureCanGrant(UserRole role)
    {
        if (role > _session.Role)
        {
            throw new AccessDeniedException($"You cannot assign the {role} role.");
        }
    }

    private void EnsureCanManage(User target)
    {
        if (target.Role > _session.Role)
        {
            throw new AccessDeniedException("You cannot manage a user with a higher role than your own.");
        }
    }

    private async Task EnsureAnotherActiveAdminAsync(User target, CancellationToken cancellationToken)
    {
        var users = await _users.ListAsync(_session.ClientId, cancellationToken).ConfigureAwait(false);
        if (!users.Any(u => u.Id != target.Id && u.IsActive && u.Role == UserRole.ClientAdmin))
        {
            throw new DomainException("user.last_admin", "The client must keep at least one active Client Admin.");
        }
    }

    private async Task EnsureSitesBelongToClientAsync(IReadOnlyList<Guid>? siteIds, CancellationToken cancellationToken)
    {
        foreach (var siteId in siteIds ?? [])
        {
            if (await _sites.FindAsync(_session.ClientId, siteId, cancellationToken).ConfigureAwait(false) is null)
            {
                throw new NotFoundException("Site", siteId);
            }
        }
    }

    private async Task<User> LoadAsync(Guid userId, int expectedRevision, CancellationToken cancellationToken)
    {
        var user = await _users.FindAsync(_session.ClientId, userId, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("User", userId);
        ChangeRecorder.EnsureRevision(AuthenticationService.UserEntityType, userId, expectedRevision, user.Revision);
        return user;
    }

    private async Task<SecuritySettings> GetSecurityAsync(CancellationToken cancellationToken) =>
        ((await _configurations.GetAsync(_session.ClientId, cancellationToken).ConfigureAwait(false))
            ?? ClientConfigurationProfile.CreateDefault(_session.ClientId)).Defaults.Security;
}
