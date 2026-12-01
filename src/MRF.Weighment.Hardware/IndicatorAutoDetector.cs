using System.IO.Ports;
using MRF.Weighment.ClientConfiguration;

namespace MRF.Weighment.Hardware;

/// <summary>
/// Finds the weighbridge indicator without anyone pressing Scan: decides when a search is
/// worthwhile, and runs it with the same scanner as Diagnostics (every COM port, common baud rates,
/// then only safe request commands on silent ports). It never saves anything; the caller applies
/// a result with <see cref="ComPortScanner.Apply"/>.
/// </summary>
public sealed class IndicatorAutoDetector
{
    /// <summary>How long listening on each port and baud rate lasts.</summary>
    public static readonly TimeSpan ListenTime = TimeSpan.FromSeconds(2);

    private readonly IndicatorMonitor _monitor;
    private readonly Func<IReadOnlyList<string>> _ports;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<ScanResult>> _scan;

    public IndicatorAutoDetector(IndicatorMonitor monitor)
        : this(
            monitor,
            () => SerialPort.GetPortNames().Order(StringComparer.OrdinalIgnoreCase).ToList(),
            (ports, ct) => new ComPortScanner().ScanAsync(ports, ListenTime, null, ct))
    {
    }

    internal IndicatorAutoDetector(
        IndicatorMonitor monitor,
        Func<IReadOnlyList<string>> ports,
        Func<IReadOnlyList<string>, CancellationToken, Task<ScanResult>> scan)
    {
        _monitor = monitor;
        _ports = ports;
        _scan = scan;
    }

    /// <summary>
    /// True when a search is worthwhile: automatic search is on and either no indicator is set up, or a
    /// serial indicator is configured but nothing usable arrives (no data, or it cannot connect).
    /// A simulator or a network indicator is never searched for.
    /// </summary>
    public static bool NeedsSearch(HardwareSettings settings, LiveWeight live)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(live);
        if (!settings.AutoDetect)
        {
            return false;
        }

        return settings.Connection switch
        {
            IndicatorConnection.None => true,
            IndicatorConnection.Serial => live.State is IndicatorState.NoData or IndicatorState.Disconnected,
            _ => false,
        };
    }

    /// <summary>
    /// Stops the live connection (a COM port opens only once), scans, and restarts the live connection
    /// with <paramref name="current"/>. Returns the best port that produced readable weights, or null.
    /// </summary>
    public async Task<ScanAttempt?> FindAsync(HardwareSettings current, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(current);
        var ports = _ports();
        if (ports.Count == 0)
        {
            return null;
        }

        await _monitor.StopAsync().ConfigureAwait(false);
        try
        {
            var result = await _scan(ports, cancellationToken).ConfigureAwait(false);
            return result.Best is { Readings: > 0 } best ? best : null;
        }
        finally
        {
            await _monitor.StartAsync(current).ConfigureAwait(false);
        }
    }
}
