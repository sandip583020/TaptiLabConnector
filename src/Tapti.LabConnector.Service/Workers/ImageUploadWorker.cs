using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Hosting;

namespace Tapti.LabConnector.Service.Workers;

/// <summary>
/// Sends queued graphs (spec P5) to <c>POST LabConnector/Images</c>, only after HMS has taken their
/// result (<see cref="OutboxStore.GetDueImagesAsync"/>). Accepted / Duplicate → done; a refused graph
/// (400) is not sent again; HMS not knowing the message yet (404) → retry with backoff, given up after
/// <see cref="MaxAttempts"/> such answers; outages, 5xx, 429, 423, 403 → retry with backoff without
/// counting (the queue's 7-day orphan purge is the only limit). 401 marks the connector revoked.
/// A graph is a picture, never a result: its failure never touches the result queue.
/// </summary>
public sealed class ImageUploadWorker : BackgroundService
{
    public const int BatchSize = 10;
    public const int MaxAttempts = 10;

    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan EmptyQueueDelay = TimeSpan.FromSeconds(5);

    private readonly ILabCloudApi _api;
    private readonly OutboxStore _outbox;
    private readonly ConnectorRuntime _runtime;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private string? _lastWarning;

    public ImageUploadWorker(ILabCloudApi api, OutboxStore outbox, ConnectorRuntime runtime, ILoggerFactory loggers, TimeProvider time)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _outbox = outbox ?? throw new ArgumentNullException(nameof(outbox));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _logger = (loggers ?? throw new ArgumentNullException(nameof(loggers))).CreateLogger<ImageUploadWorker>();
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                delay = await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                WarnOnce($"Sending graphs failed: {ex.Message}. Retrying in 30 seconds");
                delay = TimeSpan.FromSeconds(30);
            }

            try
            {
                await Task.Delay(delay, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>One pass over at most <see cref="BatchSize"/> due graphs. Returns the wait before the next pass.</summary>
    internal async Task<TimeSpan> RunOnceAsync(CancellationToken ct)
    {
        if (!_runtime.CanCallHms)
        {
            return IdleDelay;
        }

        var due = await _outbox.GetDueImagesAsync(BatchSize, ct).ConfigureAwait(false);
        if (due.Count == 0)
        {
            return EmptyQueueDelay;
        }

        foreach (var image in due)
        {
            var result = await _api.UploadImageAsync(image.MessageHash, image.MachineCode, image.Png, ct).ConfigureAwait(false);
            switch (result.Kind)
            {
                case CloudCallKind.Ok:
                    await _outbox.MarkImageDoneAsync(image.Id, ct).ConfigureAwait(false);
                    _lastWarning = null;
                    break;

                case CloudCallKind.BadRequest:
                    await _outbox.MarkImageRejectedAsync(image.Id, result.Message ?? "Refused by HMS", ct).ConfigureAwait(false);
                    _logger.LogWarning("HMS refused graph {Code}: {Reason}. It is not sent again", image.MachineCode, result.Message);
                    break;

                case CloudCallKind.Unauthorized:
                    _runtime.MarkRevoked();
                    return IdleDelay;

                case CloudCallKind.NotFound:
                    await RetryOrGiveUpAsync(image, result.Message ?? "HMS has not received this graph's result yet", ct).ConfigureAwait(false);
                    break;

                default:
                    // Connection, server, approval, lock or rate limit: not the graph's fault — retried, never given up here.
                    await _outbox.MarkImageRetryAsync(image.Id, result.Message ?? result.Kind.ToString(), refused: false, ct).ConfigureAwait(false);
                    WarnOnce($"Graphs could not be sent ({result.Kind}): {result.Message}. They are kept and retried");
                    return EmptyQueueDelay;
            }
        }
        return TimeSpan.Zero; // more may be due
    }

    private async Task RetryOrGiveUpAsync(ImageOutboxItem image, string reason, CancellationToken ct)
    {
        if (image.Refusals + 1 >= MaxAttempts)
        {
            await _outbox.MarkImageRejectedAsync(image.Id, $"Given up after {MaxAttempts} attempts: {reason}", ct).ConfigureAwait(false);
            _logger.LogWarning("Graph {Code} was not accepted after {Attempts} attempts ({Reason}); it is not sent again", image.MachineCode, MaxAttempts, reason);
            return;
        }
        await _outbox.MarkImageRetryAsync(image.Id, reason, refused: true, ct).ConfigureAwait(false);
    }

    private void WarnOnce(string text)
    {
        if (text == _lastWarning)
        {
            return;
        }
        _lastWarning = text;
        _logger.LogWarning("{Problem}", text);
    }
}
