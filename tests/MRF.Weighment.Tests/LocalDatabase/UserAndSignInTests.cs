using Microsoft.EntityFrameworkCore;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Application.Security;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.LocalDatabase;

namespace MRF.Weighment.Tests.LocalDatabase;

public class UserAndSignInTests
{
    private const string OperatorPassword = "operator-pass-1";

    private static Task<UserSummary> CreateUserAsync(LocalDbHarness h, string username, UserRole role, string password = OperatorPassword) =>
        h.RunAsync<UserManagementService, UserSummary>(u => u.CreateAsync(new CreateUserCommand(username, "User " + username, role, [], password)));

    [Fact]
    public async Task Admin_signs_in_with_effective_permissions()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var user = await h.ProvisionAndSignInAsync();

        Assert.True(h.Session.IsSignedIn);
        Assert.Equal(UserRole.ClientAdmin, user.Role);
        Assert.Contains(Permission.ManageUsers, h.Session.Permissions);
        Assert.False(user.MustChangePassword);
    }

    [Fact]
    public async Task Username_is_case_insensitive_and_password_is_not()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAsync();

        await h.SignInAsync("  ADMIN ", LocalDbHarness.AdminPassword);
        await Assert.ThrowsAsync<AuthenticationFailedException>(() => h.SignInAsync("admin", LocalDbHarness.AdminPassword.ToUpperInvariant()));
    }

    [Fact]
    public async Task Unknown_user_and_wrong_password_give_the_same_message_and_are_audited()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAsync();

        var unknown = await Assert.ThrowsAsync<AuthenticationFailedException>(() => h.SignInAsync("nobody", "whatever-123"));
        var wrong = await Assert.ThrowsAsync<AuthenticationFailedException>(() => h.SignInAsync("admin", "wrong-password"));
        Assert.Equal(unknown.Message, wrong.Message);
        Assert.False(h.Session.IsSignedIn);

        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            var failures = await db.AuditEntries.Where(a => a.Action == AuditAction.UserLoginFailed).ToListAsync();
            Assert.Equal(2, failures.Count);
            Assert.Contains(failures, f => f.UserId == WellKnownUsers.Unauthenticated);
        });
    }

    [Fact]
    public async Task Account_locks_after_max_failures_and_unlocks_after_lockout()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAsync();

        for (var i = 0; i < new SecuritySettings().MaxFailedSignIns; i++)
        {
            await Assert.ThrowsAsync<AuthenticationFailedException>(() => h.SignInAsync("admin", "wrong-password"));
        }

        var locked = await Assert.ThrowsAsync<AuthenticationFailedException>(() => h.SignInAsync("admin", LocalDbHarness.AdminPassword));
        Assert.Contains("locked", locked.Message, StringComparison.OrdinalIgnoreCase);

        h.Clock.Advance(TimeSpan.FromMinutes(new SecuritySettings().LockoutMinutes + 1));
        await h.SignInAsync("admin", LocalDbHarness.AdminPassword);
    }

    [Fact]
    public async Task New_user_must_change_password_then_can_sign_in_with_new_one()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await CreateUserAsync(h, "op1", UserRole.Operator);

        var op = await h.SignInAsync("op1", OperatorPassword);
        Assert.True(op.MustChangePassword);
        Assert.DoesNotContain(Permission.ManageUsers, h.Session.Permissions);

        await h.RunAsync<AuthenticationService>(a => a.ChangeOwnPasswordAsync(OperatorPassword, "brand-new-pass-9"));
        Assert.False(h.Session.User.MustChangePassword);

        await Assert.ThrowsAsync<AuthenticationFailedException>(() => h.SignInAsync("op1", OperatorPassword));
        await h.SignInAsync("op1", "brand-new-pass-9");
    }

    [Fact]
    public async Task Password_policy_is_enforced()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();

        Assert.Equal("password.too_short", (await Assert.ThrowsAsync<DomainException>(() => CreateUserAsync(h, "op1", UserRole.Operator, "short"))).Code);
        Assert.Equal("password.contains_username", (await Assert.ThrowsAsync<DomainException>(() => CreateUserAsync(h, "ramesh", UserRole.Operator, "ramesh-2026-pass"))).Code);
        Assert.Equal("password.too_simple", (await Assert.ThrowsAsync<DomainException>(() => CreateUserAsync(h, "op2", UserRole.Operator, "aaaaaaaaaaaa"))).Code);
    }

    [Fact]
    public async Task Duplicate_username_is_rejected()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await CreateUserAsync(h, "op1", UserRole.Operator);
        Assert.Equal("user.username_taken", (await Assert.ThrowsAsync<DomainException>(() => CreateUserAsync(h, "OP1", UserRole.Operator))).Code);
    }

    [Fact]
    public async Task Supervisor_cannot_create_admins_or_manage_users_without_permission()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await CreateUserAsync(h, "sup1", UserRole.Supervisor);
        await h.SignInAsync("sup1", OperatorPassword);

        await Assert.ThrowsAsync<AccessDeniedException>(() => CreateUserAsync(h, "op9", UserRole.Operator));
    }

    [Fact]
    public async Task Role_escalation_is_blocked_even_with_manage_users_permission()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();

        // Grant supervisors user management, then check they still cannot create a Client Admin.
        var profile = await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.GetProfileAsync());
        var supervisorPermissions = DefaultRolePermissions.For(UserRole.Supervisor).Append(Permission.ManageUsers).ToArray();
        await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.UpdateDefaultsAsync(
            profile.Defaults with
            {
                Security = profile.Defaults.Security with
                {
                    RolePermissions = profile.Defaults.Security.RolePermissions.SetItem(UserRole.Supervisor, [.. supervisorPermissions]),
                },
            },
            profile.Revision,
            "Supervisors manage operators"));

        await CreateUserAsync(h, "sup1", UserRole.Supervisor);
        await h.SignInAsync("sup1", OperatorPassword);
        Assert.Contains(Permission.ManageUsers, h.Session.Permissions);

        await CreateUserAsync(h, "op1", UserRole.Operator);
        await Assert.ThrowsAsync<AccessDeniedException>(() => CreateUserAsync(h, "admin2", UserRole.ClientAdmin));
    }

    [Fact]
    public async Task Admins_cannot_deactivate_or_demote_themselves_but_can_remove_another_admin()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await CreateUserAsync(h, "admin2", UserRole.ClientAdmin);
        var users = await h.RunAsync<UserManagementService, IReadOnlyList<UserSummary>>(u => u.ListAsync());
        var me = users.Single(u => u.Id == h.Session.UserId);

        Assert.Equal("user.self_deactivate", (await Assert.ThrowsAsync<DomainException>(() =>
            h.RunAsync<UserManagementService, UserSummary>(u => u.SetActiveAsync(me.Id, me.Revision, false, "test")))).Code);
        Assert.Equal("user.self_role", (await Assert.ThrowsAsync<DomainException>(() =>
            h.RunAsync<UserManagementService, UserSummary>(u => u.UpdateAsync(new UpdateUserCommand(me.Id, me.Revision, me.DisplayName, UserRole.Operator, []))))).Code);

        // A second admin may deactivate the first; the deactivated admin can no longer sign in.
        await h.SignInAsync("admin2", OperatorPassword);
        await h.RunAsync<UserManagementService, UserSummary>(u => u.SetActiveAsync(me.Id, me.Revision, false, "Left company"));
        await Assert.ThrowsAsync<AuthenticationFailedException>(() => h.SignInAsync("admin", LocalDbHarness.AdminPassword));
    }

    [Fact]
    public async Task Admin_password_reset_forces_change()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var op = await CreateUserAsync(h, "op1", UserRole.Operator);

        await h.RunAsync<UserManagementService, UserSummary>(u => u.ResetPasswordAsync(op.Id, op.Revision, "temporary-pass-7"));
        var signedIn = await h.SignInAsync("op1", "temporary-pass-7");
        Assert.True(signedIn.MustChangePassword);
    }

    [Fact]
    public async Task User_restricted_to_another_site_cannot_sign_in_here()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var otherSite = await h.RunAsync<MRF.Weighment.Application.Tenancy.SiteManagementService, MRF.Weighment.Application.Tenancy.SiteSummary>(s =>
            s.CreateAsync(new MRF.Weighment.Application.Tenancy.CreateSiteCommand("S2", "Site Two", new MRF.Weighment.Domain.Tenancy.PostalAddress("x", null, "c", null, null, "IN"), "UTC")));

        await h.RunAsync<UserManagementService, UserSummary>(u =>
            u.CreateAsync(new CreateUserCommand("op2", "Site two operator", UserRole.Operator, [otherSite.Id], OperatorPassword)));

        var ex = await Assert.ThrowsAsync<AuthenticationFailedException>(() => h.SignInAsync("op2", OperatorPassword));
        Assert.Contains("site", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Suspended_client_cannot_sign_in()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAsync();
        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            var client = await db.Clients.SingleAsync();
            client.ChangeStatus(MRF.Weighment.Domain.Tenancy.ClientStatus.Suspended, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        });

        var ex = await Assert.ThrowsAsync<AuthenticationFailedException>(() => h.SignInAsync("admin", LocalDbHarness.AdminPassword));
        Assert.Contains("suspended", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Sign_out_clears_session_and_is_audited()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await h.RunAsync<AuthenticationService>(a => a.SignOutAsync());

        Assert.False(h.Session.IsSignedIn);
        Assert.Throws<InvalidOperationException>(() => h.Session.UserId);
        await h.RunAsync<WeighmentDbContext>(async db =>
            Assert.Equal(1, await db.AuditEntries.CountAsync(a => a.Action == AuditAction.UserLogout)));
    }
}
