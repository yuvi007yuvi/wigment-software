using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Security;
using MRF.Weighment.CloudSync;
using MRF.Weighment.Desktop.Services;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>
/// Settings → Cloud sync: the installation's cloud account (entered once per PC by the Super
/// Admin), a connection test, and the sync state. Shows the ids the Super Admin needs to
/// register this installation in Supabase (app_metadata).
/// </summary>
public sealed partial class CloudSyncViewModel : ViewModelBase
{
    private readonly SyncEngine _engine;
    private readonly ICloudCredentialStore _store;
    private readonly SessionState _session;

    public CloudSyncViewModel(IServiceScopeFactory scopes, SyncEngine engine, ICloudCredentialStore store, SessionState session)
        : base(scopes)
    {
        _engine = engine;
        _store = store;
        _session = session;
        _engine.Changed += (_, snapshot) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Apply(snapshot));
        Apply(_engine.Current);
    }

    [ObservableProperty] private string _clientId = string.Empty;
    [ObservableProperty] private string _siteId = string.Empty;
    [ObservableProperty] private string _installationId = string.Empty;
    [ObservableProperty] private string _projectUrl = string.Empty;
    [ObservableProperty] private string _anonKey = string.Empty;
    [ObservableProperty] private string _email = string.Empty;

    /// <summary>One-time code from the Super Admin; registers this PC's ids automatically. Not needed once registered.</summary>
    [ObservableProperty] private string _registrationCode = string.Empty;
    [ObservableProperty] private bool _hasSavedPassword;

    /// <summary>The single activation code from the Super Admin web console: replaces all the manual fields below.</summary>
    [ObservableProperty] private string _activationCodeText = string.Empty;
    [ObservableProperty] private string? _lastResult;

    /// <summary>Short status for the status bar, WSMS style.</summary>
    [ObservableProperty] private string _statusText = Localizer.Instance["CloudNotConfigured"];
    [ObservableProperty] private CloudState _state;
    [ObservableProperty] private string _detailText = string.Empty;

    public void Load()
    {
        ClientId = _session.ClientId.ToString();
        SiteId = _session.SiteId.ToString();
        InstallationId = _session.InstallationId.ToString();
        var saved = _store.Load();
        ProjectUrl = saved?.ProjectUrl.ToString() ?? string.Empty;
        AnonKey = saved?.AnonKey ?? string.Empty;
        Email = saved?.Email ?? string.Empty;
        HasSavedPassword = saved is not null;
    }

    /// <summary>Connects with one pasted activation code: no URL, key, login or registration code to type.</summary>
    [RelayCommand]
    private async Task ConnectAsync()
    {
        ErrorMessage = null;
        LastResult = null;
        if (!ActivationCode.TryParse(ActivationCodeText, out var code, out var problem))
        {
            ErrorMessage = problem;
            return;
        }

        IsBusy = true;
        try
        {
            var error = await _engine.ActivateAsync(code, _session.ClientId, _session.SiteId, _session.InstallationId).ConfigureAwait(true);
            if (error is not null)
            {
                ErrorMessage = error;
                return;
            }

            ActivationCodeText = string.Empty;
            Load();
            LastResult = "Connected. This PC is registered and sync has started.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Tests the entered settings and saves them only if the cloud accepts them.</summary>
    public async Task SaveAndTestAsync(string password)
    {
        ErrorMessage = null;
        LastResult = null;
        if (string.IsNullOrEmpty(password) && _store.Load() is { } existing)
        {
            password = existing.Password; // keep the saved password when the box is left empty
        }

        if (!Uri.TryCreate(ProjectUrl.Trim(), UriKind.Absolute, out var url))
        {
            ErrorMessage = "Enter the Supabase project URL, e.g. https://abcd.supabase.co";
            return;
        }

        var settings = new CloudSettings(url, AnonKey.Trim(), Email.Trim(), password);
        IsBusy = true;
        try
        {
            var enrollment = string.IsNullOrWhiteSpace(RegistrationCode)
                ? null
                : new Enrollment(RegistrationCode.Trim(), _session.ClientId, _session.SiteId, _session.InstallationId);
            var error = await _engine.TestAsync(settings, enrollment).ConfigureAwait(true);
            if (error is not null)
            {
                ErrorMessage = error;
                return;
            }

            _store.Save(settings);
            _engine.ResetClient();
            HasSavedPassword = true;
            LastResult = enrollment is null
                ? "Connected. Settings saved; sync starts now."
                : "Registered and connected. Settings saved; sync starts now.";
            RegistrationCode = string.Empty;
            _engine.RequestSync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void SyncNow() => _engine.RequestSync();

    [RelayCommand]
    private void Disconnect()
    {
        if (MessageBox.Show(
                "Remove the cloud account from this PC? Local work continues; changes stay queued until a cloud account is entered again.",
                "Cloud sync",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Question) != MessageBoxResult.OK)
        {
            return;
        }

        _store.Clear();
        _engine.ResetClient();
        HasSavedPassword = false;
        LastResult = "Cloud account removed from this PC.";
        _engine.RequestSync();
    }

    private void Apply(SyncSnapshot snapshot)
    {
        State = snapshot.State;
        var synced = snapshot.LastSuccessUtc?.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture);
        StatusText = snapshot.State switch
        {
            CloudState.Online when snapshot.Pending == 0 => $"Cloud Online (Synced {synced})",
            CloudState.Online => $"Cloud Online ({snapshot.Pending} pending)",
            CloudState.Offline => $"Cloud Offline ({snapshot.Pending} pending)",
            CloudState.NotAuthorized => $"Cloud sign-in refused ({snapshot.Pending} pending)",
            _ => Localizer.Instance["CloudNotConfigured"],
        };
        if (snapshot.Conflicts > 0)
        {
            StatusText += $" · {snapshot.Conflicts} conflict(s)";
        }

        DetailText = string.Join(
            Environment.NewLine,
            new[]
            {
                $"State: {snapshot.State}",
                $"Waiting to upload: {snapshot.Pending}",
                $"Conflicts kept for review: {snapshot.Conflicts}",
                $"Last successful sync: {(snapshot.LastSuccessUtc is { } at ? at.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "never")}",
                snapshot.LastError is null ? string.Empty : $"Last error: {snapshot.LastError}",
            }.Where(l => l.Length > 0));
    }
}
