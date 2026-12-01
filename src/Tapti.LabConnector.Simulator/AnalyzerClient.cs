using System.Text;
using Tapti.LabConnector.Core.Astm;

namespace Tapti.LabConnector.Simulator;

public enum SendOutcome
{
    /// <summary>Every frame was acknowledged and EOT sent.</summary>
    Sent,

    /// <summary>A frame was refused more than <see cref="AnalyzerOptions.MaxResends"/> times.</summary>
    NakLimit,

    /// <summary>The host did not answer in time.</summary>
    Timeout,

    /// <summary>The host closed the connection.</summary>
    ConnectionClosed,
}

/// <param name="Frames">Frames delivered (resends not counted).</param>
/// <param name="Resends">Frames sent again after a NAK.</param>
public sealed record SendResult(SendOutcome Outcome, string Message, int Frames, int Resends);

/// <param name="FrameSize">Text characters per frame (ASTM E1381 maximum 240).</param>
/// <param name="CorruptChecksumOnce">Send the first frame once with a wrong checksum (tests the host's NAK path).</param>
/// <param name="AckTimeout">How long to wait for each ACK/NAK; 15 s (ASTM E1381) when null.</param>
/// <param name="MaxResends">Resends of one frame after NAKs before giving up (ASTM: 6).</param>
public sealed record AnalyzerOptions(int FrameSize = 240, bool CorruptChecksumOnce = false, TimeSpan? AckTimeout = null, int MaxResends = 6);

/// <summary>Plays the analyzer side of ASTM E1381: ENQ, frames with ACK/NAK handling, EOT.</summary>
public static class AnalyzerClient
{
    public static readonly TimeSpan DefaultAckTimeout = TimeSpan.FromSeconds(15);

    public static async Task<SendResult> SendAsync(Stream stream, IReadOnlyList<string> records, AnalyzerOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(options);
        var ackTimeout = options.AckTimeout ?? DefaultAckTimeout;
        var frames = AstmFrameBuilder.Build(records, options.FrameSize);
        var corruptPending = options.CorruptChecksumOnce;
        var resends = 0;

        await WriteAsync(stream, [AstmControl.ENQ], ct).ConfigureAwait(false);
        var reply = await ReadReplyAsync(stream, ackTimeout, ct).ConfigureAwait(false);
        if (reply != AstmControl.ACK)
        {
            return await FailAsync(stream, reply, "the transfer request (ENQ)", 0, 0, ct).ConfigureAwait(false);
        }

        for (var index = 0; index < frames.Count; index++)
        {
            var sendsOfThisFrame = 0;
            while (true)
            {
                var frame = frames[index];
                if (corruptPending)
                {
                    frame = CorruptChecksum(frame);
                    corruptPending = false;
                }

                await WriteAsync(stream, frame, ct).ConfigureAwait(false);
                reply = await ReadReplyAsync(stream, ackTimeout, ct).ConfigureAwait(false);
                if (reply == AstmControl.ACK)
                {
                    break;
                }
                if (reply != AstmControl.NAK)
                {
                    return await FailAsync(stream, reply, $"frame {index + 1} of {frames.Count}", index, resends, ct).ConfigureAwait(false);
                }

                if (sendsOfThisFrame == options.MaxResends)
                {
                    await TryWriteEotAsync(stream, ct).ConfigureAwait(false);
                    return new SendResult(SendOutcome.NakLimit,
                        $"The host refused frame {index + 1} of {frames.Count} {options.MaxResends + 1} times; transfer abandoned", index, resends);
                }
                sendsOfThisFrame++;
                resends++;
            }
        }

        await WriteAsync(stream, [AstmControl.EOT], ct).ConfigureAwait(false);
        return new SendResult(SendOutcome.Sent, $"{frames.Count} frames sent, {resends} resent", frames.Count, resends);
    }

    private static async Task<SendResult> FailAsync(Stream stream, int reply, string what, int frames, int resends, CancellationToken ct)
    {
        switch (reply)
        {
            case ReplyTimeout:
                await TryWriteEotAsync(stream, ct).ConfigureAwait(false);
                return new SendResult(SendOutcome.Timeout, $"No answer from the host to {what}", frames, resends);
            case ReplyClosed:
                return new SendResult(SendOutcome.ConnectionClosed, $"The host closed the connection after {what}", frames, resends);
            default:
                // A NAK to ENQ means "busy"; anything else is a protocol error. Either way: give up.
                await TryWriteEotAsync(stream, ct).ConfigureAwait(false);
                return new SendResult(SendOutcome.NakLimit, $"The host answered {what} with 0x{reply:X2} instead of ACK", frames, resends);
        }
    }

    private const int ReplyTimeout = -1;
    private const int ReplyClosed = -2;

    /// <summary>Next ACK/NAK/EOT byte (other bytes are ignored); <see cref="ReplyTimeout"/> or <see cref="ReplyClosed"/>.</summary>
    private static async Task<int> ReadReplyAsync(Stream stream, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var buffer = new byte[1];
        try
        {
            while (true)
            {
                var n = await stream.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    return ReplyClosed;
                }
                if (buffer[0] is AstmControl.ACK or AstmControl.NAK or AstmControl.EOT)
                {
                    return buffer[0];
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ReplyTimeout;
        }
        catch (IOException)
        {
            return ReplyClosed;
        }
    }

    private static byte[] CorruptChecksum(byte[] frame)
    {
        var copy = (byte[])frame.Clone();
        var index = copy.Length - 4; // first checksum character
        copy[index] = copy[index] == (byte)'0' ? (byte)'1' : (byte)'0';
        return copy;
    }

    private static async Task WriteAsync(Stream stream, byte[] data, CancellationToken ct)
    {
        await stream.WriteAsync(data, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task TryWriteEotAsync(Stream stream, CancellationToken ct)
    {
        try
        {
            await WriteAsync(stream, [AstmControl.EOT], ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The link is already gone; nothing to end.
        }
    }
}

/// <summary>Reads a sample <c>.astm</c> file: one record per line (CR, LF or CRLF), empty lines dropped.</summary>
public static class SampleFile
{
    public static IReadOnlyList<string> ReadRecords(string path)
    {
        var text = File.ReadAllText(path, Encoding.Latin1);
        return text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }
}
