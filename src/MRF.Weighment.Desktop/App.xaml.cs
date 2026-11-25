using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MRF.Weighment.Desktop.ViewModels;
using MRF.Weighment.Desktop.Views;
using Serilog;

namespace MRF.Weighment.Desktop;

public partial class App : System.Windows.Application
{
    private IHost? _host;

    /// <summary>Per-machine data folder: %ProgramData%\MRF.Weighment (database, logs, backups).</summary>
    public static string DataDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MRF.Weighment");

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
                services.AddSingleton<MainViewModel>();
                services.AddSingleton<MainWindow>();
            })
            .Build();

        await _host.StartAsync().ConfigureAwait(true);
        Log.Information("MRF Weighment started. Data directory: {DataDirectory}", DataDirectory);

        var window = _host.Services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.Show();
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            await _host.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
            _host.Dispose();
        }

        await Log.CloseAndFlushAsync().ConfigureAwait(true);
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unhandled UI exception");
        System.Windows.MessageBox.Show(
            "An unexpected error occurred. Details were written to the log.\n\n" + e.Exception.Message,
            "MRF Weighment",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}

public sealed class ApplicationOptions
{
    public const string SectionName = "Application";

    public string DisplayName { get; set; } = "MRF Weighment";
}
