using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Hl7;
using Tapti.LabConnector.Service.Hosting;

namespace Tapti.LabConnector.Service.Sessions;

/// <summary>
/// Talks HL7 v2 over MLLP to one analyzer over one connection (Mindray BC / BS series: the analyzer
/// connects to the connector's LAN port as a TCP client and sends ORU^R01 results). Framer actions run
/// strictly in order and a message is acknowledged only after it is stored — the same two-phase rule as
/// <see cref="AstmSession"/>: stored or already received → ACK AA; not stored → no ACK and the connection is
/// closed, so the analyzer's own ACK timeout makes it resend after reconnecting (an AR could be taken as
/// final by some analyzers — confirm the resend on site). A known non-result (an order query QRY^Q02 — host
/// query over HL7 is not supported — or an ACK) is acknowledged AA, not stored, and logged as a warning;
/// any other message type, or none, is stored so HMS shows it. A message that is too large even without its
/// images is discarded unacknowledged and counted in the status file (DiscardedToday).
/// </summary>
public sealed class Hl7Session
{
    /// <summary>A message that stops arriving for this long mid-block is discarded (the analyzer resends it).</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Stores slower than this answer AR instead of keeping the analyzer waiting for its ACK.</summary>
    public static readonly TimeSpan StoreTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    private const string NotStoredReason = "a message could not be stored; closed without acknowledging so the analyzer resends it";

    private readonly Guid _machineId;
    private readonly string _machineName;
    private readonly IMessageSink _sink;
    private readonly MachineRuntimeState _state;
    private readonly MessageTrace? _trace;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly bool _connectedOnFirstByte;

    /// <param name="connectedOnFirstByte">Serial links count as connected only after the analyzer's first byte (see <see cref="AstmSession"/>).</param>
    public Hl7Session(Guid machineId, string machineName, IMessageSink sink, MachineRuntimeState state, MessageTrace? trace, ILogger logger, TimeProvider time, bool connectedOnFirstByte = false)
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
    }

    /// <summary>Runs until the peer closes the connection, the link fails or <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(Stream stream, string peer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(peer);

        var framer = new MllpFramer(IdleTimeout);
        var buffer = new byte[8192];
        var connectionId = _state.MarkLinkOpen(peer, analyzerSeen: !_connectedOnFirstByte);
        var analyzerSeen = !_connectedOnFirstByte;
        if (_connectedOnFirstByte)
        {
            _logger.LogInformation("{Peer} is open for {Machine} (HL7); waiting for the analyzer to send", peer, _machineName);
        }
        else
        {
            _logger.LogInformation("Analyzer {Machine} connected from {Peer} (HL7)", _machineName, peer);
        }

        var endReason = "the analyzer closed the connection";
        Task<int>? pendingRead = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                pendingRead ??= stream.ReadAsync(buffer.AsMemory(), ct).AsTask();
                bool readCompleted;
                using (var tickCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var tick = Task.Delay(TickInterval, _time, tickCts.Token);
                    readCompleted = await Task.WhenAny(pendingRead, tick).ConfigureAwait(false) == pendingRead;
                    await tickCts.CancelAsync().ConfigureAwait(false);
                }

                if (!readCompleted)
                {
                    if (await ExecuteAsync(stream, peer, framer, framer.OnTick(UtcNow()), ct).ConfigureAwait(false))
                    {
                        endReason = NotStoredReason;
                        break;
                    }
                    continue;
                }

                var count = await pendingRead.ConfigureAwait(false);
                pendingRead = null;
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
                if (await ExecuteAsync(stream, peer, framer, framer.OnBytes(buffer.AsSpan(0, count), UtcNow()), ct).ConfigureAwait(false))
                {
                    endReason = NotStoredReason;
                    break;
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
            endReason = ex.Message;
        }
        finally
        {
            if (pendingRead is not null)
            {
                // The caller closes the stream, which ends this read; observe its outcome.
                SessionStore.Observe(pendingRead);
            }
            if (framer.IsReceiving)
            {
                _logger.LogWarning("Analyzer {Machine}: the connection ended mid-message; the partial message was discarded and the analyzer will resend it", _machineName);
            }
            _state.MarkDisconnected(connectionId);
            _logger.LogInformation("Analyzer {Machine} disconnected ({Reason})", _machineName, endReason);
        }
    }

    /// <summary>Runs the framer's actions in order; returns true when the connection must be closed (a message was not stored).</summary>
    private async Task<bool> ExecuteAsync(Stream stream, string peer, MllpFramer framer, IReadOnlyList<MllpAction> actions, CancellationToken ct)
    {
        foreach (var action in actions)
        {
            switch (action)
            {
                case MllpAction.MessageReady ready when ready.Header.IsKnownNonResult:
                    _logger.LogWarning("Analyzer {Machine} sent an HL7 {MessageType} message; acknowledged, not stored (not a result; HL7 order query is not supported)", _machineName, ready.Header.MessageTypeText);
                    if (await ExecuteAsync(stream, peer, framer, framer.ConfirmStored(LocalNow()), ct).ConfigureAwait(false))
                    {
                        return true;
                    }
                    break;

                case MllpAction.MessageReady ready:
                {
                    var receivedAt = LocalNow();
                    var outcome = await SessionStore.TryStoreAsync(_sink, _machineId, _machineName, ready.RawText, receivedAt, StoreTimeout, _time, _logger, ct).ConfigureAwait(false);
                    if (outcome == StoreOutcome.Failed)
                    {
                        // No ACK, and no AR (an analyzer may treat AR as final): the connection is closed so the
                        // analyzer's own ACK timeout makes it resend after reconnecting. Confirm on site.
                        framer.RejectStored();
                        _logger.LogError("Analyzer {Machine}: the message was not stored, so it is not acknowledged; closing the connection so the analyzer resends it", _machineName);
                        return true;
                    }
                    // The ACK is the first action of the reply; messages buffered meanwhile follow it.
                    var close = await ExecuteAsync(stream, peer, framer, framer.ConfirmStored(LocalNow()), ct).ConfigureAwait(false);
                    AfterAcknowledged(peer, ready.RawText, receivedAt, outcome);
                    if (close)
                    {
                        return true;
                    }
                    break;
                }

                case MllpAction.SendBytes send:
                    await stream.WriteAsync(send.Data, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    break;

                case MllpAction.Discarded discarded:
                    if (discarded.MessageLost)
                    {
                        _state.RecordDiscarded(LocalNow());
                    }
                    _logger.LogWarning("Analyzer {Machine}: message discarded ({Reason})", _machineName, discarded.Reason);
                    break;
            }
        }
        return false;
    }

    /// <summary>Bookkeeping once the analyzer has its answer: count and trace only new messages.</summary>
    private void AfterAcknowledged(string peer, string rawText, DateTime receivedAt, StoreOutcome outcome)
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
        _logger.LogInformation("Message received from {Machine} ({Segments} segments)", _machineName, rawText.Split('\r').Length);
        try
        {
            _trace?.Write(_machineName, peer, rawText, receivedAt);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The message is stored; the trace is a diagnostic copy.
            _logger.LogWarning("Could not write the message trace: {Reason}", ex.Message);
        }
    }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    private DateTime LocalNow() => _time.GetLocalNow().DateTime;
}
