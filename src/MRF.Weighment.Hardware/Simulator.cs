using System.Globalization;
using System.Text;

namespace MRF.Weighment.Hardware;

/// <summary>
/// A simulated weighbridge for development, testing and operator training. Set
/// <see cref="TargetKilograms"/> (a vehicle driving on or off) and the reading moves towards it
/// with realistic swing, then settles. Readings are quantized to <see cref="DivisionKilograms"/>
/// like a real indicator. It is never used unless a site is explicitly configured for it.
/// </summary>
public sealed class SimulatedWeighbridge
{
    private readonly Lock _gate = new();
    private readonly Random _random;
    private decimal _target;
    private decimal _current;

    public SimulatedWeighbridge()
        : this(new Random())
    {
    }

    internal SimulatedWeighbridge(Random random)
    {
        _random = random;
    }

    public decimal DivisionKilograms { get; init; } = 10m;

    /// <summary>Interval between frames sent by the simulated indicator.</summary>
    public TimeSpan FrameInterval { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Demand mode: like indicators set to print/demand output, a frame is sent only after a
    /// request is received. <see cref="AcceptedPoll"/> is the request it answers to.
    /// </summary>
    public bool DemandMode { get; set; }

    public string AcceptedPoll { get; set; } = "P\r\n";

    /// <summary>Requests received (for tests and diagnostics).</summary>
    public int PollsReceived => Volatile.Read(ref _pollsReceived);

    private int _pollsReceived;

    internal void CountPoll() => Interlocked.Increment(ref _pollsReceived);

    public decimal TargetKilograms
    {
        get
        {
            lock (_gate)
            {
                return _target;
            }
        }

        set
        {
            lock (_gate)
            {
                _target = value;
            }
        }
    }

    /// <summary>Jump straight to the target (no settling); used by tests.</summary>
    public void SettleImmediately()
    {
        lock (_gate)
        {
            _current = _target;
        }
    }

    /// <summary>Advances one frame and returns its text, e.g. "ST,GS,+0024560.0kg".</summary>
    public string NextFrame()
    {
        lock (_gate)
        {
            var difference = _target - _current;
            bool moving;
            if (Math.Abs(difference) > DivisionKilograms * 2)
            {
                // Approach the target quickly, overshooting a little like a real platform.
#pragma warning disable CA5394 // Not security-sensitive: simulated sensor noise.
                var swing = (decimal)(_random.NextDouble() - 0.5) * Math.Min(Math.Abs(difference) * 0.2m, 400m);
#pragma warning restore CA5394
                _current += (difference * 0.45m) + swing;
                moving = true;
            }
            else
            {
                _current = _target;
                moving = false;
            }

            var quantized = Math.Round(_current / DivisionKilograms, MidpointRounding.AwayFromZero) * DivisionKilograms;
            var status = moving ? "US" : "ST";
            var sign = quantized < 0 ? "-" : "+";
            return string.Create(CultureInfo.InvariantCulture, $"{status},GS,{sign}{Math.Abs(quantized):0000000.0}kg");
        }
    }
}

/// <summary>Streams simulator frames through the same splitter/parser path as real hardware.</summary>
public sealed class SimulatorTransport : IIndicatorTransport
{
    private readonly SimulatedWeighbridge _weighbridge;
    private readonly SemaphoreSlim _requests = new(0);
    private byte[] _pending = [];
    private int _offset;

    public SimulatorTransport(SimulatedWeighbridge weighbridge)
    {
        _weighbridge = weighbridge;
    }

    public string Description => _weighbridge.DemandMode ? "Simulator (demand mode)" : "Simulator";

    public Task OpenAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var text = Encoding.Latin1.GetString(data.Span);
        _weighbridge.CountPoll();
        if (text == _weighbridge.AcceptedPoll)
        {
            _requests.Release();
        }

        return ValueTask.CompletedTask;
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (_offset >= _pending.Length)
        {
            if (_weighbridge.DemandMode)
            {
                await _requests.WaitAsync(cancellationToken).ConfigureAwait(false); // silent until asked
            }
            else
            {
                await Task.Delay(_weighbridge.FrameInterval, cancellationToken).ConfigureAwait(false);
            }

            _pending = Encoding.Latin1.GetBytes(_weighbridge.NextFrame() + "\r\n");
            _offset = 0;
        }

        var count = Math.Min(buffer.Length, _pending.Length - _offset);
        _pending.AsMemory(_offset, count).CopyTo(buffer);
        _offset += count;
        return count;
    }

    public ValueTask DisposeAsync()
    {
        _requests.Dispose();
        return ValueTask.CompletedTask;
    }
}
