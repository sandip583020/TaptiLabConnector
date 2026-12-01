using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Hosting;

namespace Tapti.LabConnector.Service.Workers;

/// <summary>What the upload loop does next.</summary>
public sealed record UploadStep(TimeSpan Delay, bool WaitForHeartbeat = false);

/// <summary>
/// Sends queued results to HMS. Items are marked Rejected only on a per-item <c>Rejected</c>
/// outcome — HMS reports every item-level problem that way. A whole-call 400 never rejects: a batch
/// is bisected so the item HMS cannot take keeps retrying with backoff while the rest upload.
/// 401 stops uploading (revoked), 403 waits for the next heartbeat, 423 pauses 10 minutes, the
/// rest back off per item.
/// </summary>
public sealed class UploadWorker : BackgroundService
{
    public const int MaxBatchItems = 50;

    /// <summary>Total rawText per call (UTF-8 bytes), well under the API's request size limit.</summary>
    public const int MaxBatchBytes = 4 * 1024 * 1024;

    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan EmptyQueueDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LockedPause = TimeSpan.FromMinutes(10);

    private readonly ILabCloudApi _api;
    private readonly OutboxStore _outbox;
    private readonly ConnectorRuntime _runtime;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;

    private int? _waitingSinceHeartbeat;
    private DateTimeOffset? _lockedUntil;
    private string? _lastWarning;
    private bool _itemRefusedThisPass;

    public UploadWorker(ILabCloudApi api, OutboxStore outbox, ConnectorRuntime runtime, ILoggerFactory loggers, TimeProvider time)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _outbox = outbox ?? throw new ArgumentNullException(nameof(outbox));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _logger = (loggers ?? throw new ArgumentNullException(nameof(loggers))).CreateLogger<UploadWorker>();
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            UploadStep step;
            try
            {
                step = await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // The outbox could not be read or updated (disk, lock); nothing is lost, try again.
                _logger.LogError(ex, "Uploading results failed: {Reason}. Retrying in 30 seconds", ex.Message);
                step = new UploadStep(TimeSpan.FromSeconds(30));
            }

