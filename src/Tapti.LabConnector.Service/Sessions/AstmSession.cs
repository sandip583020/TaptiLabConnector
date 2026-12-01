using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Astm;
using Tapti.LabConnector.Service.Hosting;

namespace Tapti.LabConnector.Service.Sessions;

/// <summary>
/// Talks ASTM E1381 to one analyzer over one connection. Receiver actions run strictly in order,
/// and the receiver holds back the ACK of the frame that carried the L record until the session
/// answers: stored -> <c>ConfirmStored()</c> (ACK); not stored -> <c>RejectStored()</c> (NAK, the
/// receiver rolls back so the analyzer's resend of that frame is stored again).
/// <para><b>Host query.</b> With a <see cref="IHostQueryResponder"/>, a message carrying a Q record is
/// acknowledged without being stored as a result; the reply is prepared at once and sent in the
/// host's own transfer after the analyzer's EOT (<see cref="AstmSender"/>). If the analyzer starts
/// a transfer at the same moment (ENQ contention) the host yields, receives that message, and
/// tries again after <see cref="ReplyRetryDelay"/>; an analyzer that answers our ENQ with NAK (busy) is
/// given <see cref="BusyRetryDelay"/>. At most <see cref="MaxReplyAttempts"/> attempts, never past the reply
/// deadline (<see cref="ReplyDeadline"/> after the query).</para>
/// </summary>
public sealed class AstmSession
{
    /// <summary>Spec §10 / Sysmex Rev6: 30 s without a byte mid-transfer discards the partial message.</summary>
    public static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The analyzer waits 15 s for an ACK; a store slower than this answers NAK instead.</summary>
    public static readonly TimeSpan StoreTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Wait after the analyzer won an ENQ contention (or answered busy) before trying the reply again.</summary>
    public static readonly TimeSpan ReplyRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>Attempts to start the reply transfer before giving up.</summary>
    public const int MaxReplyAttempts = 3;

    /// <summary>ASTM E1381: a receiver that answers ENQ with NAK is busy; wait at least 10 s before trying again.</summary>
    public static readonly TimeSpan DefaultBusyRetryDelay = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long after a query a reply may still start. Sysmex waits a limited time for the host's order
    /// (set on the IPU); a reply later than this is pointless, so retries stop here.
    /// </summary>
    public static readonly TimeSpan DefaultReplyDeadline = TimeSpan.FromSeconds(30);

    /// <summary>Wait after the analyzer answered our ENQ with NAK (busy). Settable for tests.</summary>
    internal TimeSpan BusyRetryDelay { get; init; } = DefaultBusyRetryDelay;

    /// <summary>Wait after the analyzer won an ENQ contention. Settable for tests.</summary>
    internal TimeSpan ContentionRetryDelay { get; init; } = ReplyRetryDelay;

    /// <summary>Last moment (after the query) a reply may start. Settable for tests.</summary>
    internal TimeSpan ReplyDeadline { get; init; } = DefaultReplyDeadline;

    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    private readonly Guid _machineId;
    private readonly string _machineName;
    private readonly IMessageSink _sink;
    private readonly MachineRuntimeState _state;
    private readonly MessageTrace? _trace;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly bool _connectedOnFirstByte;
    private readonly IHostQueryResponder? _queries;

