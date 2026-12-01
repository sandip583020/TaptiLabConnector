using System.Text;

namespace Tapti.LabConnector.Core.Astm;

/// <summary>Builds ASTM E1381 frames from records (used by the simulator and tests).</summary>
public static class AstmFrameBuilder
{
    private static readonly Encoding TextEncoding = Encoding.Latin1;

    /// <summary>
    /// Each record gets a trailing CR and is split into chunks of at most
    /// <paramref name="maxTextPerFrame"/> characters: ETB on every chunk but the last, ETX on the
    /// last. Frame numbers run 1..7, 0, 1… continuing across records.
    /// </summary>
    public static IReadOnlyList<byte[]> Build(IReadOnlyList<string> records, int maxTextPerFrame = 240)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (maxTextPerFrame <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTextPerFrame), "Frame text size must be positive.");
        }

        var frames = new List<byte[]>();
        var frameNumber = 1;
        foreach (var record in records)
        {
            var text = record + "\r";
            for (var offset = 0; offset < text.Length; offset += maxTextPerFrame)
            {
                var length = Math.Min(maxTextPerFrame, text.Length - offset);
                var isLast = offset + length >= text.Length;
                frames.Add(BuildFrame(frameNumber, text.AsSpan(offset, length), isLast));
                frameNumber = (frameNumber + 1) % 8;
            }
        }
        return frames;
    }

    private static byte[] BuildFrame(int frameNumber, ReadOnlySpan<char> text, bool isLast)
    {
        var textBytes = TextEncoding.GetBytes(text.ToArray());
        var frame = new byte[textBytes.Length + 7];
        frame[0] = AstmControl.STX;
        frame[1] = (byte)('0' + frameNumber);
        textBytes.CopyTo(frame, 2);
        var terminatorIndex = 2 + textBytes.Length;
        frame[terminatorIndex] = isLast ? AstmControl.ETX : AstmControl.ETB;
        var checksum = AstmChecksum.Compute(frame.AsSpan(1, terminatorIndex));
        frame[terminatorIndex + 1] = (byte)checksum[0];
        frame[terminatorIndex + 2] = (byte)checksum[1];
        frame[terminatorIndex + 3] = AstmControl.CR;
        frame[terminatorIndex + 4] = AstmControl.LF;
        return frame;
    }
}
