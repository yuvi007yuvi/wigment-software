using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Hardware;
using Serilog;

namespace MRF.Weighment.Desktop.Services;

/// <summary>Keeps two scans from running at once (the automatic search and the Diagnostics button).</summary>
public static class ScanGate
{
    private static int _busy;

    public static bool IsBusy => Volatile.Read(ref _busy) != 0;

    public static bool TryEnter() => Interlocked.CompareExchange(ref _busy, 1, 0) == 0;

    public static void Exit() => Volatile.Write(ref _busy, 0);
}

/// <summary>
/// Looks for the weighbridge by itself. While an administrator-level user is signed in and no usable
/// indicator is connected (none set up, or a serial one sending nothing for 30 seconds), it scans the COM
/// ports, and when one sends readable weights it saves that port as the site's indicator and reconnects.
/// It retries every 15 minutes while the problem lasts, and never runs while a Diagnostics scan does.
/// </summary>
public sealed class IndicatorAutoFinder : IDisposable
{
    internal static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan SilentFor = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(15);

    private readonly IndicatorAutoDetector _detector;
    private readonly IndicatorMonitor _monitor;
    private readonly IServiceScopeFactory _scopes;
    private readonly SessionState _session;
    private CancellationTokenSource? _loop;
    private SiteContext? _site;

    public IndicatorAutoFinder(IndicatorAutoDetector detector, IndicatorMonitor monitor, IServiceScopeFactory scopes, SessionState session)
    {
        _detector = detector;
        _monitor = monitor;
        _scopes = scopes;
        _session = session;
    }

    /// <summary>Raised from a background thread with a short message, or null to clear it.</summary>
    public event EventHandler<string?>? StatusChanged;

    /// <summary>Raised after a found port was saved, so the screens reload with the new settings.</summary>
    public event EventHandler? Found;

    /// <summary>(Re)starts watching with the site's current settings. Call after every load of the settings.</summary>
    public void Start(SiteContext site)
    {
        Stop();
        _site = site;
        _loop = new CancellationTokenSource();
        var token = _loop.Token;
        _ = Task.Run(() => LoopAsync(site, token), CancellationToken.None);
    }

    public void Stop()
    {
        _loop?.Cancel();
        _loop?.Dispose();
        _loop = null;
    }

    public void Dispose() => Stop();

    private async Task LoopAsync(SiteContext site, CancellationToken ct)
    {
        DateTimeOffset? silentSince = null;
        var nextAllowed = DateTimeOffset.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(CheckEvery, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var hardware = site.Configuration.Hardware;
            if (!_session.IsSignedIn || !_session.Permissions.Contains(Permission.ConfigureHardware)
                || !IndicatorAutoDetector.NeedsSearch(hardware, _monitor.Current))
            {
                silentSince = null;
                continue;
            }

            var now = DateTimeOffset.UtcNow;
            silentSince ??= now;
            if (now - silentSince < SilentFor || now < nextAllowed || ScanGate.IsBusy)
            {
                continue;
            }

            nextAllowed = now + RetryAfter;
            silentSince = null;
            await SearchAsync(site, hardware, ct).ConfigureAwait(false);
        }
    }

    private async Task SearchAsync(SiteContext site, MRF.Weighment.ClientConfiguration.HardwareSettings hardware, CancellationToken ct)
    {
        if (!ScanGate.TryEnter())
        {
            return;
        }

        try
        {
            StatusChanged?.Invoke(this, "Looking for the weighbridge on the COM ports…");
            var found = await _detector.FindAsync(hardware, ct).ConfigureAwait(false);
            if (found is null)
            {
                StatusChanged?.Invoke(this, "Weighbridge not found automatically. Check the cable and the indicator's serial output, or open Diagnostics.");
                return;
            }

            var settings = ComPortScanner.Apply(hardware, found);
            await using var scope = _scopes.CreateAsyncScope();
            var config = scope.ServiceProvider.GetRequiredService<ConfigurationService>();
            var profile = await config.GetProfileAsync(ct).ConfigureAwait(false);
            await config.SetSiteHardwareAsync(site.Site.Id, settings, profile.Revision, $"Indicator found automatically: {found.Label}", ct).ConfigureAwait(false);
            StatusChanged?.Invoke(this, $"Weighbridge found on {found.Label} and connected.");
            Found?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is DomainException or AccessDeniedException or ConcurrencyException or ConfigurationInvalidException or InvalidOperationException)
        {
            Log.Warning(ex, "Automatic indicator search could not save the result");
            StatusChanged?.Invoke(this, "Found a weighbridge but could not save it: " + ex.Message);
        }
        finally
        {
            ScanGate.Exit();
        }
    }
}
