using System.IO.Ports;
using System.Net.Sockets;
using System.Text;
using MRF.Weighment.ClientConfiguration;

namespace MRF.Weighment.Hardware;

/// <summary>RS-232 / USB-serial indicator. Not yet validated against physical hardware.</summary>
public sealed class SerialIndicatorTransport : IIndicatorTransport, ISerialLineStatus
{
    private readonly SerialSettings _settings;
    private SerialPort? _port;

    public SerialIndicatorTransport(SerialSettings settings)
    {
        _settings = settings;
    }

    public string Description =>
        $"{_settings.PortName} {_settings.BaudRate} {_settings.DataBits}{_settings.Parity.ToString()[0]}{(_settings.StopBits == SerialStopBits.One ? "1" : _settings.StopBits == SerialStopBits.Two ? "2" : "1.5")}";

    public SerialLines ReadLines()
    {
        var port = _port ?? throw new InvalidOperationException("Port is not open.");
        return new SerialLines(port.CtsHolding, port.DsrHolding, port.CDHolding);
    }

    public Task OpenAsync(CancellationToken cancellationToken)
    {
        _port = new SerialPort(_settings.PortName, _settings.BaudRate, Map(_settings.Parity), _settings.DataBits, Map(_settings.StopBits))
        {
            Handshake = Handshake.None,
            Encoding = Encoding.Latin1,
            ReadTimeout = SerialPort.InfiniteTimeout,
            WriteTimeout = 2000,
        };

        try
        {
            _port.Open();
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException($"{_settings.PortName} is in use by another program. Close any other weighbridge software, terminal program or a second copy of this application, then retry.", ex);
        }
        catch (FileNotFoundException ex)
        {
            throw new IOException($"{_settings.PortName} does not exist on this PC. Check Device Manager > Ports (COM & LPT) for the correct number.", ex);
        }

        // Many USB-serial cables/indicators only transmit once DTR/RTS are raised.
        _port.DtrEnable = _settings.DtrEnable;
        _port.RtsEnable = _settings.RtsEnable;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Waits for data without blocking. The serial stream's own asynchronous read ignores cancellation
    /// while no data arrives (a silent indicator would keep a scan or a stop request waiting forever),
    /// so this checks for available bytes every few milliseconds and honours the token between checks.
    /// </summary>
    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var port = _port ?? throw new InvalidOperationException("Port is not open.");
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!port.IsOpen)
            {
                throw new IOException($"{_settings.PortName} was closed.");
            }

            var available = port.BytesToRead;
            if (available > 0)
            {
                return port.BaseStream.Read(buffer.Span[..Math.Min(available, buffer.Length)]);
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(15);

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) =>
        (_port ?? throw new InvalidOperationException("Port is not open.")).BaseStream.WriteAsync(data, cancellationToken);

    public ValueTask DisposeAsync()
    {
        // Closing the port also unblocks a pending read.
        _port?.Dispose();
        _port = null;
        return ValueTask.CompletedTask;
    }

    private static Parity Map(SerialParity parity) => parity switch
    {
        SerialParity.Odd => Parity.Odd,
        SerialParity.Even => Parity.Even,
        SerialParity.Mark => Parity.Mark,
        SerialParity.Space => Parity.Space,
        _ => Parity.None,
    };

    private static StopBits Map(SerialStopBits stopBits) => stopBits switch
    {
        SerialStopBits.Two => StopBits.Two,
        SerialStopBits.OnePointFive => StopBits.OnePointFive,
        _ => StopBits.One,
    };
}

/// <summary>Indicator (or serial-to-Ethernet converter) streaming frames over TCP.</summary>
public sealed class TcpIndicatorTransport : IIndicatorTransport
{
    private readonly TcpSettings _settings;
    private TcpClient? _client;
    private NetworkStream? _stream;

    public TcpIndicatorTransport(TcpSettings settings)
    {
        _settings = settings;
    }

    public string Description => $"{_settings.Host}:{_settings.Port}";

    public async Task OpenAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(_settings.ConnectTimeoutSeconds));

        _client = new TcpClient { NoDelay = true };
        try
        {
            await _client.ConnectAsync(_settings.Host, _settings.Port, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Could not connect to {Description} within {_settings.ConnectTimeoutSeconds} s.");
        }

        _stream = _client.GetStream();
    }

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
        (_stream ?? throw new InvalidOperationException("Not connected.")).ReadAsync(buffer, cancellationToken);

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) =>
        (_stream ?? throw new InvalidOperationException("Not connected.")).WriteAsync(data, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (_stream is not null)
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }

        _client?.Dispose();
        _stream = null;
        _client = null;
    }
}

public sealed class IndicatorTransportFactory : IIndicatorTransportFactory
{
    private readonly SimulatedWeighbridge _simulator;

    public IndicatorTransportFactory(SimulatedWeighbridge simulator)
    {
        _simulator = simulator;
    }

    public IIndicatorTransport Create(HardwareSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Connection switch
        {
            IndicatorConnection.Simulator => new SimulatorTransport(_simulator),
            IndicatorConnection.Serial => new SerialIndicatorTransport(settings.Serial),
            IndicatorConnection.Tcp => new TcpIndicatorTransport(settings.Tcp),
            _ => throw new InvalidOperationException("No indicator connection is configured."),
        };
    }
}