    /// <param name="connectedOnFirstByte">
    /// Serial links: an open COM port says nothing about the analyzer, so the machine counts as
    /// connected only after its first byte. LAN: the TCP connection is the analyzer.
    /// </param>
    /// <param name="queries">Answers host queries; null (capture-only mode) stores Q messages like any other message.</param>
    public AstmSession(Guid machineId, string machineName, IMessageSink sink, MachineRuntimeState state, MessageTrace? trace, ILogger logger, TimeProvider time, bool connectedOnFirstByte = false, IHostQueryResponder? queries = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineName);
        _machineId = machineId;
        _machineName = machineName;
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _trace = trace;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _connectedOnFirstByte = connectedOnFirstByte;
        _queries = queries;
    }

    /// <summary>Runs until the peer closes the connection, the link fails or <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(Stream stream, string peer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(peer);

        var connection = new Connection(stream, peer, new AstmReceiver(FrameTimeout), _time, ct);
        var connectionId = _state.MarkLinkOpen(peer, analyzerSeen: !_connectedOnFirstByte);
        var analyzerSeen = !_connectedOnFirstByte;
        if (_connectedOnFirstByte)
        {
            _logger.LogInformation("{Peer} is open for {Machine}; waiting for the analyzer to send", peer, _machineName);
        }
        else
        {
            _logger.LogInformation("Analyzer {Machine} connected from {Peer}", _machineName, peer);
        }

        var endReason = "the analyzer closed the connection";
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await SendDueRepliesAsync(connection, ct).ConfigureAwait(false);
                if (connection.Closed)
                {
                    break;
                }

                var pendingRead = connection.StartRead(ct);
                bool readCompleted;
                using (var tickCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var tick = Task.Delay(TickInterval, _time, tickCts.Token);
                    var waits = new List<Task> { pendingRead, tick };
                    if (connection.Replies.TryPeek(out var next) && !next.Records.IsCompleted)
                    {
                        waits.Add(next.Records); // send as soon as the reply is ready
                    }
                    readCompleted = await Task.WhenAny(waits).ConfigureAwait(false) == pendingRead;
                    tickCts.Cancel();
                }

                if (readCompleted)
                {
                    var count = await connection.CompleteReadAsync().ConfigureAwait(false);
                    if (count == 0)
                    {
                        break;
                    }
                    if (!analyzerSeen)
                    {
                        analyzerSeen = true;
                        _state.MarkAnalyzerSeen(connectionId);
                        _logger.LogInformation("Analyzer {Machine} is sending on {Peer}", _machineName, peer);
                    }
                    await ExecuteAsync(connection, connection.Receiver.OnBytes(connection.Buffer.AsSpan(0, count), UtcNow()), ct).ConfigureAwait(false);
                    ReportNonAstm(connection);
                }
                else if (!ct.IsCancellationRequested)
                {
                    await ExecuteAsync(connection, connection.Receiver.OnTick(UtcNow()), ct).ConfigureAwait(false);
                }
            }

            if (ct.IsCancellationRequested)
            {
                endReason = "the connector is stopping";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            endReason = "the connector is stopping";
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
            // TimeoutException: a serial write that the analyzer did not take within the write timeout.
            endReason = ex.Message;
        }
        finally
        {
            if (connection.PendingRead is { } pendingRead)
            {
                // The caller closes the stream, which ends this read; observe its outcome.
                Observe(pendingRead);
            }
            if (connection.Replies.Count > 0)
            {
                _logger.LogWarning("Analyzer {Machine}: the connection ended before the order reply for {Count} sample(s) was sent; the analyzer handles those tubes as having no order", _machineName, connection.Replies.Count);
            }
            if (connection.Receiver.State == ReceiverState.Receiving)
            {
                _logger.LogWarning("Analyzer {Machine}: the connection ended mid-transfer; the partial message was discarded and the analyzer will resend it", _machineName);
            }
            _state.MarkDisconnected(connectionId);
            _logger.LogInformation("Analyzer {Machine} disconnected ({Reason})", _machineName, endReason);
        }
    }

    private async Task ExecuteAsync(Connection connection, IReadOnlyList<ReceiverAction> actions, CancellationToken ct)
    {
        foreach (var action in actions)
        {
            var received = action switch
            {
                ReceiverAction.MessageReady ready => ready.RawText,
                ReceiverAction.MessageCompleted completed => completed.RawText,
                _ => null,
            };
            if (received is not null && TryAcceptQuery(connection, received))
            {
                // A host query is not a result: acknowledge it without storing; the reply goes in our own transfer.
                await ExecuteAsync(connection, connection.Receiver.ConfirmStored(), ct).ConfigureAwait(false);
                continue;
            }

            switch (action)
            {
                case ReceiverAction.MessageReady ready:
                {
                    // The receiver holds back the ACK of the L frame until we answer.
                    var receivedAt = LocalNow();
                    var outcome = await TryStoreAsync(ready.RawText, receivedAt, ct).ConfigureAwait(false);
                    var reply = outcome == StoreOutcome.Failed ? connection.Receiver.RejectStored() : connection.Receiver.ConfirmStored();
                    await ExecuteAsync(connection, reply, ct).ConfigureAwait(false);
                    AfterAcknowledged(connection, ready.RawText, receivedAt, outcome);
                    break;
                }

                case ReceiverAction.MessageCompleted completed:
                {
                    _logger.LogWarning("Analyzer {Machine} ended a transfer without a terminator (L) record; storing what was received", _machineName);
                    var receivedAt = LocalNow();
                    var outcome = await TryStoreAsync(completed.RawText, receivedAt, ct).ConfigureAwait(false);
                    if (outcome == StoreOutcome.Failed)
                    {
                        // EOT has no acknowledgement; the receiver drops these records at the next EOT.
                        _logger.LogError("Analyzer {Machine}: a message without a terminator record was not stored and is discarded; resend it from the analyzer", _machineName);
                    }
                    var reply = outcome == StoreOutcome.Failed ? connection.Receiver.RejectStored() : connection.Receiver.ConfirmStored();
                    await ExecuteAsync(connection, reply, ct).ConfigureAwait(false);
                    AfterAcknowledged(connection, completed.RawText, receivedAt, outcome);
                    break;
                }

                case ReceiverAction.SendByte send:
                    if (send.Value == AstmControl.NAK && connection.Receiver.TakeLastRefusal() is { } refusal)
                    {
                        _logger.LogWarning("Analyzer {Machine}: a frame was refused ({Reason}); the analyzer will resend it", _machineName, refusal);
                    }
                    await WriteByteAsync(connection.Stream, send.Value, ct).ConfigureAwait(false);
                    break;

                case ReceiverAction.Aborted aborted:
                    _logger.LogWarning("Analyzer {Machine}: transfer abandoned ({Reason})", _machineName, aborted.Reason);
                    break;
            }
        }
    }

    /// <summary>
    /// When <paramref name="rawText"/> is a host query and this session answers queries: starts
    /// preparing the reply (cache / HMS lookup runs while the analyzer finishes its transfer),
    /// queues it for sending after the analyzer's EOT, and returns true. The query is never
    /// queued for upload.
    /// </summary>
    private bool TryAcceptQuery(Connection connection, string rawText)
    {
        if (_queries is null || AstmQueryParser.TryParse(rawText) is not { } query)
        {
            return false;
        }

        var receivedAt = LocalNow();
        var records = PrepareReplyAsync(_queries, query, connection.Token);
        connection.Replies.Enqueue(new PendingReply(query.SampleId, records) { Deadline = UtcNow() + ReplyDeadline });
        try
        {
            _trace?.Write(_machineName, connection.Peer, rawText, receivedAt);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not write the message trace: {Reason}", ex.Message);
        }
        return true;
    }

    private async Task<IReadOnlyList<string>?> PrepareReplyAsync(IHostQueryResponder queries, AstmQuery query, CancellationToken ct)
    {
        try
        {
            return await Task.Run(() => queries.RespondAsync(_machineId, _machineName, query, ct), CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError("Analyzer {Machine}: the order reply for sample {SampleNo} could not be prepared ({Reason}); no reply sent", _machineName, query.SampleId, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Sends queued replies while the line is free: the receiver is idle (the analyzer's EOT came)
    /// and no store is pending. Contention or busy: hand the analyzer's bytes to the receiver and
    /// retry after <see cref="ReplyRetryDelay"/>.
    /// </summary>
    private async Task SendDueRepliesAsync(Connection connection, CancellationToken ct)
    {
        while (connection.Replies.TryPeek(out var reply))
        {
            if (connection.Receiver.State != ReceiverState.Idle || connection.Receiver.IsAwaitingStore
                || !reply.Records.IsCompleted || UtcNow() < reply.NotBefore)
            {
                return;
            }

            var records = await reply.Records.ConfigureAwait(false);
            if (records is null)
            {
                connection.Replies.Dequeue();
                continue;
            }

            reply.Attempts++;
            var result = await AstmSender.SendAsync(connection, records, _time, ct).ConfigureAwait(false);
            switch (result.Outcome)
            {
                case AstmSendOutcome.Sent:
                    connection.Replies.Dequeue();
                    _logger.LogInformation("Order reply for sample {SampleNo} sent to {Machine}", reply.SampleId, _machineName);
                    break;

                case AstmSendOutcome.Contention or AstmSendOutcome.Busy:
                {
                    var busy = result.Outcome == AstmSendOutcome.Busy;
                    var next = UtcNow() + (busy ? BusyRetryDelay : ContentionRetryDelay);
                    if (reply.Attempts < MaxReplyAttempts && next <= reply.Deadline)
                    {
                        reply.NotBefore = next;
                        if (busy)
                        {
                            _logger.LogInformation("Analyzer {Machine} is busy; the order reply for sample {SampleNo} is tried again in {Seconds} seconds (attempt {Attempt} of {Max})",
                                _machineName, reply.SampleId, BusyRetryDelay.TotalSeconds, reply.Attempts, MaxReplyAttempts);
                        }
                        else
                        {
                            _logger.LogInformation("Analyzer {Machine} is sending; the order reply for sample {SampleNo} waits (attempt {Attempt} of {Max})",
                                _machineName, reply.SampleId, reply.Attempts, MaxReplyAttempts);
                        }
                        break;
                    }
                    connection.Replies.Dequeue();
                    if (reply.Attempts < MaxReplyAttempts)
                    {
                        _logger.LogWarning("Analyzer {Machine}: the order reply for sample {SampleNo} is given up — the analyzer stayed busy past the reply time (attempt {Attempt}); it handles the tube as having no order",
                            _machineName, reply.SampleId, reply.Attempts);
                    }
                    else
                    {
                        _logger.LogWarning("Analyzer {Machine}: the order reply for sample {SampleNo} could not be sent after {Attempt} attempts (the analyzer kept the line busy); it handles the tube as having no order",
                            _machineName, reply.SampleId, reply.Attempts);
                    }
                    break;
                }

                case AstmSendOutcome.Closed:
                    return; // the connection is gone; RunAsync ends

                default:
                    connection.Replies.Dequeue();
                    _logger.LogWarning("Analyzer {Machine}: the order reply for sample {SampleNo} was not accepted ({Outcome}); the analyzer handles the tube as having no order", _machineName, reply.SampleId, result.Outcome == AstmSendOutcome.Timeout ? "no acknowledgement within 15 seconds" : "refused 6 times");
                    break;
            }

            if (result.Unconsumed.Length > 0)
            {
                await ExecuteAsync(connection, connection.Receiver.OnBytes(result.Unconsumed, UtcNow()), ct).ConfigureAwait(false);
                ReportNonAstm(connection);
            }
        }
    }

    /// <summary>
    /// Text shown in the log, the Status tab and HMS when the analyzer sends a non-ASTM format.
    /// <c>{0}</c> = machine name.
    /// </summary>
    public const string NonAstmProblemFormat = "{0} sent data that is not ASTM — set the analyzer's host output format to ASTM (Sysmex: XN-L series ASTM1381-02/ASTM1894-97)";

    /// <summary>
    /// Once per connection: the receiver saw a meaningful amount of non-ASTM text while idle. The bytes
    /// are never logged (they may hold patient data).
    /// </summary>
    private void ReportNonAstm(Connection connection)
    {
        if (!connection.Receiver.TakeNonAstmDetected())
        {
            return;
        }
        var problem = string.Format(System.Globalization.CultureInfo.InvariantCulture, NonAstmProblemFormat, _machineName);
        _state.RecordProblem(problem);
        _logger.LogWarning("{Problem}", problem);
    }

    /// <summary>
    /// Bounded by <see cref="StoreTimeout"/> on the session's clock even if the sink ignores
    /// cancellation: a stuck disk must become a NAK, never a missed ACK window.
    /// </summary>
    private Task<StoreOutcome> TryStoreAsync(string rawText, DateTime receivedAt, CancellationToken ct) =>
        SessionStore.TryStoreAsync(_sink, _machineId, _machineName, rawText, receivedAt, StoreTimeout, _time, _logger, ct);

    /// <summary>Bookkeeping once the analyzer has its answer: count and trace only new messages.</summary>
    private void AfterAcknowledged(Connection connection, string rawText, DateTime receivedAt, StoreOutcome outcome)
    {
        if (outcome == StoreOutcome.Duplicate)
        {
            _logger.LogInformation("Analyzer {Machine} resent a message that was already received; acknowledged, not stored again", _machineName);
            return;
        }
        if (outcome != StoreOutcome.Stored)
        {
            return;
        }

        _state.RecordMessage(receivedAt);
        _logger.LogInformation("Message received from {Machine} ({Records} records)", _machineName, rawText.Split('\r').Length);
        try
        {
            _trace?.Write(_machineName, connection.Peer, rawText, receivedAt);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The message is stored; the trace is a diagnostic copy.
            _logger.LogWarning("Could not write the message trace: {Reason}", ex.Message);
        }
    }

    private static async Task WriteByteAsync(Stream stream, byte value, CancellationToken ct)
    {
        await stream.WriteAsync(new[] { value }, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static void Observe(Task task) =>
        _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    private DateTime LocalNow() => _time.GetLocalNow().DateTime;

    /// <summary>
    /// One analyzer connection. Holds the single outstanding read shared by the receive loop and
    /// the sender (<see cref="IAstmLink"/>), so no byte is read twice or lost between them.
    /// </summary>
    private sealed class Connection(Stream stream, string peer, AstmReceiver receiver, TimeProvider time, CancellationToken token) : IAstmLink
    {
        public Stream Stream { get; } = stream;

        public string Peer { get; } = peer;

        public AstmReceiver Receiver { get; } = receiver;

        public CancellationToken Token { get; } = token;

        public byte[] Buffer { get; } = new byte[4096];

        public Task<int>? PendingRead { get; private set; }

        public bool Closed { get; private set; }

        public Queue<PendingReply> Replies { get; } = new();

        public Task<int> StartRead(CancellationToken ct) => PendingRead ??= Stream.ReadAsync(Buffer.AsMemory(), ct).AsTask();

        public async Task<int> CompleteReadAsync()
        {
            var read = PendingRead ?? throw new InvalidOperationException("No read is outstanding.");
            PendingRead = null;
            var count = await read.ConfigureAwait(false);
            if (count == 0)
            {
                Closed = true;
            }
            return count;
        }

        async Task IAstmLink.WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            await Stream.WriteAsync(data, ct).ConfigureAwait(false);
            await Stream.FlushAsync(ct).ConfigureAwait(false);
        }

        async Task<byte[]?> IAstmLink.ReadAsync(TimeSpan timeout, CancellationToken ct)
        {
            var read = StartRead(Token);
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var delay = Task.Delay(timeout, time, timeoutCts.Token);
                if (await Task.WhenAny(read, delay).ConfigureAwait(false) != read)
                {
                    ct.ThrowIfCancellationRequested();
                    return null; // the read stays outstanding for the next caller
                }
                timeoutCts.Cancel();
            }
            var count = await CompleteReadAsync().ConfigureAwait(false);
            return count == 0 ? [] : Buffer.AsSpan(0, count).ToArray();
        }
    }

    private sealed class PendingReply(string sampleId, Task<IReadOnlyList<string>?> records)
    {
        public string SampleId { get; } = sampleId;

        public Task<IReadOnlyList<string>?> Records { get; } = records;

        public int Attempts { get; set; }

        public DateTime NotBefore { get; set; }

        /// <summary>No attempt starts after this (UTC).</summary>
        public DateTime Deadline { get; init; }
    }
}
