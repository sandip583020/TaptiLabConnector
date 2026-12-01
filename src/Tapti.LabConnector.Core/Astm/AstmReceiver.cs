using System.Text;

namespace Tapti.LabConnector.Core.Astm;

public enum ReceiverState
{
    Idle,
    Receiving,
}

/// <summary>
/// ASTM E1381 receiver state machine (pure — no I/O, no clock). The caller feeds bytes and
/// periodic ticks and executes the returned actions in order.
/// </summary>
/// <remarks>
/// <para><b>Two-phase store.</b> When a frame completes a message (its L record), the receiver
/// returns only <see cref="ReceiverAction.MessageReady"/> and commits nothing. The session stores
/// the message, then calls <see cref="ConfirmStored"/> (commits the frame and returns the ACK) or
/// <see cref="RejectStored"/> (nothing committed, returns NAK, so the analyzer resends the same
/// frame and the message is offered again). If one frame completes several messages,
/// <see cref="ConfirmStored"/> returns the next <see cref="ReceiverAction.MessageReady"/> until all
/// are confirmed, then the ACK. EOT without an L record works the same way with
/// <see cref="ReceiverAction.MessageCompleted"/>, except that nothing is sent back: confirming
/// returns no action and ends the session.</para>
/// <para><b>Incomplete transfers are never offered.</b> If any frame of the current transfer was
/// refused (NAK) or a store was rejected, an EOT that arrives while records are held returns
/// <see cref="ReceiverAction.Aborted"/> (<see cref="IncompleteTransferReason"/>) and drops them:
/// the analyzer gave up, so those records are a truncated message. MessageCompleted is offered
/// only for an EOT after a transfer in which every frame was acknowledged.</para>
/// <para><b>While a store is pending</b> (<see cref="IsAwaitingStore"/>), incoming bytes are
/// buffered (up to 64 KiB) and processed, in order, right after the ACK/NAK returned by
/// <see cref="ConfirmStored"/> / <see cref="RejectStored"/>; ticks never time the session out.</para>
/// <para>Text is decoded as ISO-8859-1 so every byte maps to exactly one character. rawText =
/// records joined with CR, frame numbers and checksums removed (spec §5). The message limit is
/// measured in UTF-8 bytes of rawText, as HMS measures it.</para>
/// </remarks>
public sealed class AstmReceiver
{
    /// <summary>
    /// The ASTM E1381 frame size: STX + FN + 240 text characters + ETB/ETX + 2 checksum characters + CR + LF.
    /// </summary>
    public const int StandardFrameBytes = 247;

    /// <summary>
    /// The largest frame accepted. Analyzers exceed <see cref="StandardFrameBytes"/> in practice
    /// (the Sysmex XN-L sends its whole order record, 319 bytes, in one frame), so a longer frame is
    /// accepted when its checksum is right; this cap only stops a runaway frame without CR LF.
    /// </summary>
    public const int MaxFrameBytes = 64 * 1024;

    /// <summary>256 KiB, the HMS limit for one rawText.</summary>
    public const int DefaultMaxMessageBytes = 262_144;

    public const string TimeoutReason = "Timed out waiting for the next frame";
    public const string RestartedReason = "Analyzer restarted the transfer";
    public const string IncompleteTransferReason = "Transfer incomplete — the analyzer will resend";
    public const string UnfinishedRecordReason = "Transfer ended in the middle of a record; the incomplete message was discarded";

    /// <summary>
    /// Printable bytes received while idle (no ENQ since) after which the analyzer is judged to be
    /// sending a non-ASTM format (e.g. Sysmex "XN-L series Sysmex Standard"). Line noise never gets
    /// this far; a real result in another format always does.
    /// </summary>
    public const int NonAstmThresholdBytes = 64;

    private const int MinFrameLength = 7; // STX FN ETX C1 C2 CR LF
    private const int MaxBufferedBytesWhilePending = 64 * 1024;
    private static readonly Encoding TextEncoding = Encoding.Latin1;

