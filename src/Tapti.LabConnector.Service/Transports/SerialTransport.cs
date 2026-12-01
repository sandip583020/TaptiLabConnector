using System.IO.Ports;
using Microsoft.Extensions.Logging;

namespace Tapti.LabConnector.Service.Transports;

/// <summary>
/// One analyzer on a COM port. The port is reopened every 10 seconds while it cannot be opened
/// (unplugged USB adapter, port held by another program); one log line per state change.
/// </summary>
public sealed class SerialTransport : ITransport
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);

    private readonly string _comPort;
    private readonly int _baudRate;
    private readonly int _dataBits;
    private readonly Parity _parity;
    private readonly StopBits _stopBits;
    private readonly ILogger _logger;

    public SerialTransport(string comPort, int baudRate, int dataBits, Parity parity, StopBits stopBits, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(comPort);
        if (baudRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(baudRate), baudRate, "Baud rate must be positive.");
        }
        if (dataBits is < 5 or > 8)
        {
            throw new ArgumentOutOfRangeException(nameof(dataBits), dataBits, "Data bits must be 5 to 8.");
        }
        if (stopBits == StopBits.None)
        {
            throw new ArgumentOutOfRangeException(nameof(stopBits), stopBits, "Stop bits cannot be None.");
        }
        _comPort = comPort;
        _baudRate = baudRate;
        _dataBits = dataBits;
        _parity = parity;
        _stopBits = stopBits;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Describe() => $"{_comPort} {_baudRate} {_dataBits}{ParityLetter(_parity)}{StopBitsText(_stopBits)}";

    public async Task RunAsync(Func<Stream, string, CancellationToken, Task> onConnection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(onConnection);
        bool? lastOpenSucceeded = null;

        while (!ct.IsCancellationRequested)
        {
            var port = new SerialPort(_comPort, _baudRate, _parity, _dataBits, _stopBits)
            {
                Handshake = Handshake.None,
                ReadTimeout = SerialPort.InfiniteTimeout,
                WriteTimeout = (int)WriteTimeout.TotalMilliseconds,
                // Signal "host ready": several analyzers wait for DTR/RTS before sending.
                DtrEnable = true,
                RtsEnable = true,
            };

            try
            {
                try
                {
                    port.Open();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                {
                    if (lastOpenSucceeded != false)
                    {
                        _logger.LogWarning("Cannot open {ComPort}: {Reason}. Retrying every 10 seconds", _comPort, ex.Message);
                        lastOpenSucceeded = false;
                    }
                    if (!await DelayAsync(ct).ConfigureAwait(false))
                    {
                        return;
                    }
                    continue;
                }

                if (lastOpenSucceeded == false)
                {
                    _logger.LogInformation("{ComPort} is open again ({Settings})", _comPort, Describe());
                }
                else
                {
                    _logger.LogInformation("Listening on {ComPort} ({Settings})", _comPort, Describe());
                }
                lastOpenSucceeded = true;

                try
                {
                    await onConnection(port.BaseStream, _comPort, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ObjectDisposedException or TimeoutException)
                {
                    _logger.LogWarning("{ComPort} stopped working: {Reason}. Reopening in 10 seconds", _comPort, ex.Message);
                }
            }
            finally
            {
                SafeDispose(port);
            }

            // The link ended (port removed or closed); wait before reopening so a dead port cannot spin.
            if (!await DelayAsync(ct).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    /// <summary>Closing a port whose USB adapter was pulled can throw; that must not end the transport.</summary>
    private void SafeDispose(SerialPort port)
    {
        try
        {
            port.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
        {
            _logger.LogDebug("Closing {ComPort} failed: {Reason}", _comPort, ex.Message);
        }
    }

    /// <summary>Accepts HMS values (<c>None</c>, <c>Even</c>, <c>Odd</c>, <c>Mark</c>, <c>Space</c>) or their first letter; empty = None.</summary>
    public static bool TryParseParity(string? value, out Parity parity)
    {
        parity = Parity.None;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var text = value.Trim();
        if (text.Length == 1)
        {
            switch (char.ToUpperInvariant(text[0]))
            {
                case 'N': parity = Parity.None; return true;
                case 'E': parity = Parity.Even; return true;
                case 'O': parity = Parity.Odd; return true;
                case 'M': parity = Parity.Mark; return true;
                case 'S': parity = Parity.Space; return true;
                default: return false;
            }
        }

        return Enum.TryParse(text, ignoreCase: true, out parity) && Enum.IsDefined(parity) && !int.TryParse(text, out _);
    }

    /// <summary>1 or 2; empty = 1.</summary>
    public static bool TryParseStopBits(int? value, out StopBits stopBits)
    {
        switch (value)
        {
            case null or 1:
                stopBits = StopBits.One;
                return true;
            case 2:
                stopBits = StopBits.Two;
                return true;
            default:
                stopBits = StopBits.One;
                return false;
        }
    }

    private static char ParityLetter(Parity parity) => parity switch
    {
        Parity.Even => 'E',
        Parity.Odd => 'O',
        Parity.Mark => 'M',
        Parity.Space => 'S',
        _ => 'N',
    };

    private static string StopBitsText(StopBits stopBits) => stopBits switch
    {
        StopBits.Two => "2",
        StopBits.OnePointFive => "1.5",
        _ => "1",
    };

    private static async Task<bool> DelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(RetryDelay, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
