using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Hardware;

namespace MRF.Weighment.Tests.Hardware;

/// <summary>
/// The real monitor loop against the simulator and against a real loopback TCP socket
/// (connect, read, stall, drop, reconnect). Serial ports need physical or virtual COM hardware
/// and are not covered here.
/// </summary>
public class IndicatorMonitorTests
{
    private static readonly StabilitySettings FastStability = new() { ThresholdKg = 20, WindowMilliseconds = 400, MinimumSamples = 3 };

    private static IndicatorMonitor CreateMonitor(SimulatedWeighbridge? simulator = null) =>
        new(new IndicatorTransportFactory(simulator ?? new SimulatedWeighbridge()), TimeProvider.System, NullLogger<IndicatorMonitor>.Instance)
        {
            InitialBackoff = TimeSpan.FromMilliseconds(100),
        };

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for: " + what);
            }

            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task Disabled_when_no_indicator_configured()
    {
        await using var monitor = CreateMonitor();
        await monitor.StartAsync(new HardwareSettings());
        Assert.Equal(IndicatorState.Disabled, monitor.Current.State);
        Assert.False(monitor.TryGetCapturableWeight(out _, out _));
    }

    [Fact]
    public async Task Simulator_reading_becomes_stable_and_capturable_then_moves_with_vehicle()
    {
        var sim = new SimulatedWeighbridge { FrameInterval = TimeSpan.FromMilliseconds(40), TargetKilograms = 18_250m };
        await using var monitor = CreateMonitor(sim);
        await monitor.StartAsync(new HardwareSettings { Connection = IndicatorConnection.Simulator, Stability = FastStability });

        await WaitUntilAsync(() => monitor.TryGetCapturableWeight(out _, out _), "stable simulator reading");
        Assert.True(monitor.TryGetCapturableWeight(out var kg, out _));
        Assert.Equal(18_250m, kg);
        Assert.Equal("Simulator", monitor.Current.Source);

        // Vehicle drives off: reading moves, capture is refused until it settles at the new weight.
        sim.TargetKilograms = 7_400m;
        await WaitUntilAsync(() => !monitor.Current.IsStable, "motion after target change");
        Assert.False(monitor.TryGetCapturableWeight(out _, out var reason));
        Assert.Contains("stable", reason, StringComparison.OrdinalIgnoreCase);
        await WaitUntilAsync(() => monitor.TryGetCapturableWeight(out var w, out _) && w == 7_400m, "stable at new weight");
    }

    [Fact]
    public async Task Negative_weight_is_never_capturable()
    {
        var sim = new SimulatedWeighbridge { FrameInterval = TimeSpan.FromMilliseconds(40), TargetKilograms = -20m };
        sim.SettleImmediately();
        await using var monitor = CreateMonitor(sim);
        await monitor.StartAsync(new HardwareSettings { Connection = IndicatorConnection.Simulator, Stability = FastStability });

        await WaitUntilAsync(() => monitor.Current.IsStable, "stable negative reading");
        Assert.False(monitor.TryGetCapturableWeight(out _, out var reason));
        Assert.Contains("negative", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Tcp_indicator_is_read_then_reconnected_after_the_link_drops()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        await using var monitor = CreateMonitor();
        await monitor.StartAsync(new HardwareSettings
        {
            Connection = IndicatorConnection.Tcp,
            Tcp = new TcpSettings { Host = "127.0.0.1", Port = port, ConnectTimeoutSeconds = 2 },
            Stability = FastStability,
        });

        // First connection: stream a steady weight (continuously, like a real indicator), then hang up.
        using (var first = await listener.AcceptTcpClientAsync())
        {
            await StreamUntilAsync(first, "ST,GS,+0012340.0kg", () => monitor.TryGetCapturableWeight(out var kg, out _) && kg == 12_340m, "stable TCP reading");
        }

        await WaitUntilAsync(() => monitor.Current.State == IndicatorState.Disconnected, "disconnect detected");
        Assert.False(monitor.TryGetCapturableWeight(out _, out _));

        // The monitor reconnects by itself and continues with the new readings.
        using var second = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await StreamUntilAsync(second, "ST,GS,+0005550.0kg", () => monitor.TryGetCapturableWeight(out var kg, out _) && kg == 5_550m, "reading after reconnect");
    }

    [Fact]
    public async Task Silent_tcp_link_reports_no_data_and_capture_is_refused()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        await using var monitor = CreateMonitor();
        await monitor.StartAsync(new HardwareSettings
        {
            Connection = IndicatorConnection.Tcp,
            Tcp = new TcpSettings { Host = "127.0.0.1", Port = port },
            Stability = FastStability,
            NoDataTimeoutSeconds = 1,
        });

        using var client = await listener.AcceptTcpClientAsync();
        await StreamUntilAsync(client, "ST,GS,+0010000.0kg", () => monitor.TryGetCapturableWeight(out _, out _), "stable reading");

        // Indicator stops sending but keeps the socket open (cable to indicator pulled, etc.).
        await WaitUntilAsync(() => monitor.Current.State == IndicatorState.NoData, "no-data state", timeoutMs: 5_000);
        Assert.False(monitor.TryGetCapturableWeight(out _, out _));
    }

    [Fact]
    public async Task Unreachable_tcp_indicator_shows_disconnected_with_retry_message()
    {
        // Grab a free port, then close it so nothing is listening.
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        await using var monitor = CreateMonitor();
        await monitor.StartAsync(new HardwareSettings
        {
            Connection = IndicatorConnection.Tcp,
            Tcp = new TcpSettings { Host = "127.0.0.1", Port = port, ConnectTimeoutSeconds = 1 },
        });

        await WaitUntilAsync(() => monitor.Current.State == IndicatorState.Disconnected, "disconnected state");
        Assert.Contains("Retrying", monitor.Current.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stop_returns_promptly_and_disables()
    {
        await using var monitor = CreateMonitor();
        await monitor.StartAsync(new HardwareSettings { Connection = IndicatorConnection.Simulator, Stability = FastStability });
        await WaitUntilAsync(() => monitor.Current.State == IndicatorState.Receiving, "receiving");

        await monitor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(IndicatorState.Disabled, monitor.Current.State);
    }

    /// <summary>
    /// Streams frames every 50 ms until the condition holds, as a real indicator streams
    /// continuously. (Sending a fixed burst made the test flaky under CPU load: frames arrived
    /// coalesced with near-identical timestamps, so a time-window stability check could not pass
    /// before the data stopped.)
    /// </summary>
    private static async Task StreamUntilAsync(TcpClient client, string frame, Func<bool> condition, string what, int timeoutMs = 10_000)
    {
        var stream = client.GetStream();
        var bytes = Encoding.ASCII.GetBytes(frame + "\r\n");
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for: " + what);
            }

            await stream.WriteAsync(bytes);
            await Task.Delay(50);
        }
    }
}
