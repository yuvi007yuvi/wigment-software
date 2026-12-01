using System.Text;
using MRF.Weighment.ClientConfiguration;

namespace MRF.Weighment.Hardware;

/// <summary>The input signal lines of a serial port. Many 3-wire cables do not carry them, so "off" is not proof of a fault.</summary>
public readonly record struct SerialLines(bool Cts, bool Dsr, bool CarrierDetect)
{
    public override string ToString() => $"CTS {(Cts ? "on" : "off")}, DSR {(Dsr ? "on" : "off")}, carrier {(CarrierDetect ? "on" : "off")}";
}

/// <summary>Implemented by serial transports that can report their input signal lines.</summary>
public interface ISerialLineStatus
{
    SerialLines ReadLines();
}

/// <summary>What a port test found: a one-line verdict and the supporting lines.</summary>
public sealed record PortCheck(bool Passed, string Verdict, IReadOnlyList<string> Details)
{
    public string Report => Verdict + (Details.Count == 0 ? string.Empty : Environment.NewLine + string.Join(Environment.NewLine, Details));
}

/// <summary>
/// Tests a serial port without the indicator's help, to tell a PC-side problem from a cable or
/// indicator problem: a quick check of the port and its signal lines, and a loopback test
/// (the pins that send and receive are joined, and what is sent must come back).
/// Close the live connection first: a COM port opens only once.
/// </summary>
public sealed class SerialPortTester
{
    public const string LoopbackText = "W360-LOOPBACK-TEST\r\n";

    private readonly Func<SerialSettings, IIndicatorTransport> _factory;

    public SerialPortTester()
        : this(settings => new SerialIndicatorTransport(settings))
    {
    }

    public SerialPortTester(Func<SerialSettings, IIndicatorTransport> factory)
    {
        _factory = factory;
    }

    /// <summary>Opens the port and watches it for a few seconds: signal lines and any bytes that arrive.</summary>
    public async Task<PortCheck> CheckAsync(SerialSettings settings, TimeSpan watch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var details = new List<string>();
        await using var transport = _factory(settings);
        try
        {
            await transport.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The reason is shown to the person at the PC.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return new PortCheck(false, $"{settings.PortName} cannot be opened: {ex.Message}", []);
        }

        details.Add($"{settings.PortName} opened at {settings.BaudRate} baud, {settings.DataBits} data bits, {FormatParity(settings)}.");
        var lines = transport as ISerialLineStatus;
        var first = lines?.ReadLines();
        if (first is { } start)
        {
            details.Add($"Signal lines now: {start}.");
        }

        var bytes = 0;
        var changed = false;
        var seenAnyLine = first is { } initial && (initial.Cts || initial.Dsr || initial.CarrierDetect);
        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(watch);
        var buffer = new byte[512];
        var sample = new StringBuilder();
        try
        {
            while (true)
            {
                var read = await transport.ReadAsync(buffer, window.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                bytes += read;
                if (sample.Length < 60)
                {
                    sample.Append(Encoding.Latin1.GetString(buffer, 0, read).Select(c => c is >= ' ' and <= '~' ? c : '.').ToArray());
                }

                if (lines is not null && lines.ReadLines() is var now && first is { } f0 && !now.Equals(f0))
                {
                    changed = true;
                    seenAnyLine = true;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Watch window over.
        }
#pragma warning disable CA1031 // A read error ends the check and is reported.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            details.Add("Reading failed: " + ex.Message);
        }

        if (lines is not null && first is { } begin)
        {
            var end = lines.ReadLines();
            if (!end.Equals(begin))
            {
                changed = true;
            }

            seenAnyLine |= end.Cts || end.Dsr || end.CarrierDetect;
            details.Add(changed
                ? "A signal line changed while watching: something is connected and active."
                : seenAnyLine ? "Signal lines stayed on: a device is probably connected."
                              : "No signal line is on. A 3-wire cable does not carry them, so this alone proves nothing.");
        }

        if (bytes > 0)
        {
            details.Add($"Data received: {bytes} byte(s), for example \"{sample}\". If the live weight still does not show, the format or speed does not match: run a Deep scan.");
            return new PortCheck(true, $"Data is arriving on {settings.PortName}.", details);
        }

        details.Add("No data arrived. Put a person on the weighbridge or press the indicator's print key while this runs.");
        return new PortCheck(false, $"The port works, but no data arrives on {settings.PortName}.", details);
    }

    /// <summary>
    /// Sends a test text and expects it back. Join the sending and receiving pins (pins 2 and 3 of a 9-pin
    /// connector, with the indicator cable unplugged) before running it.
    /// </summary>
    public async Task<PortCheck> LoopbackAsync(SerialSettings settings, TimeSpan wait, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await using var transport = _factory(settings);
        try
        {
            await transport.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The reason is shown to the person at the PC.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return new PortCheck(false, $"{settings.PortName} cannot be opened: {ex.Message}", []);
        }

        var expected = Encoding.Latin1.GetBytes(LoopbackText);
        await transport.WriteAsync(expected, cancellationToken).ConfigureAwait(false);

        var received = new List<byte>();
        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(wait);
        var buffer = new byte[256];
        try
        {
            while (received.Count < expected.Length)
            {
                var read = await transport.ReadAsync(buffer, window.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                received.AddRange(buffer.AsSpan(0, read).ToArray());
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Waiting time over.
        }

        if (received.SequenceEqual(expected))
        {
            return new PortCheck(true, $"Loopback passed: {settings.PortName} and the app send and receive correctly.", ["The PC's port is fine. If the indicator still sends nothing, the cable or the indicator's serial output is the problem. Remove the join between the pins."]);
        }

        if (received.Count > 0)
        {
            return new PortCheck(false, "Something came back, but not what was sent.", [$"Received {received.Count} byte(s). Check that the pins are joined cleanly and that this is the right COM port."]);
        }

        return new PortCheck(false, "Nothing came back.", ["The sending and receiving pins (2 and 3 on a 9-pin connector) are probably not joined, the indicator cable is still plugged in, or this is not the right COM port."]);
    }

    private static string FormatParity(SerialSettings s) =>
        $"{(s.Parity == SerialParity.None ? "no" : s.Parity.ToString().ToLowerInvariant())} parity, {(s.StopBits == SerialStopBits.One ? "1" : s.StopBits == SerialStopBits.Two ? "2" : "1.5")} stop bit(s)";
}
