namespace Tapti.LabConnector.Core.Messages;

/// <summary>PNG checks for analyzer graphs (spec P5).</summary>
public static class PngFile
{
    private static readonly byte[] Signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    /// <summary>The IEND chunk every complete PNG ends with: length 0, "IEND", CRC AE 42 60 82.</summary>
    private static readonly byte[] IendChunk = { 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82 };

    /// <summary>
    /// True for a whole PNG: the PNG signature first and the IEND chunk last. A file the analyzer is
    /// still writing has the signature but not the IEND chunk yet.
    /// </summary>
    public static bool IsComplete(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= Signature.Length + IendChunk.Length
        && bytes[..Signature.Length].SequenceEqual(Signature)
        && bytes[^IendChunk.Length..].SequenceEqual(IendChunk);
}
