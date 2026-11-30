using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Tenancy;

namespace MRF.Weighment.Domain.Security;

/// <summary>Ids used in audit records for actions not performed by a signed-in user.</summary>
public static class WellKnownUsers
{
    /// <summary>Failed sign-in attempts for usernames that do not exist.</summary>
    public static readonly Guid Unauthenticated = new("00000000-0000-0000-0000-000000000001");

    /// <summary>Changes applied by the cloud sync service (e.g. configuration received from the cloud).</summary>
    public static readonly Guid CloudSync = new("00000000-0000-0000-0000-000000000002");
}

/// <summary>
/// A local user of one client. Usernames are unique per client and case-insensitive.
/// Super Admins are platform users and never exist in a local database.
/// </summary>
public sealed class User : Entity, ITenantEntity
{
    public const int UsernameMinLength = 3;
    public const int UsernameMaxLength = 32;

    private User()
    {
        Username = string.Empty;
        DisplayName = string.Empty;
        PasswordHash = string.Empty;
        SiteIds = [];
    }

    private User(Guid id, Guid clientId, string username, string displayName, UserRole role, string passwordHash, IReadOnlyList<Guid> siteIds, DateTimeOffset atUtc)
        : base(id)
    {
        ClientId = clientId;
        Username = username;
        DisplayName = displayName;
        Role = role;
        PasswordHash = passwordHash;
        SiteIds = siteIds;
        IsActive = true;
        MustChangePassword = true;
        CreatedAtUtc = atUtc;
        UpdatedAtUtc = atUtc;
        Revision = 1;
    }

    public Guid ClientId { get; private set; }

    /// <summary>Normalized (lowercase) login name.</summary>
    public string Username { get; private set; }

    public string DisplayName { get; private set; }

    public UserRole Role { get; private set; }

    /// <summary>Client-defined role, if any. <see cref="Role"/> then holds its tier.</summary>
    public Guid? CustomRoleId { get; private set; }

    public string PasswordHash { get; private set; }

    /// <summary>Sites the user may work at. Empty means all sites of the client.</summary>
    public IReadOnlyList<Guid> SiteIds { get; private set; }

    public bool IsActive { get; private set; }

    /// <summary>Set for new users and after an admin reset; cleared when the user picks their own password.</summary>
    public bool MustChangePassword { get; private set; }

    public int FailedSignInCount { get; private set; }

    public DateTimeOffset? LockedUntilUtc { get; private set; }

    public DateTimeOffset? LastSignInAtUtc { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public int Revision { get; private set; }

    public static string NormalizeUsername(string? username)
    {
        var value = username?.Trim().ToLowerInvariant() ?? string.Empty;
        if (value.Length is < UsernameMinLength or > UsernameMaxLength
            || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
        {
            throw new DomainException(
                "user.username_invalid",
                $"Username must be {UsernameMinLength}-{UsernameMaxLength} characters: letters, digits, '.', '_' or '-'.");
        }

        return value;
    }

    public static User Create(
        Guid id,
        Guid clientId,
        string username,
        string displayName,
        UserRole role,
        string passwordHash,
        IEnumerable<Guid>? siteIds,
        DateTimeOffset atUtc,
        bool mustChangePassword = true,
        Guid? customRoleId = null)
    {
        if (clientId == Guid.Empty)
        {
            throw new DomainException("user.client_required", "A user must belong to a client.");
        }

        EnsureLocalRole(role);
        ArgumentException.ThrowIfNullOrWhiteSpace(passwordHash);

        return new User(
            id,
            clientId,
            NormalizeUsername(username),
            Codes.RequireText(displayName, 100, "user.display_name_required", "Display name"),
            role,
            passwordHash,
            NormalizeSites(siteIds),
            atUtc)
        {
            MustChangePassword = mustChangePassword,
            CustomRoleId = customRoleId,
        };
    }

    public bool CanAccessSite(Guid siteId) => SiteIds.Count == 0 || SiteIds.Contains(siteId);

    public bool IsLockedOut(DateTimeOffset nowUtc) => LockedUntilUtc is { } until && until > nowUtc;

    // Sign-in bookkeeping is local, per-installation security state: it does not change the
    // user definition, so it does not bump Revision (and is not a sync conflict source).
    public void RecordSuccessfulSignIn(DateTimeOffset atUtc)
    {
        FailedSignInCount = 0;
        LockedUntilUtc = null;
        LastSignInAtUtc = atUtc;
    }

    /// <summary>Counts a failed attempt and locks the account once <paramref name="maxAttempts"/> is reached.</summary>
    public void RecordFailedSignIn(DateTimeOffset atUtc, int maxAttempts, TimeSpan lockout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        FailedSignInCount++;
        if (FailedSignInCount >= maxAttempts)
        {
            LockedUntilUtc = atUtc + lockout;
            FailedSignInCount = 0;
        }
    }

    public void ChangePassword(string newPasswordHash, bool mustChangeOnNextSignIn, DateTimeOffset atUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newPasswordHash);
        PasswordHash = newPasswordHash;
        MustChangePassword = mustChangeOnNextSignIn;
        FailedSignInCount = 0;
        LockedUntilUtc = null;
        Touch(atUtc);
    }

    /// <summary>Transparent upgrade of the stored hash (e.g. higher iteration count) after a successful sign-in.</summary>
    public void UpgradePasswordHash(string newPasswordHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newPasswordHash);
        PasswordHash = newPasswordHash;
    }

    public void Update(string displayName, UserRole role, IEnumerable<Guid>? siteIds, DateTimeOffset atUtc, Guid? customRoleId = null)
    {
        CustomRoleId = customRoleId;
        EnsureLocalRole(role);
        DisplayName = Codes.RequireText(displayName, 100, "user.display_name_required", "Display name");
        Role = role;
        SiteIds = NormalizeSites(siteIds);
        Touch(atUtc);
    }

    public void SetActive(bool active, DateTimeOffset atUtc)
    {
        if (IsActive == active)
        {
            return;
        }

        IsActive = active;
        Touch(atUtc);
    }

    private static void EnsureLocalRole(UserRole role)
    {
        if (role == UserRole.SuperAdmin || !Enum.IsDefined(role))
        {
            throw new DomainException("user.role_invalid", "Super Admin accounts are managed centrally and cannot be created locally.");
        }
    }

    private static Guid[] NormalizeSites(IEnumerable<Guid>? siteIds) =>
        siteIds?.Where(s => s != Guid.Empty).Distinct().Order().ToArray() ?? [];

    private void Touch(DateTimeOffset atUtc)
    {
        UpdatedAtUtc = atUtc;
        Revision++;
    }
}