            try
            {
                if (step.WaitForHeartbeat && _waitingSinceHeartbeat is { } since)
                {
                    await _runtime.WaitForHeartbeatAsync(since, stoppingToken).ConfigureAwait(false);
                }
                else if (step.Delay > TimeSpan.Zero)
                {
                    await Task.Delay(step.Delay, _time, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>One pass: uploads at most one batch.</summary>
    internal async Task<UploadStep> RunOnceAsync(CancellationToken ct)
    {
        if (!_runtime.CanCallHms)
        {
            return new UploadStep(IdleDelay);
        }

        if (_waitingSinceHeartbeat is { } since)
        {
            if (_runtime.HeartbeatSequence == since)
            {
                return new UploadStep(IdleDelay, WaitForHeartbeat: true);
            }
            _waitingSinceHeartbeat = null;
        }

        var now = _time.GetUtcNow();
        if (_lockedUntil is { } until)
        {
            if (now < until)
            {
                return new UploadStep(until - now);
            }
            _lockedUntil = null;
        }

        var due = await _outbox.GetDueAsync(MaxBatchItems, ct).ConfigureAwait(false);
        if (due.Count == 0)
        {
            return new UploadStep(EmptyQueueDelay);
        }

        _itemRefusedThisPass = false;
        var stop = await UploadAsync(TakeBatch(due), ct).ConfigureAwait(false);
        return stop ?? new UploadStep(TimeSpan.Zero);
    }

    private static List<OutboxItem> TakeBatch(IReadOnlyList<OutboxItem> due)
    {
        var batch = new List<OutboxItem>();
        long bytes = 0;
        foreach (var item in due)
        {
            var size = Encoding.UTF8.GetByteCount(item.RawText);
            if (batch.Count > 0 && bytes + size > MaxBatchBytes)
            {
                break;
            }
            batch.Add(item);
            bytes += size;
        }
        return batch;
    }

    /// <summary>Uploads <paramref name="batch"/>; returns a step when uploading must pause.</summary>
    private async Task<UploadStep?> UploadAsync(List<OutboxItem> batch, CancellationToken ct)
    {
        var request = new ResultsRequest(batch
            .Select(i => new ResultItem(i.MessageHash, i.MachineId, i.LabReceivedAt, i.RawText))
            .ToList());
        var result = await _api.SendResultsAsync(request, ct).ConfigureAwait(false);
        if (result.Kind != CloudCallKind.Network)
        {
            _runtime.RecordHmsAnswer();
        }

        switch (result.Kind)
        {
            case CloudCallKind.Ok:
                await RecordOutcomesAsync(batch, result.Data, ct).ConfigureAwait(false);
                if (!_itemRefusedThisPass)
                {
                    _runtime.SetLastError(null);
                    _lastWarning = null;
                }
                return null;

            case CloudCallKind.BadRequest when batch.Count > 1:
            {
                // HMS refused the whole call. Bisect so one item it cannot take does not hold
                // back the others. Nothing is ever rejected here.
                var half = batch.Count / 2;
                return await UploadAsync(batch.GetRange(0, half), ct).ConfigureAwait(false)
                    ?? await UploadAsync(batch.GetRange(half, batch.Count - half), ct).ConfigureAwait(false);
            }

            case CloudCallKind.BadRequest:
                // The isolated item keeps its place in the queue and retries with backoff.
                _itemRefusedThisPass = true;
                await MarkRetryAsync(batch, result.Message, ct).ConfigureAwait(false);
                _runtime.SetLastError(result.Message);
                WarnOnce(result.Kind, result.Message);
                return null;

            case CloudCallKind.Unauthorized:
                _runtime.MarkRevoked();
                _logger.LogError("Upload refused: this connector was revoked in HMS — pair again. {Count} results are kept on this PC", await _outbox.CountPendingAsync(ct).ConfigureAwait(false));
                return new UploadStep(IdleDelay);

            case CloudCallKind.Forbidden:
                _runtime.MarkWaitingForApproval();
                _runtime.SetLastError(null);
                _waitingSinceHeartbeat = _runtime.HeartbeatSequence;
                _logger.LogWarning("Upload waiting: this connector is not yet approved in HMS. Results are kept and sent after approval");
                return new UploadStep(IdleDelay, WaitForHeartbeat: true);

            case CloudCallKind.Locked:
                await MarkRetryAsync(batch, result.Message, ct).ConfigureAwait(false);
                _lockedUntil = _time.GetUtcNow() + LockedPause;
                _runtime.SetLastError(result.Message ?? "The hospital account in HMS is read-only or suspended");
                _logger.LogWarning("Upload paused for 10 minutes: {Message}", result.Message);
                return new UploadStep(LockedPause);

            case CloudCallKind.Network:
                await MarkRetryAsync(batch, result.Message, ct).ConfigureAwait(false);
                _runtime.RecordNoAnswer(result.Message);
                WarnOnce(result.Kind, result.Message);
                return new UploadStep(EmptyQueueDelay);

            default:
                // Misconfigured, TooManyRequests, ServerError: keep the queue and back off.
                await MarkRetryAsync(batch, result.Message, ct).ConfigureAwait(false);
                _runtime.SetLastError(result.Message);
                WarnOnce(result.Kind, result.Message);
                return new UploadStep(EmptyQueueDelay);
        }
    }

    private async Task RecordOutcomesAsync(List<OutboxItem> batch, ResultsResponse? response, CancellationToken ct)
    {
        var answers = (response?.Items ?? new List<ResultItemOutcome>())
            .GroupBy(o => o.MessageHash, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var outcomes = new List<(string Hash, string Status, string? Message)>();
        var unanswered = new List<OutboxItem>();
        foreach (var item in batch)
        {
            if (!answers.TryGetValue(item.MessageHash, out var answer) || ToStatus(answer.Outcome) is not { } status)
            {
                unanswered.Add(item);
                continue;
            }

            outcomes.Add((item.MessageHash, status, answer.Message));
            if (status == OutboxItem.Rejected)
            {
                _logger.LogWarning("HMS rejected a result from {LabReceivedAt:yyyy-MM-dd HH:mm:ss}: {Message}", item.LabReceivedAt, answer.Message);
            }
        }

        if (outcomes.Count > 0)
        {
            await _outbox.MarkOutcomesAsync(outcomes, ct).ConfigureAwait(false);
        }
        if (unanswered.Count > 0)
        {
            _logger.LogWarning("HMS did not confirm {Count} results; they will be sent again", unanswered.Count);
            await MarkRetryAsync(unanswered, "HMS did not confirm this result", ct).ConfigureAwait(false);
        }
    }

    /// <summary>One warning per distinct failure, not one per retry.</summary>
    private void WarnOnce(CloudCallKind kind, string? message)
    {
        var text = $"{kind}: {message}";
        if (text == _lastWarning)
        {
            return;
        }
        _lastWarning = text;
        _logger.LogWarning("Upload failed ({Kind}), results are kept and will be sent again: {Message}", kind, message);
    }

    private static string? ToStatus(string? outcome) => outcome switch
    {
        _ when string.Equals(outcome, OutboxItem.Accepted, StringComparison.OrdinalIgnoreCase) => OutboxItem.Accepted,
        _ when string.Equals(outcome, OutboxItem.Duplicate, StringComparison.OrdinalIgnoreCase) => OutboxItem.Duplicate,
        _ when string.Equals(outcome, OutboxItem.Rejected, StringComparison.OrdinalIgnoreCase) => OutboxItem.Rejected,
        _ => null,
    };

    private Task MarkRetryAsync(IReadOnlyList<OutboxItem> items, string? error, CancellationToken ct) =>
        _outbox.MarkRetryAsync(items.Select(i => i.MessageHash).ToList(), error ?? "Upload failed", ct);
}
