using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Security;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>Shell view model. Sync and backup status are placeholders until Phases 7 and 9.</summary>
public sealed partial class MainViewModel : ViewModelBase
{
    private readonly SessionState _session;

    public MainViewModel(IOptions<ApplicationOptions> options, SessionState session, IServiceScopeFactory scopes)
        : base(scopes)
    {
        ArgumentNullException.ThrowIfNull(options);
        Title = options.Value.DisplayName;
        _session = session;
        _session.Changed += (_, _) => Refresh();
        Refresh();
    }

    public event EventHandler? SignedOut;

    public string Title { get; }

    [ObservableProperty]
    private string _userStatus = string.Empty;

    [ObservableProperty]
    private string _registrationStatus = string.Empty;

    [ObservableProperty]
    private string _syncStatus = "Cloud sync: not configured";

    [ObservableProperty]
    private string _backupStatus = "Last backup: never";

    [RelayCommand]
    private async Task SignOutAsync()
    {
        if (await RunAsync<AuthenticationService>(a => a.SignOutAsync()).ConfigureAwait(true))
        {
            SignedOut?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task LoadSiteAsync()
    {
        if (!_session.IsProvisioned)
        {
            return;
        }

        await RunAsync<ISiteRepository>(async sites =>
        {
            var site = await sites.FindAsync(_session.ClientId, _session.SiteId, default).ConfigureAwait(true);
            RegistrationStatus = site is null ? "Site: unknown" : $"Site: {site.Code} – {site.Name}";
        }).ConfigureAwait(true);
    }

    private void Refresh()
    {
        UserStatus = _session.IsSignedIn ? $"{_session.User.DisplayName} ({_session.User.Role})" : "Not signed in";
        if (!_session.IsProvisioned)
        {
            RegistrationStatus = "Installation not set up";
        }
    }
}
