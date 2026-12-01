namespace Tapti.LabConnector.Core.Astm;

/// <summary>ASTM E1381 frame checksum.</summary>
public static class AstmChecksum
{
    /// <summary>
    /// Sum of every byte from the frame number through ETX/ETB (inclusive), modulo 256,
    /// as two uppercase hexadecimal ASCII characters.
    /// </summary>
    public static string Compute(ReadOnlySpan<byte> fromFrameNumberThroughEtxOrEtb)
    {
        var sum = 0;
        foreach (var b in fromFrameNumberThroughEtxOrEtb)
        {
            sum += b;
        }
        return (sum & 0xFF).ToString("X2", System.Globalization.CultureInfo.InvariantCulture);
    }
}
