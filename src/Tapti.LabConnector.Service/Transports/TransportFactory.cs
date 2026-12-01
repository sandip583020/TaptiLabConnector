using System.Net;
using Microsoft.Extensions.Logging;

namespace Tapti.LabConnector.Service.Transports;

public sealed class TransportFactory : ITransportFactory
{
    private const int DefaultBaudRate = 9600;
    private const int DefaultDataBits = 8;

    private readonly IPAddress _bindAddress;

    /// <param name="bindAddress">Address LAN listeners bind to; all interfaces when null.</param>
    public TransportFactory(IPAddress? bindAddress = null)
    {
        _bindAddress = bindAddress ?? IPAddress.Any;
    }

    public ITransport Create(TransportSettings settings, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.IsLan)
        {
            var port = settings.ListenPort ?? throw new ArgumentException("A LAN machine needs a listen port.", nameof(settings));
            return new TcpServerTransport(port, settings.AllowedPeerIP, logger, _bindAddress);
        }

        if (settings.IsSerial)
        {
            if (string.IsNullOrWhiteSpace(settings.ComPort))
            {
                throw new ArgumentException("A serial machine needs a COM port.", nameof(settings));
            }
            if (!SerialTransport.TryParseParity(settings.Parity, out var parity))
            {
                throw new ArgumentException($"Unknown parity '{settings.Parity}'.", nameof(settings));
            }
            if (!SerialTransport.TryParseStopBits(settings.StopBits, out var stopBits))
            {
                throw new ArgumentException($"Unsupported stop bits '{settings.StopBits}'.", nameof(settings));
            }
            return new SerialTransport(
                settings.ComPort.Trim(),
                settings.BaudRate ?? DefaultBaudRate,
                settings.DataBits ?? DefaultDataBits,
                parity,
                stopBits,
                logger);
        }

        throw new ArgumentException($"Unknown connection type '{settings.ConnectionType}'.", nameof(settings));
    }
}
