using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Tenancy;

namespace MRF.Weighment.Application.Security;

/// <summary>Sign-in failure. The message is safe to show and never reveals whether a username exists.</summary>
public sealed class AuthenticationFailedException : Exception
{
    public AuthenticationFailedException(string message)
        : base(message)
    {
    }

    public AuthenticationFailedException()
        : this("Invalid username or password.")
    {
    }

    public AuthenticationFailedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Local sign-in, sign-out and self-service password change.</summary>
public sealed class AuthenticationService
{
    public const string UserEntityType = "user";
    private const string GenericFailure = "Invalid username or password.";

    // Verified against when the username is unknown, so response time does not reveal it.
    private readonly Lazy<string> _dummyHash;

    private readonly SessionState _session;
    private readonly IUserRepository _users;
    private readonly IClientRepository _clients;
    private readonly ISiteRepository _sites;
    private readonly IInstallationRepository _installations;
    private readonly IConfigurationRepository _configurations;
    private readonly IPasswordHasher _hasher;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ChangeRecorder _recorder;

    public AuthenticationService(
        SessionState session,
        IUserRepository users,
        IClientRepository clients,
        ISiteRepository sites,
        IInstallationRepository installations,
        IConfigurationRepository configurations,
        IPasswordHasher hasher,
        IUnitOfWork unitOfWork,
        ChangeRecorder recorder)
    {
        _session = session;
        _users = users;
        _clients = clients;
        _sites = sites;
        _installations = installations;
        _configurations = configurations;
        _hasher = hasher;
        _unitOfWork = unitOfWork;
        _recorder = recorder;
        _dummyHash = new Lazy<string>(() => hasher.Hash(Guid.NewGuid().ToString()));
    }

    public async Task<SignedInUser> SignInAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(password);
        var identity = _session.Installation;
        var now = _recorder.Now;

        await EnsureInstallationOperationalAsync(identity, now, cancellationToken).ConfigureAwait(false);
        var security = await GetSecurityAsync(identity.ClientId, cancellationToken).ConfigureAwait(false);

        var user = await FindUserAsync(identity.ClientId, username, cancellationToken).ConfigureAwait(false);
        if (user is null || !user.IsActive)
        {
            _ = _hasher.Verify(password, _dummyHash.Value);
            await FailAsync(user?.Id ?? WellKnownUsers.Unauthenticated, identity, $"Unknown or inactive user '{Truncate(username)}'", now, cancellationToken).ConfigureAwait(false);
            throw new AuthenticationFailedException(GenericFailure);
        }

        if (user.IsLockedOut(now))
        {
            await FailAsync(user.Id, identity, "Account locked", now, cancellationToken).ConfigureAwait(false);
            throw new AuthenticationFailedException("This account is temporarily locked after repeated failed sign-ins. Try again later or ask an administrator.");
        }

        var verification = _hasher.Verify(password, user.PasswordHash);
        if (verification == PasswordVerification.Failed)
        {
            user.RecordFailedSignIn(now, security.MaxFailedSignIns, TimeSpan.FromMinutes(security.LockoutMinutes));
            await FailAsync(user.Id, identity, user.LockedUntilUtc is null ? "Wrong password" : "Wrong password; account locked", now, cancellationToken).ConfigureAwait(false);
            throw new AuthenticationFailedException(GenericFailure);
        }

        if (!user.CanAccessSite(identity.SiteId))
        {
            await FailAsync(user.Id, identity, "No access to this site", now, cancellationToken).ConfigureAwait(false);
            throw new AuthenticationFailedException("Your account is not permitted to work at this site.");
        }

        user.RecordSuccessfulSignIn(now);
        if (verification == PasswordVerification.SucceededNeedsRehash)
        {
            user.UpgradePasswordHash(_hasher.Hash(password));
        }

