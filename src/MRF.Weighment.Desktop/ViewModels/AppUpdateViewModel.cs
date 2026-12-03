using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Options;
using Velopack;
using Serilog;
using Velopack.Sources;

namespace MRF.Weighment.Desktop.ViewModels;

public sealed class UpdateOptions
{
    public const string SectionName = "Updates";

    public bool Enabled { get; set; } = true;

    /// <summary>GitHub repository whose Releases hold the Velopack packages.</summary>
    public string GitHubRepository { get; set; } = string.Empty;

    public int CheckIntervalHours { get; set; } = 6;
}

/// <summary>
/// Automatic updates from GitHub Releases (Velopack). New versions download in the background.
/// Nothing restarts on its own: the operator chooses "Restart to update", or the update is
/// installed silently the next time the app is closed. Does nothing in a copy that was not
/// installed with Setup.exe (e.g. running from source or from an unzipped folder).
/// </summary>
public sealed partial class AppUpdateViewModel : ObservableObject
{
    private readonly UpdateOptions _options;
    private readonly UpdateManager? _manager;
    private DispatcherTimer? _timer;
    private UpdateInfo? _downloaded;
    private bool _applying;
    private bool _checking;

    public AppUpdateViewModel(IOptions<UpdateOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        CurrentVersion = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

        if (!_options.Enabled || string.IsNullOrWhiteSpace(_options.GitHubRepository))
        {
            return;
        }

        try
        {
            var manager = new UpdateManager(new GithubSource(_options.GitHubRepository, accessToken: null, prerelease: false));
            if (manager.IsInstalled)
            {
                _manager = manager;
                CurrentVersion = manager.CurrentVersion?.ToString() ?? CurrentVersion;
            }
        }
#pragma warning disable CA1031 // Updates are optional: never stop the app from starting.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.Warning(ex, "Automatic updates are unavailable");
        }
    }

    public string CurrentVersion { get; }

    public string VersionText => "v" + CurrentVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpdateReady))]
    private string? _readyVersion;

    public bool IsUpdateReady => ReadyVersion is not null;

    /// <summary>Checks now and then every few hours while the app is open.</summary>
    public void Start()
    {
        if (_manager is null || _timer is not null)
        {
            return;
        }

        _ = CheckAsync();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromHours(Math.Max(1, _options.CheckIntervalHours)) };
        _timer.Tick += async (_, _) => await CheckAsync().ConfigureAwait(true);
        _timer.Start();
    }

    [RelayCommand]
    private Task CheckNowAsync() => CheckAsync();

    private async Task CheckAsync()
    {
        if (_manager is null || _downloaded is not null || _checking)
        {
            return;
        }

        _checking = true;
        try
        {
            var info = await _manager.CheckForUpdatesAsync().ConfigureAwait(true);
            if (info is null)
            {
                return;
            }

            await _manager.DownloadUpdatesAsync(info).ConfigureAwait(true);
            _downloaded = info;
            var version = info.TargetFullRelease.Version.ToString();
            ReadyVersion = version;
            Log.Information("Update {Version} downloaded; it installs on restart", version);
        }
#pragma warning disable CA1031 // Offline or GitHub unreachable: try again at the next check.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.Warning(ex, "Update check failed");
        }
        finally
        {
            _checking = false;
        }
    }

    [RelayCommand]
    private void RestartToUpdate()
    {
        if (_manager is null || _downloaded is null || _applying)
        {
            return;
        }

        var answer = MessageBox.Show(
            $"Install version {ReadyVersion} now?\n\nFinish any weighment in progress first. The app closes, updates and opens again in a few seconds. Your data is kept.",
            "Update ready",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        // The updater waits for this process to exit, so the normal shutdown still runs:
        // the indicator port is closed and the database is flushed before files are replaced.
        _applying = true;
        _manager.WaitExitThenApplyUpdates(_downloaded.TargetFullRelease, silent: false, restart: true);
        System.Windows.Application.Current.Shutdown();
    }

    /// <summary>Called on exit: a downloaded update installs silently once the app has closed.</summary>
    public void ApplyOnExit()
    {
        if (_manager is null || _downloaded is null || _applying)
        {
            return;
        }

        _applying = true;
        try
        {
            _manager.WaitExitThenApplyUpdates(_downloaded.TargetFullRelease, silent: true, restart: false);
        }
#pragma warning disable CA1031 // A failed hand-off just means the update is offered again next start.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.Warning(ex, "Could not schedule the update for after exit");
        }
    }
}
