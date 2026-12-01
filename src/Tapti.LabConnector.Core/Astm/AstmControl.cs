namespace Tapti.LabConnector.Core.Astm;

/// <summary>ASTM E1381 low-level control characters.</summary>
public static class AstmControl
{
    public const byte ENQ = 0x05;
    public const byte ACK = 0x06;
    public const byte NAK = 0x15;
    public const byte EOT = 0x04;
    public const byte STX = 0x02;
    public const byte ETX = 0x03;
    public const byte ETB = 0x17;
    public const byte CR = 0x0D;
    public const byte LF = 0x0A;
}
