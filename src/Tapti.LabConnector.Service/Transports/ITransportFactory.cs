using Microsoft.Extensions.Logging;

namespace Tapti.LabConnector.Service.Transports;

public interface ITransportFactory
{
    /// <summary>Creates the link for already-validated settings (see <c>MachineHost</c>).</summary>
    ITransport Create(TransportSettings settings, ILogger logger);
}
