using Microsoft.Extensions.Logging.Abstractions;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Hardware;

namespace MRF.Weighment.Tests.Hardware;

/// <summary>Deciding when to search for the indicator, and the stop-scan-restart sequence (no real COM ports needed).</summary>
public class IndicatorAutoDetectorTests
{
    private static LiveWeight Live(IndicatorState state) => new(state, null, false, null, null, "test");

    private static IndicatorMonitor CreateMonitor() =>
        new(new IndicatorTransportFactory(new SimulatedWeighbridge()), TimeProvider.System, NullLogger<IndicatorMonitor>.Instance);

    /// <summary>
    /// StartAsync returns as soon as the background loop is queued; the loop publishes "Connecting" a moment
    /// later (noticeably later on a busy CI runner), so wait for the restart instead of asserting at once.
    /// </summary>
    private static async Task WaitUntilRestartedAsync(IndicatorMonitor monitor)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (monitor.Current.State == IndicatorState.Disabled)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for: the live connection to restart after the scan");
            }

            await Task.Delay(25);
        }
    }

    private static ScanAttempt Attempt(string port, int readings) => new(port, 9600, null, 40, readings, readings > 0 ? [12_340m] : [], "12340", null);

    [Theory]
    [InlineData(IndicatorConnection.None, IndicatorState.Disabled, true, true)]
    [InlineData(IndicatorConnection.Serial, IndicatorState.NoData, true, true)]
    [InlineData(IndicatorConnection.Serial, IndicatorState.Disconnected, true, true)]
    [InlineData(IndicatorConnection.Serial, IndicatorState.Receiving, true, false)]
    [InlineData(IndicatorConnection.Serial, IndicatorState.Connecting, true, false)]
    [InlineData(IndicatorConnection.Simulator, IndicatorState.Receiving, true, false)]
    [InlineData(IndicatorConnection.Tcp, IndicatorState.NoData, true, false)]
    [InlineData(IndicatorConnection.None, IndicatorState.Disabled, false, false)]
    [InlineData(IndicatorConnection.Serial, IndicatorState.NoData, false, false)]
    public void A_search_is_worthwhile_only_when_nothing_usable_is_connected_and_the_setting_is_on(IndicatorConnection connection, IndicatorState state, bool autoDetect, bool expected) =>
        Assert.Equal(expected, IndicatorAutoDetector.NeedsSearch(new HardwareSettings { Connection = connection, AutoDetect = autoDetect }, Live(state)));

    [Fact]
    public void Automatic_search_is_on_by_default()
    {
        Assert.True(new HardwareSettings().AutoDetect);
    }

    [Fact]
    public async Task A_found_port_is_returned_and_the_live_connection_is_stopped_during_the_scan_then_restarted()
    {
        await using var monitor = CreateMonitor();
        var current = new HardwareSettings { Connection = IndicatorConnection.Simulator };
        await monitor.StartAsync(current);
        IndicatorState? duringScan = null;
        var detector = new IndicatorAutoDetector(
            monitor,
            () => ["COM3", "COM5"],
            (ports, _) =>
            {
                duringScan = monitor.Current.State;
                Assert.Equal(["COM3", "COM5"], ports);
                return Task.FromResult(new ScanResult([], Attempt("COM5", 8)));
            });

        var found = await detector.FindAsync(current, CancellationToken.None);

        Assert.Equal("COM5", found?.Port);
        Assert.Equal(IndicatorState.Disabled, duringScan); // the port was released for the scan
        await WaitUntilRestartedAsync(monitor); // and the live connection is back
        Assert.NotEqual(IndicatorState.Disabled, monitor.Current.State);
    }

    [Fact]
    public async Task Nothing_readable_gives_null_and_no_ports_means_the_connection_is_left_alone()
    {
        await using var monitor = CreateMonitor();
        var current = new HardwareSettings { Connection = IndicatorConnection.Simulator };
        await monitor.StartAsync(current);

        var silent = new IndicatorAutoDetector(monitor, () => ["COM3"], (_, _) => Task.FromResult(new ScanResult([], Attempt("COM3", 0))));
        Assert.Null(await silent.FindAsync(current, CancellationToken.None));

        var scanned = false;
        var none = new IndicatorAutoDetector(monitor, () => [], (_, _) => { scanned = true; return Task.FromResult(new ScanResult([], null)); });
        Assert.Null(await none.FindAsync(current, CancellationToken.None));
        Assert.False(scanned);
    }

    [Fact]
    public async Task A_cancelled_or_failed_scan_still_restarts_the_live_connection()
    {
        await using var monitor = CreateMonitor();
        var current = new HardwareSettings { Connection = IndicatorConnection.Simulator };
        await monitor.StartAsync(current);
        var detector = new IndicatorAutoDetector(monitor, () => ["COM3"], (_, _) => throw new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(() => detector.FindAsync(current, CancellationToken.None));

        await WaitUntilRestartedAsync(monitor);
        Assert.NotEqual(IndicatorState.Disabled, monitor.Current.State);
    }
}
