using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MRF.Weighment.ClientConfiguration;

namespace MRF.Weighment.Hardware;

/// <summary>
/// Owns the connection to the site's indicator: reads frames in the background, parses them,
/// tracks stability, and reconnects with exponential backoff (1 s doubling to 30 s) when the
/// connection fails. A watchdog marks the state NoData when frames stop arriving, and forces a
/// reconnect if the silence lasts three times the timeout (e.g. a half-open TCP connection).
/// </summary>
public sealed partial class IndicatorMonitor : IAsyncDisposable
{
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private readonly IIndicatorTransportFactory _transports;
    private readonly TimeProvider _time;
    private readonly ILogger<IndicatorMonitor> _logger;
    private readonly Lock _gate = new();

    private CancellationTokenSource? _stop;
    private Task? _loop;
    private HardwareSettings _settings = new();
    private LiveWeight _current = LiveWeight.Disabled;

    public IndicatorMonitor(IIndicatorTransportFactory transports, TimeProvider time, ILogger<IndicatorMonitor> logger)
    {
        _transports = transports;
        _time = time;
        _logger = logger;
    }

    /// <summary>Raised on a background thread whenever <see cref="Current"/> changes.</summary>
    public event EventHandler<LiveWeight>? Changed;

    public LiveWeight Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    internal TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);

    public async Task StartAsync(HardwareSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await StopAsync().ConfigureAwait(false);
        _settings = settings;

        if (settings.Connection == IndicatorConnection.None)
        {
            Publish(LiveWeight.Disabled);
            return;
        }

        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        _loop = Task.Run(() => RunAsync(token), CancellationToken.None);
    }

    public async Task StopAsync()
    {
        if (_stop is null)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            if (_loop is not null)
            {
                await _loop.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }

        _stop.Dispose();
        _stop = null;
        _loop = null;
        Publish(LiveWeight.Disabled);
    }

    /// <summary>
    /// Returns a weight that may be recorded as an automatic capture: receiving, stable,
    /// non-negative and fresher than <see cref="HardwareSettings.MaxReadingAgeMilliseconds"/>.
    /// The UI must capture through this, never from what is displayed.
    /// </summary>
    public bool TryGetCapturableWeight(out decimal kilograms, out string reason)
    {
        var live = Current;
        kilograms = 0;

        if (live.State != IndicatorState.Receiving || live.Kilograms is null || live.LastReadingUtc is null)
        {
            reason = "The indicator is not sending readings.";
            return false;
        }

        if (_time.GetUtcNow() - live.LastReadingUtc.Value > TimeSpan.FromMilliseconds(_settings.MaxReadingAgeMilliseconds))
        {
            reason = "The indicator reading is out of date.";
            return false;
        }

        // Negative first: it is never capturable, stable or not, and tells the operator what to fix.
        if (live.Kilograms.Value < 0)
        {
            reason = "The indicator shows a negative weight. Check the zero.";
            return false;
        }

        if (!live.IsStable)
        {
            reason = "The weight is not stable yet.";
            return false;
        }

        kilograms = live.Kilograms.Value;
        reason = string.Empty;
        return true;
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task RunAsync(CancellationToken stop)
    {
        var parser = new RegexFrameParser(_settings.Parser);
        var stability = new StabilityDetector(_settings.Stability);
        var backoff = InitialBackoff;
        var source = _settings.Connection.ToString();

        while (!stop.IsCancellationRequested)
        {
            IIndicatorTransport? transport = null;
            try
            {
                transport = _transports.Create(_settings);
                source = transport.Description;
                Publish(new LiveWeight(IndicatorState.Connecting, null, false, null, $"Connecting to {source}…", source));
                await transport.OpenAsync(stop).ConfigureAwait(false);
                LogConnected(source);
                Publish(new LiveWeight(IndicatorState.NoData, null, false, null, $"Connected to {source}, waiting for data…", source));

                backoff = InitialBackoff;
                stability.Reset();
                await ReadFramesAsync(transport, parser, stability, source, stop).ConfigureAwait(false);
                throw new IOException("The indicator closed the connection.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // Any transport failure must lead to a retry, never crash the app.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogConnectionFailed(ex, source, backoff.TotalSeconds);
                Publish(new LiveWeight(IndicatorState.Disconnected, null, false, Current.LastReadingUtc, $"{ex.Message} Retrying in {backoff.TotalSeconds:0} s.", source));
            }
            finally
            {
                if (transport is not null)
                {
                    await transport.DisposeAsync().ConfigureAwait(false);
                }
            }

            try
            {
                await Task.Delay(backoff, _time, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    private async Task ReadFramesAsync(IIndicatorTransport transport, RegexFrameParser parser, StabilityDetector stability, string source, CancellationToken stop)
    {
        var splitter = new FrameSplitter(_settings.Parser.FrameTerminator);
        var buffer = new byte[1024];
        var lastFrameTicks = _time.GetUtcNow().UtcTicks;
        var noDataTimeout = TimeSpan.FromSeconds(_settings.NoDataTimeoutSeconds);

        using var connection = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var watchdog = _time.CreateTimer(
            _ =>
            {
                var silence = TimeSpan.FromTicks(_time.GetUtcNow().UtcTicks - Interlocked.Read(ref lastFrameTicks));
                if (silence > noDataTimeout * 3)
                {
                    connection.Cancel(); // half-open or dead link: reconnect
                }
                else if (silence > noDataTimeout && Current.State == IndicatorState.Receiving)
                {
                    Publish(Current with { State = IndicatorState.NoData, IsStable = false, Message = $"No valid data from {source}." });
                }
            },
            null,
            TimeSpan.FromMilliseconds(250),
            TimeSpan.FromMilliseconds(250));

        var poller = StartPolling(transport, connection);
        try
        {
            while (true)
            {
                int read;
                try
                {
                    read = await transport.ReadAsync(buffer, connection.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    throw new TimeoutException($"No data from {source} for {noDataTimeout.TotalSeconds * 3:0} s.");
                }

                if (read == 0)
                {
                    return;
                }

                RecordRaw(source, buffer.AsSpan(0, read));
                ProcessFrames(splitter, parser, stability, source, buffer.AsSpan(0, read), ref lastFrameTicks);
            }
        }
        finally
        {
            await connection.CancelAsync().ConfigureAwait(false);
            await poller.ConfigureAwait(false);
        }
    }

    /// <summary>The most recent raw chunks received (newest last), for the diagnostics view.</summary>
    public IReadOnlyList<RawChunk> RecentRaw
    {
        get
        {
            lock (_raw)
            {
                return _raw.ToList();
            }
        }
    }

    private const int RawHistory = 60;
    private readonly Queue<RawChunk> _raw = new();

    private void RecordRaw(string source, ReadOnlySpan<byte> bytes)
    {
        var hex = Convert.ToHexString(bytes);
        var spaced = string.Join(' ', Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2)));
        var printable = new string(System.Text.Encoding.Latin1.GetString(bytes).Select(c => c is >= ' ' and <= '~' ? c : '.').ToArray());
        lock (_raw)
        {
            _raw.Enqueue(new RawChunk(_time.GetUtcNow(), source, spaced, printable));
            while (_raw.Count > RawHistory)
            {
                _raw.Dequeue();
            }
        }
    }

    /// <summary>Demand-mode indicators: send the configured request on an interval while connected.</summary>
    private Task StartPolling(IIndicatorTransport transport, CancellationTokenSource connection)
    {
        if (string.IsNullOrEmpty(_settings.PollCommand))
        {
            return Task.CompletedTask;
        }

        var command = System.Text.Encoding.Latin1.GetBytes(System.Text.RegularExpressions.Regex.Unescape(_settings.PollCommand));
        var interval = TimeSpan.FromMilliseconds(_settings.PollIntervalMilliseconds);
        var token = connection.Token;
        return Task.Run(
            async () =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        await transport.WriteAsync(command, token).ConfigureAwait(false);
                        await Task.Delay(interval, _time, token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                }
#pragma warning disable CA1031 // A failed write means the link is gone: end this connection and reconnect.
                catch (Exception)
#pragma warning restore CA1031
                {
                    await connection.CancelAsync().ConfigureAwait(false);
                }
            },
            CancellationToken.None);
    }

    private void ProcessFrames(FrameSplitter splitter, RegexFrameParser parser, StabilityDetector stability, string source, ReadOnlySpan<byte> bytes, ref long lastFrameTicks)
    {
        {
            foreach (var frame in splitter.Push(bytes))
            {
                if (!parser.TryParse(frame, out var reading))
                {
                    LogUnparsedFrame(frame);
                    continue;
                }

                var now = _time.GetUtcNow();
                Interlocked.Exchange(ref lastFrameTicks, now.UtcTicks);
                var stable = stability.Add(reading, now);
                Publish(new LiveWeight(IndicatorState.Receiving, reading.Kilograms, stable, now, null, source));
            }
        }
    }

    private void Publish(LiveWeight value)
    {
        lock (_gate)
        {
            if (_current == value)
            {
                return;
            }

            _current = value;
        }

        Changed?.Invoke(this, value);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Indicator connected: {Source}")]
    private partial void LogConnected(string source);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Indicator connection {Source} failed; retrying in {BackoffSeconds} s")]
    private partial void LogConnectionFailed(Exception exception, string source, double backoffSeconds);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Unrecognised indicator frame: {Frame}")]
    private partial void LogUnparsedFrame(string frame);
}

public static class HardwareServiceCollectionExtensions
{
    public static IServiceCollection AddWeighbridgeHardware(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<SimulatedWeighbridge>();
        services.AddSingleton<IIndicatorTransportFactory, IndicatorTransportFactory>();
        services.AddSingleton<IndicatorMonitor>();
        services.AddSingleton<IndicatorAutoDetector>();
        return services;
    }
}
