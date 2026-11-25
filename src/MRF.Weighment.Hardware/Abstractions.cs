using MRF.Weighment.ClientConfiguration;

namespace MRF.Weighment.Hardware;

public enum IndicatorState
{
    /// <summary>No indicator configured for this site (manual entry only).</summary>
    Disabled = 0,
    Connecting = 1,

    /// <summary>Connected and receiving valid frames.</summary>
    Receiving = 2,

    /// <summary>Connected, but no valid frame within the no-data timeout (cable, indicator output, or format problem).</summary>
    NoData = 3,

    /// <summary>Connection failed or dropped; retrying with backoff.</summary>
    Disconnected = 4,
}

/// <summary>Snapshot of the indicator: latest weight, stability and connection state.</summary>
public sealed record LiveWeight(
    IndicatorState State,
    decimal? Kilograms,
    bool IsStable,
    DateTimeOffset? LastReadingUtc,
    string? Message,
    string Source)
{
    public static LiveWeight Disabled { get; } = new(IndicatorState.Disabled, null, false, null, "No indicator configured", "None");
}

/// <summary>A byte stream from an indicator (COM port, TCP socket, simulator).</summary>
public interface IIndicatorTransport : IAsyncDisposable
{
    /// <summary>Human-readable endpoint, e.g. "COM3 9600 8N1" or "192.168.1.50:4001".</summary>
    string Description { get; }

    Task OpenAsync(CancellationToken cancellationToken);

    /// <summary>Reads available bytes; returns 0 when the connection is closed.</summary>
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken);

    /// <summary>Sends bytes to the indicator (poll/request commands).</summary>
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken);
}

/// <summary>A chunk of raw bytes as received, for the diagnostics view (like the WSMS agent's raw log).</summary>
public sealed record RawChunk(DateTimeOffset AtUtc, string Source, string Hex, string Printable);

public interface IIndicatorTransportFactory
{
    IIndicatorTransport Create(HardwareSettings settings);
}

/// <summary>A weight decoded from one frame, in kilograms.</summary>
public readonly record struct ParsedReading(decimal Kilograms, bool? IndicatorStable);
