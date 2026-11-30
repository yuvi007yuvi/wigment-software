using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Domain.Security;

namespace MRF.Weighment.Desktop.ViewModels;

public sealed partial class PermissionChoice : ObservableObject
{
    public PermissionChoice(Permission permission)
    {
        Permission = permission;
        Label = Regex.Replace(permission.ToString(), "(?<=[a-z])(?=[A-Z])", " ");
        Group = permission switch
        {
            Permission.ManageClientSettings or Permission.ManageSites or Permission.ManageUsers or Permission.ConfigureHardware or Permission.ManageMasters => "Administration",
            Permission.ViewReports or Permission.ExportReports or Permission.ViewAudit or Permission.RunManualSync or Permission.ManageBackups => "Reports and maintenance",
            _ => "Weighment operations",
        };
    }

    public Permission Permission { get; }

    public string Label { get; }

    public string Group { get; }

    [ObservableProperty] private bool _isChecked;
}

/// <summary>Roles page: edit what each built-in role may do and manage the client's own roles.</summary>
public sealed partial class RolesPageViewModel : ViewModelBase
{
    public RolesPageViewModel(IServiceScopeFactory scopes)
        : base(scopes)
    {
        foreach (var permission in RoleManagementService.AssignablePermissions)
        {
            Permissions.Add(new PermissionChoice(permission));
        }

        Tiers = [UserRole.Operator, UserRole.Supervisor];
    }

    public ObservableCollection<RoleInfo> Roles { get; } = [];

    public ObservableCollection<PermissionChoice> Permissions { get; } = [];

    public IReadOnlyList<UserRole> Tiers { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRename), nameof(CanDelete), nameof(CanReset), nameof(Heading))]
    private RoleInfo? _selected;

    [ObservableProperty] private bool _isNew;
    [ObservableProperty] private string _roleName = string.Empty;
    [ObservableProperty] private UserRole _tier = UserRole.Operator;
    [ObservableProperty] private string? _lastResult;

    public bool CanRename => IsNew || Selected?.IsCustom == true;

    public bool CanDelete => !IsNew && Selected?.IsCustom == true;

    public bool CanReset => !IsNew && Selected is { IsCustom: false, HasOverride: true };

    public string Heading => IsNew ? "New role" : Selected is null ? "Role" : $"{Selected.Name} ({Selected.UserCount} user(s))";

    public async Task LoadAsync()
    {
        IReadOnlyList<RoleInfo> roles = [];
        if (!await RunAsync<RoleManagementService>(async s => roles = await s.ListAsync().ConfigureAwait(true)).ConfigureAwait(true))
        {
            return;
        }

        var keepName = Selected?.Name;
        Roles.Clear();
        foreach (var role in roles)
        {
            Roles.Add(role);
        }

        Selected = Roles.FirstOrDefault(r => r.Name == keepName) ?? Roles.FirstOrDefault();
    }

    partial void OnSelectedChanged(RoleInfo? value)
    {
        if (value is null)
        {
            return;
        }

        IsNew = false;
        RoleName = value.Name;
        Tier = value.Tier;
        foreach (var p in Permissions)
        {
            p.IsChecked = value.Permissions.Contains(p.Permission);
        }

        OnPropertyChanged(nameof(CanRename));
        OnPropertyChanged(nameof(CanDelete));
        OnPropertyChanged(nameof(CanReset));
        OnPropertyChanged(nameof(Heading));
    }

    [RelayCommand]
    private void NewRole()
    {
        Selected = null;
        IsNew = true;
        RoleName = string.Empty;
        Tier = UserRole.Operator;
        LastResult = null;
        ErrorMessage = null;
        foreach (var p in Permissions)
        {
            p.IsChecked = DefaultRolePermissions.For(UserRole.Operator).Contains(p.Permission);
        }

        OnPropertyChanged(nameof(CanRename));
        OnPropertyChanged(nameof(CanDelete));
        OnPropertyChanged(nameof(CanReset));
        OnPropertyChanged(nameof(Heading));
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        LastResult = null;
        var granted = Permissions.Where(p => p.IsChecked).Select(p => p.Permission).ToList();
        string name;
        if (IsNew || Selected is { IsCustom: true })
        {
            var id = IsNew ? null : Selected?.CustomRoleId;
            Guid? savedId = null;
            if (!await RunAsync<RoleManagementService>(async s => savedId = await s.SaveCustomAsync(id, RoleName, Tier, granted).ConfigureAwait(true)).ConfigureAwait(true))
            {
                return;
            }

            name = RoleName.Trim();
        }
        else if (Selected is { } builtIn)
        {
            if (!await RunAsync<RoleManagementService>(s => s.SaveBuiltInAsync(builtIn.Tier, granted)).ConfigureAwait(true))
            {
                return;
            }

            name = builtIn.Name;
        }
        else
        {
            ErrorMessage = "Select a role.";
            return;
        }

        IsNew = false;
        Selected = null;
        RoleName = name;
        await LoadAsync().ConfigureAwait(true);
        Selected = Roles.FirstOrDefault(r => r.Name == name);
        LastResult = $"{name} saved. People who are signed in get the new permissions the next time they sign in.";
    }

    [RelayCommand]
    private async Task ResetDefaultsAsync()
    {
        if (Selected is not { IsCustom: false } builtIn)
        {
            return;
        }

        if (await RunAsync<RoleManagementService>(s => s.SaveBuiltInAsync(builtIn.Tier, null)).ConfigureAwait(true))
        {
            await LoadAsync().ConfigureAwait(true);
            LastResult = $"{builtIn.Name} restored to its default permissions.";
        }
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (Selected is not { IsCustom: true, CustomRoleId: { } id } role)
        {
            return;
        }

        if (await RunAsync<RoleManagementService>(s => s.DeleteCustomAsync(id)).ConfigureAwait(true))
        {
            Selected = null;
            await LoadAsync().ConfigureAwait(true);
            LastResult = $"{role.Name} deleted.";
        }
    }
}
