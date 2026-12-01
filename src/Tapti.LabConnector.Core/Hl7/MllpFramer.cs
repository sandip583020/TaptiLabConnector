using System.Text;

namespace Tapti.LabConnector.Core.Hl7;

/// <summary>What the session must do in response to bytes received by <see cref="MllpFramer"/>, in order.</summary>
public abstract record MllpAction
{
    private MllpAction()
    {
    }

    /// <summary>Write these bytes (an MLLP-framed ACK) to the analyzer.</summary>
    public sealed record SendBytes(byte[] Data) : MllpAction;

    /// <summary>
    /// A complete HL7 message arrived. Nothing is acknowledged yet: the session stores it, then calls
    /// <see cref="MllpFramer.ConfirmStored"/> (ACK AA) or <see cref="MllpFramer.RejectStored"/> (no ACK).
    /// </summary>
    public sealed record MessageReady(string RawText, Hl7Header Header) : MllpAction;

    /// <summary>
    /// Bytes were dropped; nothing is stored or acknowledged. <paramref name="MessageLost"/>: a complete
    /// message arrived but cannot be kept (too large) — the session counts it in the status file.
    /// </summary>
    public sealed record Discarded(string Reason, bool MessageLost = false) : MllpAction;
}

/// <summary>
/// HL7 Minimal Lower Layer Protocol receiver (pure — no I/O, no clock): blocks are
/// <c>VT (0x0B) message FS (0x1C) CR (0x0D)</c>. The caller feeds bytes and ticks and executes the
/// returned actions in order.
/// </summary>
/// <remarks>
/// <para><b>Store before ACK</b> (same rule as the ASTM receiver). A completed block returns only
/// <see cref="MllpAction.MessageReady"/>; the session stores it and then calls
/// <see cref="ConfirmStored"/> (returns the AA ACK) or <see cref="RejectStored"/> (returns nothing: the
/// session closes the connection so the analyzer's own ACK timeout makes it resend). While a store is
/// pending, incoming bytes are buffered (up to 1 MiB, beyond that they are dropped and reported) and
/// processed, in order, right after the ACK — so two messages in one read are each acknowledged once, in
/// order, and a block split across reads is joined.</para>
/// <para><b>Images and size.</b> OBX segments of value type ED (histogram / scattergram images) are removed
/// before the size check — HMS ignores them. A message still larger than the HMS limit is discarded
/// without a reply (<see cref="MllpAction.Discarded"/> with MessageLost); an AE would only make the
/// analyzer resend the same message. A block of more than <see cref="MaxBlockBytes"/> raw bytes is not
/// even read to the end.</para>
/// <para>Bytes outside a block (line noise, stray CR/LF) are ignored. A VT inside a block restarts the
/// block. A block whose text is not an HL7 message (no MSH) is discarded without a reply. A block that
/// receives no byte for the idle timeout is discarded (the analyzer resends it when no ACK came).</para>
/// <para>Text is decoded as UTF-8 when the block is valid UTF-8 (Mindray "UNICODE"), else as ISO-8859-1 so
/// every byte maps to one character. rawText = segments joined with CR, empty lines removed; its limit is
/// measured in UTF-8 bytes, as HMS measures it.</para>
/// </remarks>
public sealed class MllpFramer
{
    public const byte VT = 0x0B;
    public const byte FS = 0x1C;
    public const byte CR = 0x0D;

    /// <summary>256 KiB, the HMS limit for one rawText.</summary>
    public const int DefaultMaxMessageBytes = 262_144;

    /// <summary>Raw block limit (images included) before anything is removed.</summary>
    public const int MaxBlockBytes = 8 * 1024 * 1024;

    public const string IdleReason = "Timed out in the middle of a message; the incomplete message was discarded";
    public const string RestartedReason = "Analyzer restarted the message; the incomplete one was discarded";
    public const string NotHl7Reason = "Received a block that is not an HL7 message (no MSH segment); discarded";
    public const string PendingOverflowReason = "The analyzer sent more than 1 MiB while a message was being stored; those bytes were dropped and the analyzer will resend them";