    private readonly TimeSpan _frameTimeout;
    private readonly int _maxMessageBytes;

    private readonly List<byte> _frame = new(StandardFrameBytes);
    private readonly Queue<(byte[] Data, DateTime Now)> _buffered = new();
    private int _bufferedBytes;

    // Committed state.
    private List<string> _records = new();
    private string _partial = string.Empty;
    private int _recordBytes; // UTF-8 bytes of string.Join("\r", _records)
    private bool _inFrame;
    private bool _overflowed;
    private bool _transferHadNak; // any NAK in this transfer (ENQ..EOT): an EOT then means "incomplete"
    private int _expectedFrameNumber = 1;
    private int? _lastAcceptedFrameNumber;
    private DateTime _timerStart;

    private PendingStore? _pending;
    private string? _lastRefusal;
    private int _idlePrintableBytes; // printable bytes received while idle since the last ENQ
    private bool _nonAstmDetected;
    private bool _nonAstmReported;

    public AstmReceiver(TimeSpan frameTimeout, int maxMessageBytes = DefaultMaxMessageBytes)
    {
        if (frameTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(frameTimeout), "Frame timeout must be positive.");
        }
        if (maxMessageBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxMessageBytes), "Maximum message size must be positive.");
        }
        _frameTimeout = frameTimeout;
        _maxMessageBytes = maxMessageBytes;
    }

    public ReceiverState State { get; private set; } = ReceiverState.Idle;

    /// <summary>True between a MessageReady/MessageCompleted and the matching Confirm/RejectStored.</summary>
    public bool IsAwaitingStore => _pending is not null;

    /// <summary>
    /// True once per receiver (one connection) when <see cref="NonAstmThresholdBytes"/> printable
    /// bytes arrived while idle without an ENQ: the analyzer talks, but not ASTM E1381. Later calls
    /// return false. The bytes themselves are never kept (they may hold patient data).
    /// </summary>
    public bool TakeNonAstmDetected()
    {
        if (!_nonAstmDetected || _nonAstmReported)
        {
            return false;
        }
        _nonAstmReported = true;
        return true;
    }

    /// <summary>
    /// Why the last NAK was sent (checksum, frame number, size), for the session's log; null once
    /// read or when the NAK was already reported (an oversized message). Holds no record text.
    /// </summary>
    public string? TakeLastRefusal()
    {
        var reason = _lastRefusal;
        _lastRefusal = null;
        return reason;
    }

    public IReadOnlyList<ReceiverAction> OnBytes(ReadOnlySpan<byte> data, DateTime now)
    {
        var actions = new List<ReceiverAction>();
        if (_pending is not null)
        {
            Buffer(data, now);
            return actions;
        }

        CheckTimeout(now, actions);
        Process(data, now, actions);
        return actions;
    }

    public IReadOnlyList<ReceiverAction> OnTick(DateTime now)
    {
        var actions = new List<ReceiverAction>();
        if (_pending is null)
        {
            CheckTimeout(now, actions);
        }
        return actions;
    }

    /// <summary>
    /// The message from the last MessageReady/MessageCompleted is safely stored. Returns the next
    /// MessageReady when the same frame carried more messages; otherwise commits and returns the
    /// ACK (nothing for EOT), followed by the results of any bytes buffered meanwhile.
    /// </summary>
    public IReadOnlyList<ReceiverAction> ConfirmStored()
    {
        var pending = _pending ?? throw new InvalidOperationException("No received message is waiting for a store confirmation.");
        var actions = new List<ReceiverAction>();

        if (pending.NextMessage < pending.Messages.Count)
        {
            actions.Add(new ReceiverAction.MessageReady(pending.Messages[pending.NextMessage++]));
            return actions;
        }

        _pending = null;
        if (pending.IsEndOfTransmission)
        {
            Reset();
        }
        else
        {
            _records = pending.Records;
            _partial = pending.Partial;
            _recordBytes = pending.RecordBytes;
            _lastAcceptedFrameNumber = pending.FrameNumber;
            _expectedFrameNumber = (pending.FrameNumber + 1) % 8;
            _timerStart = pending.FrameAt;
            actions.Add(new ReceiverAction.SendByte(AstmControl.ACK));
        }

        DrainBuffered(actions);
        return actions;
    }

    /// <summary>
    /// Storing failed. Nothing is committed: for a frame the NAK makes the analyzer resend it; for
    /// EOT the records stay in the receiver (no reply exists in the protocol).
    /// </summary>
    public IReadOnlyList<ReceiverAction> RejectStored()
    {
        var pending = _pending ?? throw new InvalidOperationException("No received message is waiting for a store confirmation.");
        _pending = null;

        var actions = new List<ReceiverAction>();
        _transferHadNak = true; // a refused store leaves this transfer incomplete unless the frame comes again
        if (!pending.IsEndOfTransmission)
        {
            actions.Add(new ReceiverAction.SendByte(AstmControl.NAK));
        }

        DrainBuffered(actions);
        return actions;
    }

    private void Process(ReadOnlySpan<byte> data, DateTime now, List<ReceiverAction> actions)
    {
        for (var i = 0; i < data.Length; i++)
        {
            if (_pending is not null)
            {
                Buffer(data[i..], now);
                return;
            }
            OnByte(data[i], now, actions);
        }
    }

    private void OnByte(byte b, DateTime now, List<ReceiverAction> actions)
    {
        if (State == ReceiverState.Idle)
        {
            if (b == AstmControl.ENQ)
            {
                _idlePrintableBytes = 0;
                StartSession(now);
                actions.Add(new ReceiverAction.SendByte(AstmControl.ACK));
            }
            else if (b is >= 0x20 and < 0x7F && !_nonAstmDetected && ++_idlePrintableBytes >= NonAstmThresholdBytes)
            {
                _nonAstmDetected = true;
            }
            return; // anything else in Idle is line noise, or a non-ASTM format (TakeNonAstmDetected)
        }

        if (!_inFrame)
        {
            OnControlByte(b, now, actions);
            return;
        }

        switch (b)
        {
            case AstmControl.STX:
                // Truncated frame followed by a new one: drop the fragment, start again.
                BeginFrame(now);
                return;
            case AstmControl.EOT:
            case AstmControl.ENQ:
                // Control characters never occur inside a frame: the sender gave up on it.
                _inFrame = false;
                _frame.Clear();
                OnControlByte(b, now, actions);
                return;
        }

        _frame.Add(b);
        if (b == AstmControl.LF && IsCompleteFrame())
        {
            _inFrame = false;
            OnFrameComplete(now, actions);
        }
        else if (_frame.Count >= MaxFrameBytes)
        {
            _inFrame = false;
            _frame.Clear();
            Nak(actions, $"frame longer than {MaxFrameBytes} bytes without an end");
        }
    }

    private void OnControlByte(byte b, DateTime now, List<ReceiverAction> actions)
    {
        switch (b)
        {
            case AstmControl.STX:
                BeginFrame(now);
                break;
            case AstmControl.EOT:
                OnEndOfTransmission(actions);
                break;
            case AstmControl.ENQ:
                if (!_overflowed && (_records.Count > 0 || _partial.Length > 0))
                {
                    actions.Add(new ReceiverAction.Aborted(RestartedReason));
                }
                StartSession(now);
                actions.Add(new ReceiverAction.SendByte(AstmControl.ACK));
                break;
            default:
                break; // stray byte between frames
        }
    }

    private void OnEndOfTransmission(List<ReceiverAction> actions)
    {
        if (_overflowed)
        {
            Reset(); // already reported when the limit was crossed
            return;
        }

        if (_partial.Length > 0)
        {
            Reset();
            actions.Add(new ReceiverAction.Aborted(UnfinishedRecordReason));
            return;
        }

        if (_transferHadNak && _records.Count > 0)
        {
            // Something in this transfer was refused and the analyzer stopped: what we hold is a
            // truncated message. Never offer it for upload; the analyzer reports it as not sent.
            Reset();
            actions.Add(new ReceiverAction.Aborted(IncompleteTransferReason));
            return;
        }

        if (_records.Count > 0)
        {
            var raw = string.Join("\r", _records);
            _pending = PendingStore.ForEndOfTransmission(raw);
            actions.Add(new ReceiverAction.MessageCompleted(raw));
            return;
        }

        Reset();
    }

    private void OnFrameComplete(DateTime now, List<ReceiverAction> actions)
    {
        var frame = _frame.ToArray();
        _frame.Clear();

        if (_overflowed)
        {
            Nak(actions, reason: null); // the oversized message was reported when the limit was crossed
            return;
        }

        if (!TryParseFrame(frame, out var frameNumber, out var isFinal, out var text, out var invalid))
        {
            Nak(actions, $"{invalid} ({frame.Length} bytes)");
            return;
        }

        if (frameNumber != _expectedFrameNumber)
        {
            // A retransmission of the frame we already accepted (our ACK was lost): ACK and ignore.
            if (_lastAcceptedFrameNumber == frameNumber)
            {
                actions.Add(new ReceiverAction.SendByte(AstmControl.ACK));
            }
            else
            {
                Nak(actions, $"frame number {frameNumber}, expected {_expectedFrameNumber}");
            }
            return;
        }

        // Work out the state after this frame without committing it yet.
        var records = new List<string>(_records);
        var recordBytes = _recordBytes;
        var messages = new List<string>();
        var tooLarge = false;

        var parts = (_partial + text).Split('\r');
        var completeCount = isFinal ? parts.Length : parts.Length - 1;
        var partial = isFinal ? string.Empty : parts[^1];

        for (var i = 0; i < completeCount; i++)
        {
            var record = parts[i];
            if (record.Length == 0)
            {
                continue;
            }

            recordBytes += (records.Count > 0 ? 1 : 0) + Encoding.UTF8.GetByteCount(record);
            records.Add(record);
            if (recordBytes > _maxMessageBytes)
            {
                tooLarge = true;
                break;
            }

            if (record[0] == 'L')
            {
                messages.Add(string.Join("\r", records));
                records = new List<string>();
                recordBytes = 0;
            }
        }

        if (!tooLarge && partial.Length > 0)
        {
            tooLarge = recordBytes + (records.Count > 0 ? 1 : 0) + Encoding.UTF8.GetByteCount(partial) > _maxMessageBytes;
        }

        if (tooLarge)
        {
            // Keep the session, refuse every frame until EOT, report once.
            _overflowed = true;
            _records = new List<string>();
            _partial = string.Empty;
            _recordBytes = 0;
            actions.Add(new ReceiverAction.Aborted($"Message larger than {_maxMessageBytes} bytes; discarded"));
            Nak(actions, reason: null);
            return;
        }

        if (messages.Count == 0)
        {
            _records = records;
            _partial = partial;
            _recordBytes = recordBytes;
            _lastAcceptedFrameNumber = frameNumber;
            _expectedFrameNumber = (frameNumber + 1) % 8;
            _timerStart = now;
            actions.Add(new ReceiverAction.SendByte(AstmControl.ACK));
            return;
        }

        _pending = new PendingStore(messages, records, partial, recordBytes, frameNumber, now, IsEndOfTransmission: false)
        {
            NextMessage = 1,
        };
        actions.Add(new ReceiverAction.MessageReady(messages[0]));
    }

    private bool IsCompleteFrame()
    {
        // A frame ends only on CR LF that follows ETX/ETB and two checksum characters;
        // an LF anywhere else is frame text.
        var n = _frame.Count;
        return n >= MinFrameLength
            && _frame[n - 2] == AstmControl.CR
            && (_frame[n - 5] == AstmControl.ETX || _frame[n - 5] == AstmControl.ETB)
            && IsHexDigit(_frame[n - 4])
            && IsHexDigit(_frame[n - 3]);
    }

    private static bool IsHexDigit(byte b) =>
        b is >= (byte)'0' and <= (byte)'9' or >= (byte)'A' and <= (byte)'F' or >= (byte)'a' and <= (byte)'f';

    private static bool TryParseFrame(byte[] frame, out int frameNumber, out bool isFinal, out string text, out string invalid)
    {
        frameNumber = 0;
        isFinal = false;
        text = string.Empty;
        invalid = string.Empty;

        var n = frame.Length;
        var fnChar = frame[1];
        if (fnChar < (byte)'0' || fnChar > (byte)'7')
        {
            invalid = $"frame number byte 0x{fnChar:X2} is not 0-7";
            return false;
        }

        var expected = AstmChecksum.Compute(frame.AsSpan(1, n - 5));
        var received = TextEncoding.GetString(frame, n - 4, 2);
        if (!string.Equals(expected, received, StringComparison.OrdinalIgnoreCase))
        {
            invalid = $"checksum {received} received, {expected} calculated";
            return false;
        }

        frameNumber = fnChar - '0';
        isFinal = frame[n - 5] == AstmControl.ETX;
        text = TextEncoding.GetString(frame, 2, n - 7);
        return true;
    }

    private void CheckTimeout(DateTime now, List<ReceiverAction> actions)
    {
        // Measured from the session start, the start of the current frame, or the last accepted
        // frame — never from the last byte, so a trickle of noise cannot keep a dead session open.
        if (State == ReceiverState.Receiving && now - _timerStart >= _frameTimeout)
        {
            var report = !_overflowed;
            Reset();
            if (report)
            {
                actions.Add(new ReceiverAction.Aborted(TimeoutReason));
            }
        }
    }

    private void BeginFrame(DateTime now)
    {
        _inFrame = true;
        _frame.Clear();
        _frame.Add(AstmControl.STX);
        _timerStart = now;
    }

    private void Buffer(ReadOnlySpan<byte> data, DateTime now)
    {
        if (data.IsEmpty || _bufferedBytes + data.Length > MaxBufferedBytesWhilePending)
        {
            return; // a well-behaved analyzer sends nothing while waiting for our reply
        }
        _buffered.Enqueue((data.ToArray(), now));
        _bufferedBytes += data.Length;
    }

    private void DrainBuffered(List<ReceiverAction> actions)
    {
        var chunks = _buffered.ToArray();
        _buffered.Clear();
        _bufferedBytes = 0;
        foreach (var (data, now) in chunks)
        {
            if (_pending is not null)
            {
                Buffer(data, now);
                continue;
            }
            CheckTimeout(now, actions);
            Process(data, now, actions);
        }
    }

    private void Nak(List<ReceiverAction> actions, string? reason)
    {
        _transferHadNak = true;
        _lastRefusal = reason;
        actions.Add(new ReceiverAction.SendByte(AstmControl.NAK));
    }

    private void StartSession(DateTime now)
    {
        Reset();
        State = ReceiverState.Receiving;
        _timerStart = now;
    }

    private void Reset()
    {
        State = ReceiverState.Idle;
        _inFrame = false;
        _overflowed = false;
        _transferHadNak = false;
        _frame.Clear();
        _records = new List<string>();
        _partial = string.Empty;
        _recordBytes = 0;
        _expectedFrameNumber = 1;
        _lastAcceptedFrameNumber = null;
    }

    private sealed record PendingStore(
        List<string> Messages,
        List<string> Records,
        string Partial,
        int RecordBytes,
        int FrameNumber,
        DateTime FrameAt,
        bool IsEndOfTransmission)
    {
        public int NextMessage { get; set; }

        public static PendingStore ForEndOfTransmission(string raw) =>
            new(new List<string> { raw }, new List<string>(), string.Empty, 0, 0, default, IsEndOfTransmission: true) { NextMessage = 1 };
    }
}
