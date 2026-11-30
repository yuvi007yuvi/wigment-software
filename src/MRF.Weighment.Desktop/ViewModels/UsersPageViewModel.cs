using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Application.Tenancy;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>A site the user can be restricted to; ticking none means every site of the client.</summary>
public sealed partial class SiteChoice : ObservableObject
{
    public SiteChoice(Guid id, string label)
    {
        Id = id;
        Label = label;
    }

    public Guid Id { get; }

    public string Label { get; }

    [ObservableProperty] private bool _isSelected;
}

public sealed record UserRow(UserSummary User, string RoleName, string SitesText, string Status)
{
    public string Username => User.Username;

    public string DisplayName => User.DisplayName;
}

/// <summary>Users page: create operators and supervisors, give them a role and site access, deactivate them, reset passwords.</summary>
public sealed partial class UsersPageViewModel : ViewModelBase
{
    public UsersPageViewModel(IServiceScopeFactory scopes)
        : base(scopes)
    {
    }

    public ObservableCollection<UserRow> Items { get; } = [];

    public ObservableCollection<RoleInfo> Roles { get; } = [];

    public ObservableCollection<SiteChoice> Sites { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditing), nameof(ActiveButtonText))]
    private UserRow? _selected;

    [ObservableProperty] private string _username = string.Empty;
    [ObservableProperty] private string _displayName = string.Empty;
    [ObservableProperty] private RoleInfo? _selectedRole;
    [ObservableProperty] private string _password = string.Empty;
    [ObservableProperty] private string? _lastResult;

    public bool IsEditing => Selected is not null;

    public string ActiveButtonText => Selected?.User.IsActive == false ? "Activate" : "Deactivate";

    public async Task LoadAsync()
    {
        IReadOnlyList<UserSummary> users = [];
        IReadOnlyList<RoleInfo> roles = [];
        IReadOnlyList<SiteSummary> sites = [];
        var ok = await RunAsync<IServiceProvider>(async sp =>
        {
            users = await sp.GetRequiredService<UserManagementService>().ListAsync().ConfigureAwait(true);
            roles = await sp.GetRequiredService<RoleManagementService>().ListAsync().ConfigureAwait(true);
            sites = await sp.GetRequiredService<SiteManagementService>().ListAsync().ConfigureAwait(true);
        }).ConfigureAwait(true);
        if (!ok)
        {
            return;
        }

        var selectedId = Selected?.User.Id;
        Replace(Roles, roles);
        Replace(Sites, sites.Where(s => s.IsActive).Select(s => new SiteChoice(s.Id, $"{s.Code} – {s.Name}")));
        var siteNames = sites.ToDictionary(s => s.Id, s => s.Code);
        Replace(Items, users.Select(u => new UserRow(
            u,
            RoleName(u),
            u.SiteIds.Count == 0 ? "All sites" : string.Join(", ", u.SiteIds.Select(id => siteNames.GetValueOrDefault(id, "?"))),
            u.IsActive ? "Active" : "Inactive")));
        Selected = Items.FirstOrDefault(i => i.User.Id == selectedId);
        SelectedRole ??= Roles.FirstOrDefault(r => !r.IsCustom && r.Tier == Domain.Security.UserRole.Operator);
    }

    private string RoleName(UserSummary u) =>
        Roles.FirstOrDefault(r => r.CustomRoleId == u.CustomRoleId && (r.IsCustom || r.Tier == u.Role))?.Name ?? u.Role.ToString();

    partial void OnSelectedChanged(UserRow? value)
    {
        Username = value?.User.Username ?? string.Empty;
        DisplayName = value?.User.DisplayName ?? string.Empty;
        Password = string.Empty;
        if (value is not null)
        {
            SelectedRole = Roles.FirstOrDefault(r => r.CustomRoleId == value.User.CustomRoleId && (r.IsCustom || r.Tier == value.User.Role));
        }

        foreach (var site in Sites)
        {
            site.IsSelected = value?.User.SiteIds.Contains(site.Id) == true;
        }
    }

    [RelayCommand]
    private void New()
    {
        Selected = null;
        LastResult = null;
        ErrorMessage = null;
        Username = DisplayName = string.Empty;
        Password = SetupViewModel.GeneratePassword();
        SelectedRole = Roles.FirstOrDefault(r => !r.IsCustom && r.Tier == Domain.Security.UserRole.Operator);
        foreach (var site in Sites)
        {
            site.IsSelected = false;
        }
    }

    [RelayCommand]
    private void GeneratePassword() => Password = SetupViewModel.GeneratePassword();

    [RelayCommand]
    private async Task SaveAsync()
    {
        LastResult = null;
        if (SelectedRole is not { } role)
        {
            ErrorMessage = "Select a role.";
            return;
        }

        var sites = Sites.Where(s => s.IsSelected).Select(s => s.Id).ToList();
        var selected = Selected?.User;
        UserSummary? saved = null;
        var ok = selected is null
            ? await RunAsync<UserManagementService>(async s => saved = await s.CreateAsync(new CreateUserCommand(Username, DisplayName, role.Tier, sites, Password, role.CustomRoleId)).ConfigureAwait(true)).ConfigureAwait(true)
            : await RunAsync<UserManagementService>(async s => saved = await s.UpdateAsync(new UpdateUserCommand(selected.Id, selected.Revision, DisplayName, role.Tier, sites, role.CustomRoleId)).ConfigureAwait(true)).ConfigureAwait(true);
        if (ok && saved is not null)
        {
            var temp = selected is null ? $" Temporary password: {Password} (they must change it at first sign-in)." : string.Empty;
            await LoadAsync().ConfigureAwait(true);
            Selected = Items.FirstOrDefault(i => i.User.Id == saved.Id);
            LastResult = $"User {saved.Username} saved.{temp}";
        }
    }

    [RelayCommand]
    private async Task ToggleActiveAsync()
    {
        if (Selected?.User is not { } user)
        {
            ErrorMessage = "Select a user.";
            return;
        }

        if (await RunAsync<UserManagementService>(s => s.SetActiveAsync(user.Id, user.Revision, !user.IsActive, "Changed from the Users page")).ConfigureAwait(true))
        {
            await LoadAsync().ConfigureAwait(true);
            LastResult = user.IsActive ? $"{user.Username} deactivated." : $"{user.Username} activated.";
        }
    }

    [RelayCommand]
    private async Task ResetPasswordAsync()
    {
        if (Selected?.User is not { } user)
        {
            ErrorMessage = "Select a user.";
            return;
        }

        var password = string.IsNullOrWhiteSpace(Password) ? SetupViewModel.GeneratePassword() : Password;
        if (await RunAsync<UserManagementService>(s => s.ResetPasswordAsync(user.Id, user.Revision, password)).ConfigureAwait(true))
        {
            await LoadAsync().ConfigureAwait(true);
            Password = password;
            LastResult = string.Create(CultureInfo.CurrentCulture, $"Temporary password for {user.Username}: {password} (they must change it at next sign-in).");
        }
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }
}
