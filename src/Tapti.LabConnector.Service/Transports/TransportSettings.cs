namespace Tapti.LabConnector.Service.Transports;

/// <summary>
/// How a machine is wired (values as HMS sends them). Record equality decides whether a config
/// change needs the machine's link restarted.
/// </summary>
public sealed record TransportSettings(
    string ConnectionType,
    int? ListenPort,
    string? AllowedPeerIP,
    string? ComPort,
    int? BaudRate,
    int? DataBits,
    string? Parity,
    int? StopBits)
{
    public const string Lan = "Lan";
    public const string Serial = "Serial";

    public bool IsLan => string.Equals(ConnectionType, Lan, StringComparison.OrdinalIgnoreCase);

    public bool IsSerial => string.Equals(ConnectionType, Serial, StringComparison.OrdinalIgnoreCase);
}