    private const int MaxBufferedBytesWhilePending = 1024 * 1024;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly TimeSpan _idleTimeout;
    private readonly int _maxMessageBytes;
    private readonly List<byte> _block = new();
    private readonly Queue<(byte[] Data, DateTime Now)> _buffered = new();
    private int _bufferedBytes;
    private bool _inBlock;
    private bool _overflowed;
    private bool _skipCr;
    private DateTime _lastByteAt;
    private long _ackCounter;
    private Pending? _pending;

    public MllpFramer(TimeSpan idleTimeout, int maxMessageBytes = DefaultMaxMessageBytes)
    {
        if (idleTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(idleTimeout), "Idle timeout must be positive.");
        }
        if (maxMessageBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxMessageBytes), "Maximum message size must be positive.");
        }
        _idleTimeout = idleTimeout;
        _maxMessageBytes = maxMessageBytes;
    }

    /// <summary>True between a MessageReady and the matching Confirm/RejectStored.</summary>
    public bool IsAwaitingStore => _pending is not null;

    /// <summary>True while part of a message has arrived.</summary>
    public bool IsReceiving => _inBlock;

    public static string TooLargeReason(int maxMessageBytes) =>
        $"Message larger than {maxMessageBytes} bytes even without its images; discarded and not acknowledged";

    public IReadOnlyList<MllpAction> OnBytes(ReadOnlySpan<byte> data, DateTime now)
    {
        var actions = new List<MllpAction>();
        if (_pending is not null)
        {
            Buffer(data, now, actions);
            return actions;
        }
        Process(data, now, actions);
        return actions;
    }

    public IReadOnlyList<MllpAction> OnTick(DateTime now)
    {
        var actions = new List<MllpAction>();
        if (_pending is null && _inBlock && now - _lastByteAt >= _idleTimeout)
        {
            ResetBlock();
            actions.Add(new MllpAction.Discarded(IdleReason));
        }
        return actions;
    }

    /// <summary>The message from the last MessageReady is stored (or deliberately not needed): returns the AA ACK, then the results of bytes buffered meanwhile.</summary>
    public IReadOnlyList<MllpAction> ConfirmStored(DateTime now)
    {
        var pending = _pending ?? throw new InvalidOperationException("No received message is waiting for a store confirmation.");
        _pending = null;
        var id = (++_ackCounter).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var actions = new List<MllpAction> { new MllpAction.SendBytes(Frame(Hl7Ack.Build(pending.Header, id, now), pending.Encoding)) };
        DrainBuffered(actions);
        return actions;
    }

    /// <summary>
    /// Storing failed: nothing is acknowledged and everything received after the message is dropped. The
    /// session closes the connection; the analyzer, having no ACK, resends the message (confirm on site).
    /// </summary>
    public IReadOnlyList<MllpAction> RejectStored()
    {
        if (_pending is null)
        {
            throw new InvalidOperationException("No received message is waiting for a store confirmation.");
        }
        _pending = null;
        _buffered.Clear();
        _bufferedBytes = 0;
        ResetBlock();
        _skipCr = false;
        return Array.Empty<MllpAction>();
    }

    /// <summary>Wraps text in an MLLP block (VT … FS CR).</summary>
    public static byte[] Frame(string text, Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(encoding);
        var body = encoding.GetBytes(text);
        var block = new byte[body.Length + 3];
        block[0] = VT;
        body.CopyTo(block, 1);
        block[^2] = FS;
        block[^1] = CR;
        return block;
    }

    private void Process(ReadOnlySpan<byte> data, DateTime now, List<MllpAction> actions)
    {
        for (var i = 0; i < data.Length; i++)
        {
            if (_pending is not null)
            {
                Buffer(data[i..], now, actions);
                return;
            }
            OnByte(data[i], now, actions);
        }
    }

    private void OnByte(byte b, DateTime now, List<MllpAction> actions)
    {
        if (_skipCr)
        {
            _skipCr = false;
            if (b == CR)
            {
                return;
            }
        }

        if (!_inBlock)
        {
            if (b == VT)
            {
                StartBlock(now);
            }
            return; // anything else between blocks is line noise
        }

        _lastByteAt = now;
        switch (b)
        {
            case VT:
                actions.Add(new MllpAction.Discarded(RestartedReason));
                StartBlock(now);
                return;
            case FS:
                _skipCr = true; // FS CR ends a block; a sender that omits the CR is tolerated
                CompleteBlock(actions);
                return;
        }

        if (_overflowed)
        {
            return;
        }
        _block.Add(b);
        if (_block.Count > MaxBlockBytes)
        {
            _overflowed = true;
            _block.Clear();
        }
    }

    private void CompleteBlock(List<MllpAction> actions)
    {
        var overflowed = _overflowed;
        var bytes = _block.ToArray();
        ResetBlock();

        if (overflowed)
        {
            actions.Add(new MllpAction.Discarded(TooLargeReason(_maxMessageBytes), MessageLost: true));
            return;
        }

        var (text, encoding) = Decode(bytes);
        var segments = text.Split(['\r', '\n']).Where(s => s.Trim().Length > 0).ToList();
        var header = segments.Count > 0 ? Hl7Header.TryParse(segments[0]) : null;
        if (header is null)
        {
            if (segments.Count > 0)
            {
                actions.Add(new MllpAction.Discarded(NotHl7Reason));
            }
            return;
        }

        var raw = string.Join("\r", segments.Where(s => !IsImageSegment(s, header)));
        if (Encoding.UTF8.GetByteCount(raw) > _maxMessageBytes)
        {
            actions.Add(new MllpAction.Discarded(TooLargeReason(_maxMessageBytes), MessageLost: true));
            return;
        }

        _pending = new Pending(header, encoding);
        actions.Add(new MllpAction.MessageReady(raw, header));
    }

    /// <summary>OBX with value type ED (encapsulated data — graph images): HMS ignores them.</summary>
    private static bool IsImageSegment(string segment, Hl7Header header)
    {
        if (!segment.StartsWith("OBX", StringComparison.Ordinal) || segment.Length < 4 || segment[3] != header.FieldSeparator)
        {
            return false;
        }
        var fields = segment.Split(header.FieldSeparator, 4);
        return fields.Length > 2 && fields[2].Trim().Equals("ED", StringComparison.OrdinalIgnoreCase);
    }

    private static (string Text, Encoding Encoding) Decode(byte[] bytes)
    {
        try
        {
            return (StrictUtf8.GetString(bytes), StrictUtf8);
        }
        catch (DecoderFallbackException)
        {
            return (Encoding.Latin1.GetString(bytes), Encoding.Latin1);
        }
    }

    private void StartBlock(DateTime now)
    {
        ResetBlock();
        _inBlock = true;
        _lastByteAt = now;
    }

    private void ResetBlock()
    {
        _inBlock = false;
        _overflowed = false;
        _block.Clear();
    }

    private void Buffer(ReadOnlySpan<byte> data, DateTime now, List<MllpAction> actions)
    {
        if (data.IsEmpty)
        {
            return;
        }
        if (_bufferedBytes + data.Length > MaxBufferedBytesWhilePending)
        {
            actions.Add(new MllpAction.Discarded(PendingOverflowReason));
            return;
        }
        _buffered.Enqueue((data.ToArray(), now));
        _bufferedBytes += data.Length;
    }

    private void DrainBuffered(List<MllpAction> actions)
    {
        var chunks = _buffered.ToArray();
        _buffered.Clear();
        _bufferedBytes = 0;
        foreach (var (data, now) in chunks)
        {
            if (_pending is not null)
            {
                Buffer(data, now, actions);
                continue;
            }
            Process(data, now, actions);
        }
    }

    private sealed record Pending(Hl7Header Header, Encoding Encoding);
}
