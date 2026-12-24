using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Desktop.Services;
using MRF.Weighment.Domain.Security;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>
/// One entry in the sidebar. <see cref="Key"/> is the localization key (and stays stable for
/// automation); <see cref="Title"/> is the text in the current UI language. <see cref="Glyph"/> is a
/// Segoe MDL2 Assets character.
/// </summary>
public sealed class NavItem : ObservableObject
{
    public NavItem(string key, string glyph, object page, Func<Task>? onOpen = null, string? customTitle = null)
    {
        Key = key;
        _customTitle = customTitle;
        Glyph = glyph;
        Page = page;
        OnOpen = onOpen;
        Localizer.Instance.PropertyChanged += (_, _) => OnPropertyChanged(nameof(Title));
    }

    public string Key { get; }

    private readonly string? _customTitle;

    /// <summary>Client-specific name from configuration (e.g. "Customer Master"), else the translated default.</summary>
    public string Title => string.IsNullOrWhiteSpace(_customTitle) ? Localizer.Instance[Key] : _customTitle;

    public string Glyph { get; }

    public object Page { get; }

    public Func<Task>? OnOpen { get; }
}

/// <summary>
/// WeighT360Pro-style shell: sidebar navigation filtered by the user's permissions, breadcrumb
/// header with the signed-in user, and a status bar with cloud-sync and weighbridge state.
/// </summary>
public sealed partial class MainViewModel : ViewModelBase
{
    private readonly SessionState _session;
    private readonly SiteContextLoader _siteLoader;
    private SiteContext? _site;

    public MainViewModel(
        IOptions<ApplicationOptions> options,
        SessionState session,
        SiteContextLoader siteLoader,
        WeighmentViewModel weighment,
        TransactionsViewModel transactions,
        ReportsViewModel reports,
        TripSummaryViewModel tripSummary,
        MastersViewModel masters,
        FleetPagesViewModel fleet,
        DataImportViewModel dataImport,
        UsersPageViewModel users,
        IndicatorAutoFinder autoFinder,
        RolesPageViewModel roles,
        HardwareSettingsViewModel hardware,
        WeighingSettingsViewModel weighingSettings,
        DiagnosticsViewModel diagnostics,
        CloudSyncViewModel cloud,
        AppUpdateViewModel updates,
        IServiceScopeFactory scopes)
        : base(scopes)
    {
        Cloud = cloud;
        Updates = updates;
        Diagnostics = diagnostics;
        Diagnostics.Saved += async (_, _) => await LoadAsync().ConfigureAwait(true);
        WeighingSettings = weighingSettings;
        WeighingSettings.Saved += async (_, _) => await LoadAsync().ConfigureAwait(true);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(fleet);
        ProductName = options.Value.DisplayName;
        _session = session;
        _siteLoader = siteLoader;
        Weighment = weighment;
        Weighment.RulesChanged += async (_, _) => await LoadAsync().ConfigureAwait(true);
        Transactions = transactions;
        Reports = reports;
        TripSummary = tripSummary;
        Masters = masters;
        Fleet = fleet;
        DataImport = dataImport;
        UsersPage = users;
        AutoFinder = autoFinder;
        AutoFinder.StatusChanged += (_, text) => ShowAutoFindStatus(text);
        AutoFinder.Found += (_, _) => _ = System.Windows.Application.Current?.Dispatcher.InvokeAsync(LoadAsync);
        RolesPage = roles;
        DataImport.Changed += async (_, _) =>
        {
            await Masters.LoadAsync().ConfigureAwait(true);
            await ReloadWeighmentAsync().ConfigureAwait(true);
        };
        Hardware = hardware;
        Live = weighment.Live;

        Masters.MastersChanged += async (_, _) => await ReloadWeighmentAsync().ConfigureAwait(true);
        Fleet.Changed += async (_, _) => await ReloadWeighmentAsync().ConfigureAwait(true);
        Hardware.Saved += async (_, _) => await LoadAsync().ConfigureAwait(true);
        _session.Changed += (_, _) => RefreshUser();
        RefreshUser();
    }

    public event EventHandler? SignedOut;

    public string ProductName { get; }

    public string Title => ProductName;

    public WeighmentViewModel Weighment { get; }

    public TransactionsViewModel Transactions { get; }

