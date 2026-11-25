using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Hardware;

namespace MRF.Weighment.Tests.Hardware;

/// <summary>Indicator features ported from the WSMS cabin agent: polling, reversed digits, multi-terminators, raw log, COM scan.</summary>
public class AgentFeatureTests
{
    [Fact]
    public void Splitter_accepts_any_of_several_terminators()
    {
        var splitter = new FrameSplitter(FrameParserSettings.AnyControlTerminator);
        var frames = splitter.Push(Encoding.Latin1.GetBytes("\u0002+001234\u0003  5678\r\n=0021000\r")).ToList();
        Assert.Equal(["+001234", "5678", "=0021000"], frames);
    }

    [Fact]
    public void Reversed_digit_indicators_are_read_correctly()
    {
        // WSMS field case: "=0021000" means 1200 kg.
        var parser = new RegexFrameParser(new FrameParserSettings { Pattern = @"(?<weight>\d+)", ReverseDigits = true });
        Assert.True(parser.TryParse("=0021000", out var reading));
        Assert.Equal(1_200m, reading.Kilograms);
    }

    [Fact]
    public void Generic_pattern_reads_common_formats()
    {
        var parser = new RegexFrameParser(new FrameParserSettings { Pattern = FrameParserSettings.GenericPattern });
        Assert.True(parser.TryParse("+001234", out var a));
        Assert.Equal(1_234m, a.Kilograms);
        Assert.True(parser.TryParse("ST,GS,  -560 kg", out var b));
        Assert.Equal(-560m, b.Kilograms);
        Assert.False(parser.TryParse("OVER", out _));
    }

    [Theory]
    [InlineData("Z", "hardware.poll_unsafe")]
    [InlineData("t", "hardware.poll_unsafe")]
    [InlineData("\\x", "hardware.poll_command")]
    [InlineData("TOO-LONG-COMMAND-X", "hardware.poll_command")]
    public void Unsafe_or_invalid_poll_commands_are_rejected(string command, string code)
    {
        var codes = Validate(new HardwareSettings { Connection = IndicatorConnection.Serial, PollCommand = command });
        Assert.Contains(code, codes);
    }

    [Theory]
    [InlineData("P")]
    [InlineData("R\\r\\n")]
    [InlineData("SEND\\r\\n")]
    public void Safe_poll_commands_are_accepted(string command)
    {
        Assert.DoesNotContain(Validate(new HardwareSettings { Connection = IndicatorConnection.Serial, PollCommand = command }), c => c.StartsWith("hardware.poll", StringComparison.Ordinal));
    }

    [Fact]
    public void Scanner_never_includes_commands_that_could_zero_or_tare()
    {
        Assert.All(ComPortScanner.PollCandidates, c => Assert.True(ComPortScanner.IsSafe(c)));
        Assert.DoesNotContain("Z", ComPortScanner.PollCandidates);
        Assert.DoesNotContain("T", ComPortScanner.PollCandidates);
    }

