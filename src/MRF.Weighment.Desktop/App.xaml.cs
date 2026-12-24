using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MRF.Weighment.Application;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Security;
using MRF.Weighment.CloudSync;
using MRF.Weighment.Desktop.Services;
using MRF.Weighment.Desktop.ViewModels;
using MRF.Weighment.Desktop.Views;
using MRF.Weighment.Hardware;
using MRF.Weighment.Printing;
using MRF.Weighment.LocalDatabase;
using MRF.Weighment.Security;
using Serilog;

namespace MRF.Weighment.Desktop;

public partial class App : System.Windows.Application
{
    private IHost? _host;

    /// <summary>Overrides the data folder (testing, or a non-default install location).</summary>
    public const string DataDirectoryVariable = "MRF_WEIGHMENT_DATA_DIR";

    /// <summary>Per-machine data folder, default %ProgramData%\MRF.Weighment (database, logs, backups).</summary>
    public static string DataDirectory { get; } =
        Environment.GetEnvironmentVariable(DataDirectoryVariable) is { Length: > 0 } custom
            ? Path.GetFullPath(custom)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MRF.Weighment");

    public static string DatabasePath => Path.Combine(DataDirectory, "weighment.db");

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Directory.CreateDirectory(DataDirectory);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        _host = Host.CreateDefaultBuilder(e.Args)
            .UseContentRoot(AppContext.BaseDirectory)
            .ConfigureAppConfiguration(config =>
                config.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false))
            .UseSerilog((context, logger) => logger
                .ReadFrom.Configuration(context.Configuration)
                .Enrich.FromLogContext()
                .WriteTo.File(
                    Path.Combine(DataDirectory, "logs", "weighment-.log"),
                    formatProvider: System.Globalization.CultureInfo.InvariantCulture,
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 30))
            .ConfigureServices((context, services) =>
            {
                services.Configure<ApplicationOptions>(context.Configuration.GetSection(ApplicationOptions.SectionName));
                services.Configure<UpdateOptions>(context.Configuration.GetSection(UpdateOptions.SectionName));
                services.AddSingleton<AppUpdateViewModel>();
                services.AddWeighmentApplication();
                services.AddLocalDatabase(LocalDatabaseSetup.BuildConnectionString(DatabasePath));
                services.AddSingleton<IPasswordHasher, Pbkdf2PasswordHasher>();
                services.AddWeighbridgeHardware();
                services.AddCloudSync(
                    Path.Combine(DataDirectory, "cloud.credentials"),
                    typeof(App).Assembly.GetName().Version?.ToString() ?? "0.0.0");
                services.AddSingleton<CloudSyncViewModel>();
                services.AddSingleton<LiveWeightViewModel>();
                services.AddSingleton<IndicatorAutoFinder>();
                services.AddSingleton(_ => new SlipRenderer(
                    context.Configuration.GetValue<QuestPdfLicense?>("Printing:QuestPdfLicense")
                    ?? throw new InvalidOperationException("Set Printing:QuestPdfLicense in appsettings.json to the QuestPDF licence your organisation holds.")));
                services.AddSingleton<SlipPreviewLauncher>();
                services.AddSingleton(_ => new ReportRenderer(
                    context.Configuration.GetValue<QuestPdfLicense?>("Printing:QuestPdfLicense")
                    ?? throw new InvalidOperationException("Set Printing:QuestPdfLicense in appsettings.json to the QuestPDF licence your organisation holds.")));
                services.AddSingleton<ReportPrinter>();
                services.AddTransient<SlipPreviewViewModel>();
                services.AddSingleton<HardwareSettingsViewModel>();

                services.AddTransient<SetupViewModel>();
                services.AddTransient<SetupWindow>();
                services.AddTransient<LoginViewModel>();
                services.AddTransient<LoginWindow>();
                services.AddTransient<ChangePasswordViewModel>();
                services.AddTransient<ChangePasswordWindow>();
                services.AddSingleton<SiteContextLoader>();
                services.AddSingleton<WeighmentViewModel>();
                services.AddSingleton<TransactionsViewModel>();
                services.AddSingleton<ReportsViewModel>();
                services.AddSingleton<TripSummaryViewModel>();
                services.AddSingleton<MastersViewModel>();
                services.AddSingleton<FleetPagesViewModel>();
                services.AddSingleton<DataImportViewModel>();
                services.AddSingleton<UsersPageViewModel>();
                services.AddSingleton<RolesPageViewModel>();
                services.AddSingleton<WeighingSettingsViewModel>();
                services.AddSingleton<DiagnosticsViewModel>();
                services.AddSingleton<MainViewModel>();
                services.AddSingleton<MainWindow>();
            })
            .Build();

        await _host.StartAsync().ConfigureAwait(true);
        Log.Information("MRF Weighment starting. Data directory: {DataDirectory}", DataDirectory);

        if (!await InitializeDatabaseAsync().ConfigureAwait(true))
        {
            Shutdown(1);
            return;
        }

        var session = _host.Services.GetRequiredService<SessionState>();

        // Background upload of the local outbox; does nothing until a cloud account is entered.
        _host.Services.GetRequiredService<SyncEngine>().Start();
        if (!session.IsProvisioned && _host.Services.GetRequiredService<SetupWindow>().ShowDialog() != true)
        {
            Shutdown();
            return;
        }

        if (!SignIn())
        {
            Shutdown();
            return;
        }

        var main = _host.Services.GetRequiredService<MainWindow>();
        var mainViewModel = _host.Services.GetRequiredService<MainViewModel>();
        mainViewModel.SignedOut += async (_, _) =>
        {
            main.Hide();
            if (SignIn())
            {
                // A different user may have different permissions: reload every screen.
                await mainViewModel.LoadAsync().ConfigureAwait(true);
                main.Show();
            }
            else
            {
                Shutdown();
            }
        };
        main.Closed += (_, _) => Shutdown();
        MainWindow = main;
        await mainViewModel.LoadAsync().ConfigureAwait(true);
        main.Show();
        _host.Services.GetRequiredService<AppUpdateViewModel>().Start();
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            _host.Services.GetRequiredService<AppUpdateViewModel>().ApplyOnExit();
            await _host.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);

            // Async disposal: the indicator monitor must close its port/socket cleanly.
            if (_host is IAsyncDisposable asyncHost)
            {
                await asyncHost.DisposeAsync().ConfigureAwait(true);
            }
            else
            {
                _host.Dispose();
            }
        }

        await Log.CloseAndFlushAsync().ConfigureAwait(true);
        base.OnExit(e);
    }

    private async Task<bool> InitializeDatabaseAsync()
    {
        try
        {
            await using var scope = _host!.Services.CreateAsyncScope();
            var backup = await LocalDatabaseSetup.InitializeAsync(
                scope.ServiceProvider.GetRequiredService<WeighmentDbContext>(),
                Path.Combine(DataDirectory, "backups")).ConfigureAwait(true);
            if (backup is not null)
            {
                Log.Information("Database upgraded; pre-upgrade backup saved to {BackupPath}", backup);
            }

            var provisioned = await scope.ServiceProvider.GetRequiredService<InstallationProvisioningService>().LoadExistingAsync().ConfigureAwait(true);
            Log.Information("Local database ready at {DatabasePath}. Provisioned: {Provisioned}", DatabasePath, provisioned);
            return true;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Local database could not be opened or migrated");
            MessageBox.Show(
                "The local database could not be opened. The application cannot start.\n\n" + ex.Message,
                "MRF Weighment",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return false;
        }
    }

    /// <summary>Shows sign-in (and a forced password change if required). False if the user gives up.</summary>
    private bool SignIn()
    {
        var services = _host!.Services;
        while (true)
        {
            if (services.GetRequiredService<LoginWindow>().ShowDialog() != true)
            {
                return false;
            }

            var session = services.GetRequiredService<SessionState>();
            if (!session.User.MustChangePassword
                || services.GetRequiredService<ChangePasswordWindow>().ShowDialog() == true)
            {
                return true;
            }

            // Password change was cancelled: do not let the user in with the temporary password.
            using var scope = services.CreateScope();
            scope.ServiceProvider.GetRequiredService<AuthenticationService>().SignOutAsync().GetAwaiter().GetResult();
        }
    }

    private bool _errorDialogOpen;
    private string? _lastErrorMessage;
    private DateTime _lastErrorShownUtc;

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unhandled UI exception");
        e.Handled = true;

        // A fault that repeats on every live reading must not stack up one dialog after another:
        // only one dialog at a time, and the same message is not shown again for a minute.
        var message = e.Exception.Message;
        if (_errorDialogOpen
            || (message == _lastErrorMessage && DateTime.UtcNow - _lastErrorShownUtc < TimeSpan.FromSeconds(60)))
        {
            return;
        }

        _errorDialogOpen = true;
        _lastErrorMessage = message;
        _lastErrorShownUtc = DateTime.UtcNow;
        try
        {
            MessageBox.Show(
                "An unexpected error occurred. Details were written to the log.\n\n" + message,
                "MRF Weighment",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _errorDialogOpen = false;
            _lastErrorShownUtc = DateTime.UtcNow;
        }
    }
}

public sealed class ApplicationOptions
{
    public const string SectionName = "Application";

    public string DisplayName { get; set; } = "MRF Weighment";
}
