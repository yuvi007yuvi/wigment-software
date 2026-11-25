using System.Collections.Frozen;

namespace MRF.Weighment.Domain.Security;

public enum UserRole
{
    Operator = 0,
    Supervisor = 1,
    ClientAdmin = 2,
    SuperAdmin = 3,
}

[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711", Justification = "'Permission' is the domain term.")]
public enum Permission
{
    // Platform
    ManageClients,
    ManageSoftwareVersions,
    MonitorAllSync,

    // Client administration
    ManageClientSettings,
    ManageSites,
    ManageUsers,
    ConfigureHardware,
    ManageMasters,

    // Weighment operations
    CreateWeighment,
    CaptureAutomaticWeight,
    EnterManualWeight,
    PrintSlip,
    ReprintSlip,
    ViewOwnTransactions,
    ViewSiteTransactions,
    CancelTransaction,
    RequestCorrection,
    ApproveCorrection,

    // Reporting, audit and maintenance
    ViewReports,
    ExportReports,
    ViewAudit,
    RunManualSync,
    ManageBackups,
}

/// <summary>
/// Default permission matrix for each role. Clients can override this per role through
/// configuration; this is only the starting point applied when a client is created.
/// </summary>
public static class DefaultRolePermissions
{
    private static readonly Permission[] OperatorPermissions =
    [
        Permission.CreateWeighment,
        Permission.CaptureAutomaticWeight,
        Permission.EnterManualWeight,
        Permission.PrintSlip,
        Permission.ViewOwnTransactions,
        Permission.RequestCorrection,
    ];

    private static readonly Permission[] SupervisorPermissions =
    [
        .. OperatorPermissions,
        Permission.ReprintSlip,
        Permission.ViewSiteTransactions,
        Permission.CancelTransaction,
        Permission.ApproveCorrection,
        Permission.ViewReports,
        Permission.ExportReports,
        Permission.RunManualSync,
    ];

    private static readonly Permission[] ClientAdminPermissions =
    [
        .. SupervisorPermissions,
        Permission.ManageClientSettings,
        Permission.ManageSites,
        Permission.ManageUsers,
        Permission.ConfigureHardware,
        Permission.ManageMasters,
        Permission.ViewAudit,
        Permission.ManageBackups,
    ];

    private static readonly FrozenDictionary<UserRole, FrozenSet<Permission>> Matrix =
        new Dictionary<UserRole, FrozenSet<Permission>>
        {
            [UserRole.Operator] = OperatorPermissions.ToFrozenSet(),
            [UserRole.Supervisor] = SupervisorPermissions.ToFrozenSet(),
            [UserRole.ClientAdmin] = ClientAdminPermissions.ToFrozenSet(),
            [UserRole.SuperAdmin] = Enum.GetValues<Permission>().ToFrozenSet(),
        }.ToFrozenDictionary();

    public static IReadOnlySet<Permission> For(UserRole role) =>
        Matrix.TryGetValue(role, out var set) ? set : FrozenSet<Permission>.Empty;
}