        _recorder.RecordAs(user.Id, AuditAction.UserLogin, identity.ClientId, identity.SiteId, UserEntityType, user.Id, user.Revision, null, null, null, now, enqueueSync: false);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var signedIn = new SignedInUser(user.Id, user.Username, user.DisplayName, user.Role, security.PermissionsFor(user.Role, user.CustomRoleId), user.MustChangePassword, security.CustomRoles.FirstOrDefault(r => r.Id == user.CustomRoleId)?.Name);
        _session.SignIn(signedIn);
        return signedIn;
    }

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        if (!_session.IsSignedIn)
        {
            return;
        }

        var user = _session.User;
        _recorder.RecordAs(user.UserId, AuditAction.UserLogout, _session.ClientId, _session.SiteId, UserEntityType, user.UserId, 0, null, null, null, _recorder.Now, enqueueSync: false);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _session.SignOut();
    }

    public async Task ChangeOwnPasswordAsync(string currentPassword, string newPassword, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(currentPassword);
        var signedIn = _session.User;
        var user = await _users.FindAsync(_session.ClientId, signedIn.UserId, cancellationToken).ConfigureAwait(false)
            ?? throw new AuthenticationFailedException("Your account no longer exists.");

        if (_hasher.Verify(currentPassword, user.PasswordHash) == PasswordVerification.Failed)
        {
            throw new AuthenticationFailedException("The current password is incorrect.");
        }

        if (currentPassword == newPassword)
        {
            throw new DomainException("password.unchanged", "The new password must be different from the current one.");
        }

        var security = await GetSecurityAsync(_session.ClientId, cancellationToken).ConfigureAwait(false);
        PasswordPolicy.EnsureAcceptable(newPassword, user.Username, security);

        var now = _recorder.Now;
        user.ChangePassword(_hasher.Hash(newPassword), mustChangeOnNextSignIn: false, now);
        _recorder.Record(AuditAction.UserPasswordChanged, user.ClientId, _session.SiteId, UserEntityType, user.Id, user.Revision, null, null, "Changed by user", now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _session.SignIn(signedIn with { MustChangePassword = false });
    }

    private async Task EnsureInstallationOperationalAsync(InstallationIdentity identity, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var client = await _clients.FindAsync(identity.ClientId, cancellationToken).ConfigureAwait(false);
        var site = await _sites.FindAsync(identity.ClientId, identity.SiteId, cancellationToken).ConfigureAwait(false);
        var installation = await _installations.FindAsync(identity.ClientId, identity.InstallationId, cancellationToken).ConfigureAwait(false);

        if (client is null || site is null || installation is null)
        {
            throw new AuthenticationFailedException("This installation's registration data is missing. Contact support.");
        }

        if (installation.Status != InstallationStatus.Active)
        {
            throw new AuthenticationFailedException("This installation has been revoked.");
        }

        if (!site.IsActive)
        {
            throw new AuthenticationFailedException($"Site {site.Code} is not active.");
        }

        try
        {
            client.EnsureOperational(site.LocalDate(now));
        }
        catch (DomainException ex)
        {
            throw new AuthenticationFailedException(ex.Message, ex);
        }
    }

    private async Task<SecuritySettings> GetSecurityAsync(Guid clientId, CancellationToken cancellationToken)
    {
        var profile = await _configurations.GetAsync(clientId, cancellationToken).ConfigureAwait(false);
        return (profile ?? ClientConfigurationProfile.CreateDefault(clientId)).Defaults.Security;
    }

    private async Task<User?> FindUserAsync(Guid clientId, string username, CancellationToken cancellationToken)
    {
        string normalized;
        try
        {
            normalized = User.NormalizeUsername(username);
        }
        catch (DomainException)
        {
            return null;
        }

        return await _users.FindByUsernameAsync(clientId, normalized, cancellationToken).ConfigureAwait(false);
    }

    private async Task FailAsync(Guid userId, InstallationIdentity identity, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        _recorder.RecordAs(userId, AuditAction.UserLoginFailed, identity.ClientId, identity.SiteId, UserEntityType, userId, 0, null, null, reason, now, enqueueSync: false);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string Truncate(string? value) =>
        value is null ? string.Empty : value.Length <= 40 ? value : value[..40];
}
