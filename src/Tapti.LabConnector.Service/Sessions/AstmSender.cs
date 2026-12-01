using Tapti.LabConnector.Core.Astm;

namespace Tapti.LabConnector.Service.Sessions;

/// <summary>The connection as the sender sees it; the session shares one outstanding read with it.</summary>
public interface IAstmLink
{
    Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct);

    /// <summary>The next bytes received; an empty array when the peer closed the link; null when nothing arrived within <paramref name="timeout"/>.</summary>
    Task<byte[]?> ReadAsync(TimeSpan timeout, CancellationToken ct);
}

public enum AstmSendOutcome
{
    /// <summary>Every frame was acknowledged and EOT sent.</summary>
    Sent,

    /// <summary>The analyzer answered our ENQ with its own ENQ: it wants to send, and it has priority. Nothing was sent.</summary>
    Contention,

    /// <summary>The analyzer answered our ENQ with NAK (busy). Nothing was sent.</summary>
    Busy,

    /// <summary>No ACK/NAK within <see cref="AstmSender.AckTimeout"/>; the transfer was ended with EOT.</summary>
    Timeout,

    /// <summary>One frame was refused <see cref="AstmSender.MaxNaksPerFrame"/> times; the transfer was ended with EOT.</summary>
    NakLimit,

    /// <summary>The analyzer closed the connection.</summary>
    Closed,
}

/// <param name="Outcome">What happened.</param>
/// <param name="Unconsumed">
/// Bytes read but not meant for the sender (for <see cref="AstmSendOutcome.Contention"/> they start
/// with the analyzer's ENQ). The session feeds them to its receiver.
/// </param>
public sealed record AstmSendResult(AstmSendOutcome Outcome, byte[] Unconsumed);

/// <summary>
/// The host's side of an ASTM E1381 transfer (Sysmex Rev6 timing): ENQ, frames (resent on NAK),
/// EOT. ACK expected within 15 s; a frame refused 6 times ends the transfer. On ENQ contention
/// the host yields: it returns <see cref="AstmSendOutcome.Contention"/> without sending anything,
/// and the caller receives the analyzer's message before trying again.
/// </summary>
public static class AstmSender
{
    public static readonly TimeSpan AckTimeout = TimeSpan.FromSeconds(15);

    public const int MaxNaksPerFrame = 6;

    public static async Task<AstmSendResult> SendAsync(IAstmLink link, IReadOnlyList<string> records, TimeProvider time, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(time);
        var frames = AstmFrameBuilder.Build(records);

        await link.WriteAsync(new[] { AstmControl.ENQ }, ct).ConfigureAwait(false);
        var reply = await ReadReplyAsync(link, time, ct).ConfigureAwait(false);
        switch (reply.Byte)
        {
            case AstmControl.ACK:
                break;
            case AstmControl.ENQ:
                // Contention: the analyzer has priority; hand its ENQ (and what followed) to the receiver.
                return new AstmSendResult(AstmSendOutcome.Contention, reply.Rest);
            case AstmControl.NAK:
                return new AstmSendResult(AstmSendOutcome.Busy, reply.Rest);
            default:
                return await EndAsync(link, reply, ct).ConfigureAwait(false);
        }

        foreach (var frame in frames)
        {
            var naks = 0;
            while (true)
            {
                await link.WriteAsync(frame, ct).ConfigureAwait(false);
                reply = await ReadReplyAsync(link, time, ct).ConfigureAwait(false);
                if (reply.Byte is AstmControl.ACK or AstmControl.EOT)
                {
                    // EOT in place of ACK is the receiver's interrupt request; the frame was accepted.
                    break;
                }
                if (reply.Byte != AstmControl.NAK)
                {
                    return await EndAsync(link, reply, ct).ConfigureAwait(false);
                }
                if (++naks >= MaxNaksPerFrame)
                {
                    await link.WriteAsync(new[] { AstmControl.EOT }, ct).ConfigureAwait(false);
                    return new AstmSendResult(AstmSendOutcome.NakLimit, reply.Rest);
                }
            }
        }

        await link.WriteAsync(new[] { AstmControl.EOT }, ct).ConfigureAwait(false);
        return new AstmSendResult(AstmSendOutcome.Sent, reply.Rest);
    }

    private const int TimedOut = -1;
    private const int ClosedByPeer = -2;

    private static async Task<AstmSendResult> EndAsync(IAstmLink link, Reply reply, CancellationToken ct)
    {
        if (reply.Byte == ClosedByPeer)
        {
            return new AstmSendResult(AstmSendOutcome.Closed, []);
        }
        await link.WriteAsync(new[] { AstmControl.EOT }, ct).ConfigureAwait(false);
        return new AstmSendResult(AstmSendOutcome.Timeout, reply.Rest);
    }

    /// <summary>The next ACK, NAK, ENQ or EOT (other bytes are line noise), within <see cref="AckTimeout"/> in total.</summary>
    private static async Task<Reply> ReadReplyAsync(IAstmLink link, TimeProvider time, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        while (true)
        {
            var remaining = AckTimeout - time.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                return new Reply(TimedOut, []);
            }
            var chunk = await link.ReadAsync(remaining, ct).ConfigureAwait(false);
            if (chunk is null)
            {
                return new Reply(TimedOut, []);
            }
            if (chunk.Length == 0)
            {
                return new Reply(ClosedByPeer, []);
            }
            for (var i = 0; i < chunk.Length; i++)
            {
                var b = chunk[i];
                if (b is AstmControl.ACK or AstmControl.NAK or AstmControl.EOT)
                {
                    return new Reply(b, chunk[(i + 1)..]);
                }
                if (b == AstmControl.ENQ)
                {
                    return new Reply(b, chunk[i..]); // the receiver needs the ENQ itself
                }
            }
        }
    }

    private readonly record struct Reply(int Byte, byte[] Rest);
}
