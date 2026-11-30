using MRF.Weighment.Application.Errors;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;

namespace MRF.Weighment.Tests.LocalDatabase;

public class RolesAndRbacTests
{
    private const string Password = "operator-pass-1";

    private static Task<Guid> RoleAsync(LocalDbHarness h, string name, UserRole tier, params Permission[] permissions) =>
        h.RunAsync<RoleManagementService, Guid>(r => r.SaveCustomAsync(null, name, tier, permissions));

    private static Task<UserSummary> UserAsync(LocalDbHarness h, string username, UserRole role, Guid? customRoleId = null) =>
        h.RunAsync<UserManagementService, UserSummary>(u => u.CreateAsync(new CreateUserCommand(username, "User " + username, role, [], Password, customRoleId)));

    [Fact]
    public async Task Custom_role_user_gets_exactly_the_role_permissions_and_its_name()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var roleId = await RoleAsync(h, "Gate Supervisor", UserRole.Supervisor, Permission.CreateWeighment, Permission.PrintSlip, Permission.ViewSiteTransactions);
        var created = await UserAsync(h, "gate1", UserRole.Operator, roleId);

        Assert.Equal(UserRole.Supervisor, created.Role); // tier comes from the role
        Assert.Equal(roleId, created.CustomRoleId);

        var signedIn = await h.SignInAsync("gate1", Password);
        Assert.Equal("Gate Supervisor", signedIn.RoleName);
        Assert.Equivalent(new[] { Permission.CreateWeighment, Permission.PrintSlip, Permission.ViewSiteTransactions }, signedIn.Permissions);
    }

    [Fact]
    public async Task Editing_a_built_in_role_changes_what_its_users_get_and_defaults_can_be_restored()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await UserAsync(h, "op1", UserRole.Operator);

        await h.RunAsync<RoleManagementService>(r => r.SaveBuiltInAsync(UserRole.Operator, [Permission.CreateWeighment, Permission.ViewOwnTransactions]));
        Assert.Equivalent(new[] { Permission.CreateWeighment, Permission.ViewOwnTransactions }, (await h.SignInAsync("op1", Password)).Permissions);

        await h.SignInAsync(LocalDbHarness.AdminUsername, LocalDbHarness.AdminPassword);
        await h.RunAsync<RoleManagementService>(r => r.SaveBuiltInAsync(UserRole.Operator, null));
        Assert.Contains(Permission.PrintSlip, (await h.SignInAsync("op1", Password)).Permissions);
    }

    [Fact]
    public async Task Role_rules_are_enforced()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();

        // Platform permissions can never be handed to a client role.
        await Assert.ThrowsAsync<ConfigurationInvalidException>(() => RoleAsync(h, "Bad", UserRole.Operator, Permission.ManageClients));
        // Client Admin keeps the permissions it needs to administer itself.
        await Assert.ThrowsAsync<ConfigurationInvalidException>(() => h.RunAsync<RoleManagementService>(r => r.SaveBuiltInAsync(UserRole.ClientAdmin, [Permission.CreateWeighment])));
        // A custom role cannot sit at admin level, or reuse a name.
        await Assert.ThrowsAsync<ConfigurationInvalidException>(() => RoleAsync(h, "Boss", UserRole.ClientAdmin, Permission.CreateWeighment));
        await RoleAsync(h, "Weigher", UserRole.Operator, Permission.CreateWeighment);
        await Assert.ThrowsAsync<ConfigurationInvalidException>(() => RoleAsync(h, " weigher ", UserRole.Operator, Permission.CreateWeighment));
    }

    [Fact]
    public async Task A_role_in_use_cannot_be_deleted_and_an_unused_one_can()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var roleId = await RoleAsync(h, "Weigher", UserRole.Operator, Permission.CreateWeighment);
        await UserAsync(h, "weigh1", UserRole.Operator, roleId);

        var ex = await Assert.ThrowsAsync<DomainException>(() => h.RunAsync<RoleManagementService>(r => r.DeleteCustomAsync(roleId)));
        Assert.Equal("role.in_use", ex.Code);

        var roles = await h.RunAsync<RoleManagementService, IReadOnlyList<RoleInfo>>(r => r.ListAsync());
        Assert.Equal(1, roles.Single(r => r.CustomRoleId == roleId).UserCount);

        var other = await RoleAsync(h, "Spare", UserRole.Operator, Permission.PrintSlip);
        await h.RunAsync<RoleManagementService>(r => r.DeleteCustomAsync(other));
        Assert.DoesNotContain(await h.RunAsync<RoleManagementService, IReadOnlyList<RoleInfo>>(r => r.ListAsync()), r => r.CustomRoleId == other);
    }

    [Fact]
    public async Task Operators_cannot_manage_roles_and_supervisors_cannot_assign_above_their_level()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var strong = await RoleAsync(h, "Auditor", UserRole.Supervisor, Permission.CreateWeighment, Permission.ViewAudit);
        await UserAsync(h, "op1", UserRole.Operator);
        await UserAsync(h, "mgr", UserRole.Supervisor);

        await h.SignInAsync("op1", Password);
        await Assert.ThrowsAsync<AccessDeniedException>(() => h.RunAsync<RoleManagementService, IReadOnlyList<RoleInfo>>(r => r.ListAsync()));
        await Assert.ThrowsAsync<AccessDeniedException>(() => RoleAsync(h, "Mine", UserRole.Operator, Permission.CreateWeighment));

        // A supervisor without Manage Users cannot create users at all.
        await h.SignInAsync("mgr", Password);
        await Assert.ThrowsAsync<AccessDeniedException>(() => UserAsync(h, "x1", UserRole.Operator, strong));
    }

    [Fact]
    public async Task Deleted_or_unknown_role_falls_back_safely()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var ex = await Assert.ThrowsAsync<DomainException>(() => UserAsync(h, "u1", UserRole.Operator, Guid.NewGuid()));
        Assert.Equal("user.custom_role_unknown", ex.Code);
    }
}
