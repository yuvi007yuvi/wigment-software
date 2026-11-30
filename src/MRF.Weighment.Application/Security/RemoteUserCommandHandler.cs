using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;

namespace MRF.Weighment.Application.Security;

/// <summary>A user administration request sent by the Super Admin from the cloud.</summary>
/// <param name="Kind">"create_user", "reset_password" or "set_active".</param>
public sealed record RemoteUserCommand(
    Guid Id,
    string Kind,
    string Username,
    string? DisplayName,
    string? Role,
    Guid? CustomRoleId,
    string? Password,
    bool? Active);

/// <summary>
/// Applies Super Admin user requests that arrive through cloud sync. There is no signed-in
/// person, so every change is audited as the cloud sync service, with the request id in the
/// reason; a request already applied (its id is in the audit trail) is not applied twice.
/// New and reset passwords are always temporary: the user must change them at the next sign-in.
/// </summary>
public sealed class RemoteUserCommandHandler
{
    public const string ReasonPrefix = "remote-command:";

    private readonly IUserRepository _users;
    private readonly IConfigurationRepository _configurations;
    private readonly IPasswordHasher _hasher;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ChangeRecorder _recorder;

    public RemoteUserCommandHandler(
        IUserRepository users,
        IConfigurationRepository configurations,
        IPasswordHasher hasher,
        IUnitOfWork unitOfWork,
        ChangeRecorder recorder)
    {
        _users = users;
        _configurations = configurations;
        _hasher = hasher;
        _unitOfWork = unitOfWork;
        _recorder = recorder;
    }

    public static string ReasonFor(Guid commandId) => ReasonPrefix + commandId.ToString("N");

    /// <summary>Applies the request and saves. Throws <see cref="DomainException"/> with a message for the Super Admin when it cannot be applied.</summary>
    public async Task<string> ApplyAsync(Guid clientId, Guid siteId, RemoteUserCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var username = User.NormalizeUsername(command.Username);
        var security = ((await _configurations.GetAsync(clientId, cancellationToken).ConfigureAwait(false))
            ?? ClientConfigurationProfile.CreateDefault(clientId)).Defaults.Security;
        var now = _recorder.Now;
        var reason = ReasonFor(command.Id);
        var existing = await _users.FindByUsernameAsync(clientId, username, cancellationToken).ConfigureAwait(false);

        string detail;
        switch (command.Kind)
        {
            case "create_user":
                detail = Create(clientId, siteId, command, username, security, existing, now, reason);
                break;

            case "reset_password":
                {
                    var user = existing ?? throw new DomainException("remote.user_not_found", $"No user '{username}' on this PC.");
                    PasswordPolicy.EnsureAcceptable(command.Password, username, security);
                    user.ChangePassword(_hasher.Hash(command.Password!), mustChangeOnNextSignIn: true, now);
                    Record(AuditAction.UserPasswordReset, clientId, siteId, user, reason, now);
                    detail = $"Password of {username} reset; they must change it at the next sign-in.";
                    break;
                }

            case "set_active":
                {
                    var user = existing ?? throw new DomainException("remote.user_not_found", $"No user '{username}' on this PC.");
                    var active = command.Active ?? throw new DomainException("remote.active_required", "Active or inactive was not specified.");
                    if (!active && user.Role == UserRole.ClientAdmin
                        && !(await _users.ListAsync(clientId, cancellationToken).ConfigureAwait(false)).Any(u => u.Id != user.Id && u.IsActive && u.Role == UserRole.ClientAdmin))
                    {
                        throw new DomainException("remote.last_admin", "That is the last active Client Admin on this PC.");
                    }

                    user.SetActive(active, now);
                    Record(AuditAction.UserActivationChanged, clientId, siteId, user, reason, now);
                    detail = $"{username} {(active ? "activated" : "deactivated")}.";
                    break;
                }

            default:
                throw new DomainException("remote.unknown_kind", $"Unknown request type '{command.Kind}'.");
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return detail;
    }

    private string Create(
        Guid clientId, Guid siteId, RemoteUserCommand command, string username, SecuritySettings security, User? existing, DateTimeOffset now, string reason)
    {
        if (existing is not null)
        {
            throw new DomainException("remote.username_taken", $"Username '{username}' already exists on this PC.");
        }

        var role = UserRole.Operator;
        Guid? customRoleId = null;
        if (command.CustomRoleId is { } roleId)
        {
            var custom = security.CustomRoles.FirstOrDefault(r => r.Id == roleId)
                ?? throw new DomainException("remote.role_unknown", "That custom role does not exist on this PC yet. Publish the configuration first.");
            role = custom.Tier;
            customRoleId = roleId;
        }
        else if (!string.IsNullOrWhiteSpace(command.Role))
        {
            if (!Enum.TryParse(command.Role, ignoreCase: true, out role) || role == UserRole.SuperAdmin)
            {
                throw new DomainException("remote.role_invalid", $"'{command.Role}' is not a role a PC user can have.");
            }
        }

        PasswordPolicy.EnsureAcceptable(command.Password, username, security);
        var user = User.Create(Entity.NewId(), clientId, username, command.DisplayName ?? username, role, _hasher.Hash(command.Password!), null, now, customRoleId: customRoleId);
        _users.Add(user);
        Record(AuditAction.UserCreated, clientId, siteId, user, reason, now);
        return $"User {username} created ({(customRoleId is null ? role.ToString() : security.CustomRoles.First(r => r.Id == customRoleId).Name)}); they must change the password at first sign-in.";
    }

    private void Record(AuditAction action, Guid clientId, Guid siteId, User user, string reason, DateTimeOffset now) =>
        _recorder.RecordAs(
            WellKnownUsers.CloudSync,
            action,
            clientId,
            siteId,
            AuthenticationService.UserEntityType,
            user.Id,
            user.Revision,
            null,
            ChangeRecorder.Snapshot(UserSummary.From(user)),
            reason,
            now);
}
