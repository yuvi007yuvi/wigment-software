using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Domain.Security;

namespace MRF.Weighment.Application.Security;

/// <summary>
/// The desktop's live session: which installation this is (set at startup) and who is signed
/// in. Reading user properties while signed out throws, so no use case can run anonymously.
/// </summary>
public sealed class SessionState : ISessionContext
{
    private InstallationIdentity? _installation;
    private SignedInUser? _user;

    public event EventHandler? Changed;

    public bool IsProvisioned => _installation is not null;

    public bool IsSignedIn => _user is not null;

    public InstallationIdentity Installation => _installation ?? throw new InvalidOperationException("This installation has not been provisioned.");

    public SignedInUser User => _user ?? throw new InvalidOperationException("No user is signed in.");

    public Guid UserId => User.UserId;

    public Guid ClientId => Installation.ClientId;

    public Guid SiteId => Installation.SiteId;

    public Guid InstallationId => Installation.InstallationId;

    public UserRole Role => User.Role;

    public IReadOnlySet<Permission> Permissions => User.Permissions;

    public void SetInstallation(InstallationIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (_installation is not null && _installation != identity)
        {
            throw new InvalidOperationException("The installation identity cannot change while the application is running.");
        }

        _installation = identity;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal void SignIn(SignedInUser user)
    {
        _user = user;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal void SignOut()
    {
        _user = null;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

public sealed record SignedInUser(Guid UserId, string Username, string DisplayName, UserRole Role, IReadOnlySet<Permission> Permissions, bool MustChangePassword, string? RoleName = null);
