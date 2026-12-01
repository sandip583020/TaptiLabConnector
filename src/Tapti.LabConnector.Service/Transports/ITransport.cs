namespace Tapti.LabConnector.Service.Transports;

/// <summary>A link to one analyzer (LAN listener or serial port).</summary>
public interface ITransport
{
    /// <summary>
    /// Runs until <paramref name="ct"/> is cancelled, handing every accepted connection to
    /// <paramref name="onConnection"/> (stream, peer description, connection token). Failures of
    /// the link itself are logged and retried here; the method returns only on cancellation.
    /// </summary>
    Task RunAsync(Func<Stream, string, CancellationToken, Task> onConnection, CancellationToken ct);

    /// <summary>Human description for logs and status, e.g. "LAN port 5000 (only 192.168.1.20)".</summary>
    string Describe();

    /// <summary>
    /// Raised with the peer's IP each time a connection is refused because it is not the allowed
    /// address (LAN only; a serial port never refuses).
    /// </summary>
    event Action<string>? PeerRefused
    {
        add { }
        remove { }
    }
}
