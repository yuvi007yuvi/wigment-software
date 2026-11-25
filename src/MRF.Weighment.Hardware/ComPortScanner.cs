using System.Text;
using System.Text.RegularExpressions;
using MRF.Weighment.ClientConfiguration;

namespace MRF.Weighment.Hardware;

/// <summary>One port/baud/command combination tried by the scanner.</summary>
public sealed record ScanAttempt(string Port, int BaudRate, string? PollCommand, int Bytes, int Readings, IReadOnlyList<decimal> SampleWeights, string SampleText, string? Error)
{
    public string Label => $"{Port} @ {BaudRate}" + (PollCommand is null ? " (listen)" : $" (send {Escape(PollCommand)})");

    internal static string Escape(string s) => s.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
        .Replace("\u0002", "\\x02", StringComparison.Ordinal).Replace("\u0005", "\\x05", StringComparison.Ordinal);
}

public sealed record ScanResult(IReadOnlyList<ScanAttempt> Attempts, ScanAttempt? Best);

/// <summary>
/// Finds the indicator: listens on each COM port at each common baud rate, then (for silent
/// ports) tries common "send weight" request commands, as the WSMS cabin agent's scan mode
/// does. Commands that could zero, tare, clear or change the indicator's mode are never sent.
/// Close the live indicator connection before scanning: a port can only be opened once.
/// </summary>
public sealed class ComPortScanner
{
    public static readonly IReadOnlyList<int> BaudRates = [9600, 2400, 4800, 1200, 19200];

    /// <summary>Request commands used by common indicators in demand mode (from the WSMS agent).</summary>
    public static readonly IReadOnlyList<string> PollCandidates = new[]
    {
        "P", "R", "W", "S", "Q", "\u0005", "P\r\n", "R\r\n", "W\r\n", "S\r\n", "SI\r\n", "READ\r\n", "$", "\u0002",
    }.Where(IsSafe).ToList();

    private readonly Func<SerialSettings, IIndicatorTransport> _transportFactory;
    private readonly RegexFrameParser _parser = new(new FrameParserSettings { Pattern = FrameParserSettings.GenericPattern });

    public ComPortScanner()
        : this(settings => new SerialIndicatorTransport(settings))
    {
    }

    public ComPortScanner(Func<SerialSettings, IIndicatorTransport> transportFactory)
    {
        _transportFactory = transportFactory;
    }

    public static bool IsSafe(string command) =>
        !(command.Length == 1 && HardwareSettings.UnsafeSingleCharCommands.Contains(command[0]));

    public async Task<ScanResult> ScanAsync(IReadOnlyList<string> ports, TimeSpan listenTime, IProgress<ScanAttempt>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ports);
        var attempts = new List<ScanAttempt>();
        var silentPorts = new List<string>();
        ScanAttempt? best = null;

        foreach (var port in ports)
        {
            var total = 0;
            var unusable = false;
            foreach (var baud in BaudRates)
            {
                var attempt = await ListenAsync(port, baud, null, listenTime, cancellationToken).ConfigureAwait(false);
                attempts.Add(attempt);
                progress?.Report(attempt);
                if (attempt.Error is not null)
                {
                    unusable = true; // in use / missing: other baud rates will fail the same way
                    break;
                }

                total += attempt.Bytes;

                // The right baud rate gives clean, parseable numbers; a wrong one gives garbage.
                if (attempt.Readings > 0 && (best is null || attempt.Readings > best.Readings))
                {
                    best = attempt;
                }
            }

            if (!unusable && total == 0)
            {
                silentPorts.Add(port);
            }
        }

        // Demand/print-mode indicators stay silent until asked.
        if (best is null)
        {
            foreach (var port in silentPorts)
            {
                foreach (var command in PollCandidates)
                {
                    var attempt = await ListenAsync(port, 9600, command, listenTime, cancellationToken).ConfigureAwait(false);
                    attempts.Add(attempt);
                    progress?.Report(attempt);
                    if (attempt.Error is not null)
                    {
                        break;
                    }

                    if (attempt.Readings > 0)
                    {
                        best = attempt;
                        break;
                    }
                }

                if (best is not null)
                {
                    break;
                }
            }
        }

        return new ScanResult(attempts, best);
    }

    /// <summary>Settings to apply for a scan result (port, baud, poll command, generic frame format).</summary>
    public static HardwareSettings Apply(HardwareSettings current, ScanAttempt found)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(found);
        return current with
        {
            Connection = IndicatorConnection.Serial,
            Serial = current.Serial with { PortName = found.Port, BaudRate = found.BaudRate },
            Parser = current.Parser with
            {
                Pattern = FrameParserSettings.GenericPattern,
                FrameTerminator = FrameParserSettings.AnyControlTerminator,
                StableStatusValues = [],
            },
            Stability = current.Stability with { Source = StabilitySource.Software },
            PollCommand = found.PollCommand is null ? string.Empty : ScanAttempt.Escape(found.PollCommand),
        };
    }

    private async Task<ScanAttempt> ListenAsync(string port, int baud, string? command, TimeSpan listenTime, CancellationToken cancellationToken)
    {
        var settings = new SerialSettings { PortName = port, BaudRate = baud };
        var splitter = new FrameSplitter(FrameParserSettings.AnyControlTerminator);
        var weights = new List<decimal>();
        var sample = new StringBuilder();
        var bytes = 0;

        await using var transport = _transportFactory(settings);
        try
        {
            await transport.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Report any open failure as a scan result.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return new ScanAttempt(port, baud, command, 0, 0, [], string.Empty, ex.Message);
        }

        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(listenTime);
        var poll = command is null ? Task.CompletedTask : PollAsync(transport, command, window.Token);
        var buffer = new byte[512];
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
                if (sample.Length < 120)
                {
                    sample.Append(Encoding.Latin1.GetString(buffer, 0, read).Select(c => c is >= ' ' and <= '~' ? c : '.').ToArray());
                }

                foreach (var frame in splitter.Push(buffer.AsSpan(0, read)))
                {
                    if (_parser.TryParse(frame, out var reading))
                    {
                        weights.Add(reading.Kilograms);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Listening window over.
        }
#pragma warning disable CA1031 // A read error ends this attempt; it is reported, not thrown.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            await window.CancelAsync().ConfigureAwait(false);
            await poll.ConfigureAwait(false);
            return new ScanAttempt(port, baud, command, bytes, weights.Count, weights.TakeLast(5).ToList(), sample.ToString(), ex.Message);
        }

        await window.CancelAsync().ConfigureAwait(false);
        await poll.ConfigureAwait(false);
        return new ScanAttempt(port, baud, command, bytes, weights.Count, weights.TakeLast(5).ToList(), sample.ToString(), null);
    }

    private static async Task PollAsync(IIndicatorTransport transport, string command, CancellationToken token)
    {
        var data = Encoding.Latin1.GetBytes(command);
        try
        {
            while (!token.IsCancellationRequested)
            {
                await transport.WriteAsync(data, token).ConfigureAwait(false);
                await Task.Delay(300, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
#pragma warning disable CA1031 // Write errors just end polling for this attempt.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }
}