    [Fact]
    public async Task Demand_mode_indicator_answers_only_when_polled()
    {
        var sim = new SimulatedWeighbridge { DemandMode = true, AcceptedPoll = "R\r\n", TargetKilograms = 8_420m };
        sim.SettleImmediately();
        var stability = new StabilitySettings { ThresholdKg = 20, WindowMilliseconds = 400, MinimumSamples = 3 };

        // Without a poll command it stays silent.
        await using (var silent = Monitor(sim))
        {
            await silent.StartAsync(new HardwareSettings { Connection = IndicatorConnection.Simulator, Stability = stability, NoDataTimeoutSeconds = 1 });
            await Task.Delay(1_500);
            Assert.NotEqual(IndicatorState.Receiving, silent.Current.State);
        }

        // With the right poll command it reads normally.
        await using var polled = Monitor(sim);
        await polled.StartAsync(new HardwareSettings { Connection = IndicatorConnection.Simulator, Stability = stability, PollCommand = "R\\r\\n", PollIntervalMilliseconds = 100 });
        await WaitUntilAsync(() => polled.TryGetCapturableWeight(out var kg, out _) && kg == 8_420m, "polled stable reading");
        Assert.True(sim.PollsReceived > 0);

        // Raw bytes are kept for the diagnostics view.
        var raw = polled.RecentRaw;
        Assert.NotEmpty(raw);
        Assert.Contains("ST,GS,+0008420.0kg", string.Concat(raw.Select(r => r.Printable)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scanner_finds_streaming_port_and_baud_and_reports_busy_ports()
    {
        var ports = new FakePorts();
        ports.Streaming("COM3", 4800, "ST,GS,+0012340kg\r\n");
        ports.Busy("COM5");

        var result = await new ComPortScanner(ports.Create).ScanAsync(["COM1", "COM3", "COM5"], TimeSpan.FromMilliseconds(250), null, default);

        Assert.NotNull(result.Best);
        Assert.Equal("COM3", result.Best.Port);
        Assert.Equal(4800, result.Best.BaudRate);
        Assert.Null(result.Best.PollCommand);
        Assert.Contains(12_340m, result.Best.SampleWeights);
        Assert.Contains(result.Attempts, a => a.Port == "COM5" && a.Error!.Contains("in use", StringComparison.Ordinal));
        Assert.Single(result.Attempts, a => a.Port == "COM5"); // busy port is not retried at every baud
    }

    [Fact]
    public async Task Scanner_finds_demand_mode_indicator_with_safe_request_and_never_sends_unsafe_commands()
    {
        var ports = new FakePorts();
        ports.Demand("COM4", "R\r\n", "  8420\r");

        var result = await new ComPortScanner(ports.Create).ScanAsync(["COM4"], TimeSpan.FromMilliseconds(250), null, default);

        Assert.NotNull(result.Best);
        Assert.Equal("R\r\n", result.Best.PollCommand);
        Assert.Contains(8_420m, result.Best.SampleWeights);
        Assert.DoesNotContain(ports.Written, w => w.Length == 1 && HardwareSettings.UnsafeSingleCharCommands.Contains(w[0]));

        var applied = ComPortScanner.Apply(new HardwareSettings(), result.Best);
        Assert.Equal(IndicatorConnection.Serial, applied.Connection);
        Assert.Equal("COM4", applied.Serial.PortName);
        Assert.Equal("R\\r\\n", applied.PollCommand);
        Assert.DoesNotContain(Validate(applied), c => c.StartsWith("hardware.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Scanner_reports_nothing_found_when_all_ports_are_silent()
    {
        var result = await new ComPortScanner(new FakePorts().Create).ScanAsync(["COM1"], TimeSpan.FromMilliseconds(100), null, default);
        Assert.Null(result.Best);
        Assert.Equal(ComPortScanner.BaudRates.Count + ComPortScanner.PollCandidates.Count, result.Attempts.Count);
    }

    private static IndicatorMonitor Monitor(SimulatedWeighbridge sim) =>
        new(new IndicatorTransportFactory(sim), TimeProvider.System, NullLogger<IndicatorMonitor>.Instance) { InitialBackoff = TimeSpan.FromMilliseconds(100) };

    private static List<string> Validate(HardwareSettings hw) =>
        ConfigurationValidator.Validate(
            ClientConfigurationProfile.CreateDefault(Guid.CreateVersion7()).WithDefaults(new ConfigurationSections { Hardware = hw }).ResolveFor(Guid.Empty),
            new SiteValidationContext(Guid.Empty, "S", 1)).Select(i => i.Code).ToList();

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for: " + what);
            }

            await Task.Delay(25);
        }
    }

    /// <summary>Simulated COM ports for the scanner: streaming, busy, demand-mode or silent.</summary>
    private sealed class FakePorts
    {
        private readonly Dictionary<(string, int), string> _streaming = [];
        private readonly Dictionary<string, (string Request, string Reply)> _demand = [];
        private readonly HashSet<string> _busy = [];

        public ConcurrentBag<string> Written { get; } = [];

        public void Streaming(string port, int baud, string frame) => _streaming[(port, baud)] = frame;

        public void Demand(string port, string request, string reply) => _demand[port] = (request, reply);

        public void Busy(string port) => _busy.Add(port);

        public IIndicatorTransport Create(SerialSettings s) => new Transport(this, s.PortName, s.BaudRate);

        private sealed class Transport(FakePorts owner, string port, int baud) : IIndicatorTransport
        {
            private readonly SemaphoreSlim _replies = new(0);

            public string Description => $"{port}@{baud}";

            public Task OpenAsync(CancellationToken cancellationToken) =>
                owner._busy.Contains(port) ? throw new IOException($"{port} is in use by another program.") : Task.CompletedTask;

            public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            {
                string text;
                if (owner._streaming.TryGetValue((port, baud), out var frame))
                {
                    await Task.Delay(30, cancellationToken);
                    text = frame;
                }
                else if (owner._demand.TryGetValue(port, out var demand))
                {
                    await _replies.WaitAsync(cancellationToken);
                    text = demand.Reply;
                }
                else
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken); // silent port
                    return 0;
                }

                var bytes = Encoding.Latin1.GetBytes(text);
                bytes.CopyTo(buffer);
                return bytes.Length;
            }

            public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
            {
                var text = Encoding.Latin1.GetString(data.Span);
                owner.Written.Add(text);
                if (owner._demand.TryGetValue(port, out var demand) && text == demand.Request && baud == 9600)
                {
                    _replies.Release();
                }

                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync()
            {
                _replies.Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
