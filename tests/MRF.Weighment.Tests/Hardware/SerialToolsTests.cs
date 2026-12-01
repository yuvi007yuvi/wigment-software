using System.Text;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Hardware;

namespace MRF.Weighment.Tests.Hardware;

/// <summary>The port/cable test and the deep scan, against fake serial transports (no COM hardware).</summary>
public class SerialToolsTests
{
    private enum Behaviour { Silent, Echo, Garble, Busy }

    private sealed class FakeTransport(Behaviour behaviour, Func<SerialSettings, string?>? streamFor = null, SerialSettings? settings = null, bool lines = false) : IIndicatorTransport, ISerialLineStatus
    {
        private readonly Queue<byte> _echo = new();
        private readonly SemaphoreSlim _signal = new(0);
        private int _reads;

        public string Description => "fake";

        public SerialLines ReadLines() => new(Cts: lines && _reads > 0, Dsr: lines, CarrierDetect: false);

        public Task OpenAsync(CancellationToken cancellationToken) =>
            behaviour == Behaviour.Busy ? throw new IOException("COM5 is in use by another program.") : Task.CompletedTask;

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (streamFor?.Invoke(settings ?? new SerialSettings()) is { } frame)
            {
                await Task.Delay(30, cancellationToken);
                _reads++;
                var bytes = Encoding.Latin1.GetBytes(frame);
                bytes.CopyTo(buffer);
                return bytes.Length;
            }

            if (behaviour is Behaviour.Echo or Behaviour.Garble)
            {
                await _signal.WaitAsync(cancellationToken);
                var n = 0;
                while (_echo.Count > 0 && n < buffer.Length)
                {
                    buffer.Span[n++] = _echo.Dequeue();
                }

                return n;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken); // silent
            return 0;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            foreach (var b in data.Span)
            {
                _echo.Enqueue(behaviour == Behaviour.Garble ? (byte)(b ^ 0x55) : b);
            }

            _signal.Release();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static readonly SerialSettings Com5 = new() { PortName = "COM5" };

    [Fact]
    public async Task Loopback_passes_when_what_was_sent_comes_back()
    {
        var result = await new SerialPortTester(_ => new FakeTransport(Behaviour.Echo)).LoopbackAsync(Com5, TimeSpan.FromSeconds(1), default);
        Assert.True(result.Passed);
        Assert.Contains("Loopback passed", result.Verdict, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Loopback_reports_nothing_back_different_data_and_unopenable_ports()
    {
        var silent = await new SerialPortTester(_ => new FakeTransport(Behaviour.Silent)).LoopbackAsync(Com5, TimeSpan.FromMilliseconds(200), default);
        Assert.False(silent.Passed);
        Assert.Equal("Nothing came back.", silent.Verdict);

        var garbled = await new SerialPortTester(_ => new FakeTransport(Behaviour.Garble)).LoopbackAsync(Com5, TimeSpan.FromSeconds(1), default);
        Assert.False(garbled.Passed);
        Assert.Contains("not what was sent", garbled.Verdict, StringComparison.Ordinal);

        var busy = await new SerialPortTester(_ => new FakeTransport(Behaviour.Busy)).LoopbackAsync(Com5, TimeSpan.FromMilliseconds(200), default);
        Assert.False(busy.Passed);
        Assert.Contains("cannot be opened", busy.Verdict, StringComparison.Ordinal);
        Assert.Contains("in use", busy.Verdict, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Port_check_reports_arriving_data_and_signal_lines()
    {
        var result = await new SerialPortTester(s => new FakeTransport(Behaviour.Silent, _ => "ST,GS,+0012340kg\r\n", s, lines: true)).CheckAsync(Com5, TimeSpan.FromMilliseconds(250), default);

        Assert.True(result.Passed);
        Assert.Contains("Data is arriving", result.Verdict, StringComparison.Ordinal);
        Assert.Contains(result.Details, d => d.StartsWith("Data received:", StringComparison.Ordinal));
        Assert.Contains(result.Details, d => d.Contains("Signal lines now", StringComparison.Ordinal));
        Assert.Contains(result.Details, d => d.Contains("signal line changed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Port_check_on_a_silent_port_says_the_port_works_but_no_data_arrives()
    {
        var result = await new SerialPortTester(_ => new FakeTransport(Behaviour.Silent)).CheckAsync(Com5, TimeSpan.FromMilliseconds(200), default);

        Assert.False(result.Passed);
        Assert.Contains("no data arrives", result.Verdict, StringComparison.Ordinal);
        Assert.Contains(result.Details, d => d.Contains("opened at 9600", StringComparison.Ordinal));
    }

    [Fact]
    public void The_deep_plan_covers_formats_handshakes_and_speeds_without_duplicates()
    {
        var plan = ComPortScanner.DeepPlan("COM5");

        Assert.InRange(plan.Count, 40, 60);
        Assert.Equal(plan.Count, plan.Distinct().Count());
        Assert.All(plan, p => Assert.Equal("COM5", p.PortName));
        Assert.Contains(plan, p => p is { BaudRate: 2400, DataBits: 7, Parity: SerialParity.Even });
        Assert.Contains(plan, p => p is { BaudRate: 9600, DtrEnable: false, RtsEnable: false });
        Assert.Contains(plan, p => p.BaudRate == 115200);
        Assert.Equal(new SerialSettings { PortName = "COM5" }, plan[0]); // the usual 8-N-1 at 9600 comes first
    }

    [Fact]
    public async Task Deep_scan_finds_an_indicator_that_uses_seven_data_bits_with_even_parity_and_apply_keeps_that_format()
    {
        Func<SerialSettings, string?> stream = s => s is { PortName: "COM5", BaudRate: 2400, DataBits: 7, Parity: SerialParity.Even } ? "ST,GS,+0012340kg\r\n" : null;

        var result = await new ComPortScanner(s => new FakeTransport(Behaviour.Silent, stream, s)).DeepScanAsync(["COM5"], TimeSpan.FromMilliseconds(120), null, default);

        Assert.NotNull(result.Best);
        Assert.Equal((2400, 7, SerialParity.Even), (result.Best.BaudRate, result.Best.Serial!.DataBits, result.Best.Serial.Parity));
        Assert.Contains("7E1", result.Best.Label, StringComparison.Ordinal);

        var applied = ComPortScanner.Apply(new HardwareSettings(), result.Best);
        Assert.Equal((2400, 7, SerialParity.Even, "COM5"), (applied.Serial.BaudRate, applied.Serial.DataBits, applied.Serial.Parity, applied.Serial.PortName));
    }

    [Fact]
    public async Task Deep_scan_of_a_silent_port_tries_everything_in_the_plan_and_finds_nothing()
    {
        var result = await new ComPortScanner(s => new FakeTransport(Behaviour.Silent, null, s)).DeepScanAsync(["COM5"], TimeSpan.FromMilliseconds(15), null, default);

        Assert.Null(result.Best);
        Assert.Equal(ComPortScanner.DeepPlan("COM5").Count, result.Attempts.Count);
    }

    [Fact]
    public async Task Deep_scan_skips_a_busy_port_after_the_first_failure()
    {
        var result = await new ComPortScanner(_ => new FakeTransport(Behaviour.Busy)).DeepScanAsync(["COM5", "COM6"], TimeSpan.FromMilliseconds(15), null, default);

        Assert.Equal(2, result.Attempts.Count); // one failed try per port
        Assert.All(result.Attempts, a => Assert.Contains("in use", a.Error, StringComparison.Ordinal));
    }
}