    public ReportsViewModel Reports { get; }

    public TripSummaryViewModel TripSummary { get; }

    public MastersViewModel Masters { get; }

    public FleetPagesViewModel Fleet { get; }

    public DataImportViewModel DataImport { get; }

    public UsersPageViewModel UsersPage { get; }

    public IndicatorAutoFinder AutoFinder { get; }

    public RolesPageViewModel RolesPage { get; }

    public HardwareSettingsViewModel Hardware { get; }

    public WeighingSettingsViewModel WeighingSettings { get; }

    public DiagnosticsViewModel Diagnostics { get; }

    public CloudSyncViewModel Cloud { get; }

    public AppUpdateViewModel Updates { get; }

    public LiveWeightViewModel Live { get; }

    public ObservableCollection<NavItem> NavItems { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentPage), nameof(Breadcrumb))]
    private NavItem? _selectedNav;

    public object? CurrentPage => SelectedNav?.Page;

    public string Breadcrumb => (SelectedNav?.Title ?? "Overview").ToUpper(CultureInfo.CurrentCulture);

    [ObservableProperty] private string _userName = string.Empty;
    [ObservableProperty] private string _userRole = string.Empty;
    [ObservableProperty] private string _userInitial = "?";
    [ObservableProperty] private string _clientBadge = string.Empty;
    [ObservableProperty] private string _licenceBadge = string.Empty;
    [ObservableProperty] private string _siteName = string.Empty;
    [ObservableProperty] private bool _isSidebarCollapsed;

    // Kept for compatibility with earlier smoke tests and the status text.
    public string UserStatus => $"{UserName} ({UserRole})";

    public string RegistrationStatus => $"Site: {SiteName}";

    partial void OnSelectedNavChanged(NavItem? oldValue, NavItem? newValue)
    {
        if (oldValue?.Page == Diagnostics && newValue?.Page != Diagnostics)
        {
            Diagnostics.Close();
        }

        if (newValue?.OnOpen is { } open)
        {
            _ = open();
        }
    }

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    private bool _languageChosenByUser;

    /// <summary>WSMS-style language button: switches English ↔ Hindi for this session.</summary>
    [RelayCommand]
    private void ToggleLanguage()
    {
        _languageChosenByUser = true;
        Localizer.Instance.Language = Localizer.Instance.Language == UiLanguage.English ? UiLanguage.Hindi : UiLanguage.English;
        OnPropertyChanged(nameof(Breadcrumb));
    }

    /// <summary>Loads site settings, builds the navigation for this user and loads each page. Call after every sign-in.</summary>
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

        if (!_languageChosenByUser)
        {
            Localizer.Instance.Language = Localizer.FromCode(_site.Configuration.General.Language);
        }

        SiteName = $"{_site.Site.Code} – {_site.Site.Name}";
        ClientBadge = _site.Client.Name.ToUpperInvariant();
        LicenceBadge = _site.Client.License.ValidUntil is { } until
            ? FormatLicence(until, _site.Site.LocalDate(DateTimeOffset.UtcNow))
            : "Licence: no expiry";
        OnPropertyChanged(nameof(RegistrationStatus));
        RefreshUser();
        BuildNavigation();

        var p = _session.Permissions;
        if (p.Contains(Permission.CreateWeighment))
        {
            await Weighment.LoadAsync(_site).ConfigureAwait(true);
        }
        else
        {
            await Live.StartAsync(_site.Configuration.Hardware, _site.Format).ConfigureAwait(true);
        }

        if (p.Contains(Permission.ViewOwnTransactions) || p.Contains(Permission.ViewSiteTransactions))
        {
            await Transactions.LoadAsync(_site).ConfigureAwait(true);
        }

        if (p.Contains(Permission.ViewReports))
        {
            await Reports.LoadAsync(_site).ConfigureAwait(true);
            TripSummary.Load(_site);
        }

        if (p.Contains(Permission.ManageMasters))
        {
            await Masters.LoadAsync().ConfigureAwait(true);
        }

        if (p.Contains(Permission.ConfigureHardware))
        {
            Hardware.Load(_site);
            Diagnostics.Load(_site);
            AutoFinder.Start(_site);
        }

        if (p.Contains(Permission.ManageClientSettings))
        {
            WeighingSettings.Load(_site);
            Cloud.Load();
        }

        // Keep the user on the same page after a settings reload.
        var keep = SelectedNav?.Key;
        SelectedNav = NavItems.FirstOrDefault(n => n.Key == keep) ?? NavItems.FirstOrDefault();
    }

    [RelayCommand]
    private async Task SignOutAsync()
    {
        if (await RunAsync<AuthenticationService>(a => a.SignOutAsync()).ConfigureAwait(true))
        {
            SignedOut?.Invoke(this, EventArgs.Empty);
        }
    }

    private void BuildNavigation()
    {
        var p = _session.Permissions;
        NavItems.Clear();

        if (p.Contains(Permission.CreateWeighment))
        {
            NavItems.Add(new NavItem("Weighment", "", Weighment));
        }

        if (p.Contains(Permission.ManageMasters))
        {
            NavItems.Add(new NavItem("Vehicles", "", Fleet.Vehicles, Fleet.Vehicles.LoadAsync));
            NavItems.Add(new NavItem("VehicleTypes", "", Fleet.VehicleTypes, Fleet.VehicleTypes.LoadAsync));
            NavItems.Add(new NavItem("Materials", "", Masters, Masters.LoadAsync));
            NavItems.Add(new NavItem("Sources", "", Fleet.Sources, Fleet.Sources.LoadAsync, _site?.Configuration.Weighment.SourceMenuLabel));
            NavItems.Add(new NavItem("Destinations", "", Fleet.Destinations, Fleet.Destinations.LoadAsync));
        }

        if (p.Contains(Permission.ViewOwnTransactions) || p.Contains(Permission.ViewSiteTransactions))
        {
            NavItems.Add(new NavItem("SlipHistory", "", Transactions, () => Transactions.SearchCommand.ExecuteAsync(null)));
        }

        if (p.Contains(Permission.ViewReports))
        {
            NavItems.Add(new NavItem("TripSummary", "\uE9D2", TripSummary, TripSummary.OpenAsync));
            NavItems.Add(new NavItem("Reports", "\uE8A5", Reports, Reports.OpenAsync));
        }

        DataImport.SlipReplace.IsAllowed = p.Contains(Permission.ManageClientSettings);
        if (p.Contains(Permission.ManageMasters))
        {
            NavItems.Add(new NavItem("ProjectData", "", DataImport));
        }

        if (p.Contains(Permission.ManageUsers))
        {
            NavItems.Add(new NavItem("Users", "", UsersPage, UsersPage.LoadAsync));
        }

        if (p.Contains(Permission.ManageClientSettings))
        {
            NavItems.Add(new NavItem("Settings", "", WeighingSettings));
            NavItems.Add(new NavItem("Roles", "", RolesPage, RolesPage.LoadAsync));
            NavItems.Add(new NavItem("CloudSync", "", Cloud));
        }

        if (p.Contains(Permission.ConfigureHardware))
        {
            NavItems.Add(new NavItem("Hardware", "", Hardware));
            NavItems.Add(new NavItem("Diagnostics", "", Diagnostics, Diagnostics.OpenAsync));
        }
    }

    private void ShowAutoFindStatus(string? text)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        dispatcher?.BeginInvoke(new Action(() => Live.AutoFindText = text ?? string.Empty));
    }

    private async Task ReloadWeighmentAsync()
    {
        if (_site is not null && _session.IsSignedIn && _session.Permissions.Contains(Permission.CreateWeighment))
        {
            await Weighment.LoadAsync(_site).ConfigureAwait(true);
        }
    }

    private void RefreshUser()
    {
        if (!_session.IsSignedIn)
        {
            UserName = "Not signed in";
            UserRole = string.Empty;
            UserInitial = "?";
            return;
        }

        UserName = _session.User.DisplayName;
        UserRole = (_session.User.RoleName ?? _session.User.Role.ToString()).ToUpperInvariant();
        UserInitial = UserName.Length > 0 ? UserName[..1].ToUpper(CultureInfo.CurrentCulture) : "?";
        OnPropertyChanged(nameof(UserStatus));
    }

    private static string FormatLicence(DateOnly until, DateOnly today)
    {
        var days = until.DayNumber - today.DayNumber;
        return days < 0 ? "Licence expired" : days == 0 ? "Licence ends today" : $"{days} days left";
    }
}
