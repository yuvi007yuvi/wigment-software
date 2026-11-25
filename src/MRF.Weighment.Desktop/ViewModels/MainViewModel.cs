using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Desktop.Services;
using MRF.Weighment.Domain.Security;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>Shell view model. Sync and backup status are placeholders until Phases 7 and 9.</summary>
public sealed partial class MainViewModel : ViewModelBase
{
    private readonly SessionState _session;
    private readonly SiteContextLoader _siteLoader;

    public MainViewModel(
        IOptions<ApplicationOptions> options,
        SessionState session,
        SiteContextLoader siteLoader,
        WeighmentViewModel weighment,
        TransactionsViewModel transactions,
        MastersViewModel masters,
        HardwareSettingsViewModel hardware,
        IServiceScopeFactory scopes)
        : base(scopes)
    {
        ArgumentNullException.ThrowIfNull(options);
        Title = options.Value.DisplayName;
        _session = session;
        _siteLoader = siteLoader;
        Weighment = weighment;
        Transactions = transactions;
        Masters = masters;
        Hardware = hardware;
        Masters.MastersChanged += async (_, _) => await ReloadWeighmentAsync().ConfigureAwait(true);
        Hardware.Saved += async (_, _) => await LoadAsync().ConfigureAwait(true);
        _session.Changed += (_, _) => RefreshUser();
        RefreshUser();
    }

    public event EventHandler? SignedOut;

    public string Title { get; }

    public WeighmentViewModel Weighment { get; }

    public TransactionsViewModel Transactions { get; }

    public MastersViewModel Masters { get; }

    public HardwareSettingsViewModel Hardware { get; }

    [ObservableProperty] private bool _canConfigureHardware;

    [ObservableProperty] private string _userStatus = string.Empty;
    [ObservableProperty] private string _registrationStatus = string.Empty;
    [ObservableProperty] private string _syncStatus = "Cloud sync: not configured";
    [ObservableProperty] private string _backupStatus = "Last backup: never";
    [ObservableProperty] private bool _canWeigh;
    [ObservableProperty] private bool _canViewTransactions;
    [ObservableProperty] private bool _canManageMasters;

    private SiteContext? _site;

    /// <summary>Loads site settings and every screen for the signed-in user. Call after each sign-in.</summary>
    public async Task LoadAsync()
    {
        ErrorMessage = null;
        try
        {
            _site = await _siteLoader.LoadAsync().ConfigureAwait(true);
        }
        catch (InvalidOperationException ex)
        {
            ErrorMessage = ex.Message;
            return;
        }

        RegistrationStatus = $"Site: {_site.Site.Code} – {_site.Site.Name}";
        RefreshUser();

        if (CanWeigh)
        {
            await Weighment.LoadAsync(_site).ConfigureAwait(true);
        }

        if (CanViewTransactions)
        {
            await Transactions.LoadAsync(_site).ConfigureAwait(true);
        }

        if (CanManageMasters)
        {
            await Masters.LoadAsync().ConfigureAwait(true);
        }

        if (CanConfigureHardware)
        {
            Hardware.Load(_site);
        }
    }

    [RelayCommand]
    private async Task SignOutAsync()
    {
        if (await RunAsync<AuthenticationService>(a => a.SignOutAsync()).ConfigureAwait(true))
        {
            SignedOut?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task ReloadWeighmentAsync()
    {
        if (_site is not null && CanWeigh)
        {
            await Weighment.LoadAsync(_site).ConfigureAwait(true);
        }
    }

    private void RefreshUser()
    {
        var signedIn = _session.IsSignedIn;
        UserStatus = signedIn ? $"{_session.User.DisplayName} ({_session.User.Role})" : "Not signed in";
        var permissions = signedIn ? _session.Permissions : new HashSet<Permission>();
        CanWeigh = permissions.Contains(Permission.CreateWeighment);
        CanViewTransactions = permissions.Contains(Permission.ViewOwnTransactions) || permissions.Contains(Permission.ViewSiteTransactions);
        CanManageMasters = permissions.Contains(Permission.ManageMasters);
        CanConfigureHardware = permissions.Contains(Permission.ConfigureHardware);
        if (!_session.IsProvisioned)
        {
            RegistrationStatus = "Installation not set up";
        }
    }
}
