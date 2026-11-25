using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Security;

namespace MRF.Weighment.Tests.Security;

public class SecurityTests
{
    private readonly Pbkdf2PasswordHasher _hasher = new(iterations: 1_000);

    [Fact]
    public void Hash_verifies_and_uses_unique_salt()
    {
        var a = _hasher.Hash("correct-horse");
        var b = _hasher.Hash("correct-horse");

        Assert.NotEqual(a, b);
        Assert.StartsWith("pbkdf2-sha256$1000$", a, StringComparison.Ordinal);
        Assert.Equal(PasswordVerification.Succeeded, _hasher.Verify("correct-horse", a));
        Assert.Equal(PasswordVerification.Failed, _hasher.Verify("correct-horsE", a));
    }

    [Theory]
    [InlineData("")]
    [InlineData("plaintext")]
    [InlineData("pbkdf2-sha256$abc$AAAA$AAAA")]
    [InlineData("pbkdf2-sha256$1000$not-base64$AAAA")]
    [InlineData("md5$1$AAAA$AAAA")]
    public void Malformed_stored_hash_fails_closed(string stored)
    {
        Assert.Equal(PasswordVerification.Failed, _hasher.Verify("anything", stored));
    }

    [Fact]
    public void Weaker_hash_is_flagged_for_upgrade()
    {
        var old = new Pbkdf2PasswordHasher(iterations: 500).Hash("pw-12345678");
        Assert.Equal(PasswordVerification.SucceededNeedsRehash, _hasher.Verify("pw-12345678", old));
    }

    [Fact]
    public void Default_iteration_count_meets_owasp_minimum()
    {
        Assert.True(Pbkdf2PasswordHasher.DefaultIterations >= 600_000);
    }

    [Fact]
    public void Role_override_replaces_defaults_for_that_role_only()
    {
        var settings = new SecuritySettings
        {
            RolePermissions = new SecuritySettings().RolePermissions
                .SetItem(UserRole.Operator, [Permission.CreateWeighment, Permission.CaptureAutomaticWeight]),
        };

        Assert.Equal(2, settings.PermissionsFor(UserRole.Operator).Count);
        Assert.DoesNotContain(Permission.EnterManualWeight, settings.PermissionsFor(UserRole.Operator));
        Assert.Equal(DefaultRolePermissions.For(UserRole.Supervisor).Count, settings.PermissionsFor(UserRole.Supervisor).Count);
    }

    [Fact]
    public void Platform_permissions_and_admin_lockout_are_rejected()
    {
        var settings = new SecuritySettings
        {
            RolePermissions = new SecuritySettings().RolePermissions
                .SetItem(UserRole.Supervisor, [Permission.ManageClients])
                .SetItem(UserRole.ClientAdmin, [Permission.ViewReports]),
        };
        var profile = ClientConfigurationProfile.CreateDefault(Guid.CreateVersion7()).WithDefaults(new ConfigurationSections { Security = settings });

        var codes = ConfigurationValidator.Validate(profile.ResolveFor(Guid.CreateVersion7()), new SiteValidationContext(Guid.Empty, "S", 1))
            .Select(i => i.Code).ToList();

        Assert.Contains("security.platform_permission", codes);
        Assert.Contains("security.admin_lockout", codes);
    }

    [Fact]
    public void Super_admin_cannot_be_created_locally()
    {
        var ex = Assert.Throws<DomainException>(() =>
            User.Create(Guid.CreateVersion7(), Guid.CreateVersion7(), "root", "Root", UserRole.SuperAdmin, "hash", null, DateTimeOffset.UnixEpoch));
        Assert.Equal("user.role_invalid", ex.Code);
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("has space")]
    [InlineData("semi;colon")]
    public void Invalid_usernames_are_rejected(string username)
    {
        Assert.Throws<DomainException>(() => User.NormalizeUsername(username));
    }

    [Fact]
    public void Lockout_counter_resets_after_locking()
    {
        var user = User.Create(Guid.CreateVersion7(), Guid.CreateVersion7(), "op1", "Op", UserRole.Operator, "hash", null, DateTimeOffset.UnixEpoch);
        var t = DateTimeOffset.UnixEpoch;
        user.RecordFailedSignIn(t, 2, TimeSpan.FromMinutes(5));
        Assert.False(user.IsLockedOut(t));
        user.RecordFailedSignIn(t, 2, TimeSpan.FromMinutes(5));
        Assert.True(user.IsLockedOut(t.AddMinutes(4)));
        Assert.False(user.IsLockedOut(t.AddMinutes(5)));
        Assert.Equal(0, user.FailedSignInCount);
        Assert.Equal(1, user.Revision);
    }
}
