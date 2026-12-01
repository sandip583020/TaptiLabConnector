using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Images;

namespace Tapti.LabConnector.Service.Sessions;

/// <summary>Paired mode: queues the message in <c>outbox.db</c> for upload to HMS.</summary>
public sealed class OutboxSink : IMessageSink
{
    private readonly OutboxStore _outbox;
    private readonly ILogger<OutboxSink> _logger;
    private readonly GraphImageCollector? _images;

    /// <param name="images">Collects the graphs of each new message (spec P5); null = graphs are not collected.</param>
    public OutboxSink(OutboxStore outbox, ILogger<OutboxSink> logger, GraphImageCollector? images = null)
    {
        _outbox = outbox ?? throw new ArgumentNullException(nameof(outbox));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _images = images;
    }

    public async Task<bool> StoreAsync(Guid machineId, string rawText, DateTime labReceivedAt, CancellationToken ct)
    {
        var queued = await _outbox.EnqueueAsync(machineId, rawText, labReceivedAt, ct).ConfigureAwait(false);
        if (!queued)
        {
            _logger.LogInformation("The analyzer sent a message identical to one already received; it is not queued again");
        }
        else
        {
            // After the message is durable; the copy runs in the background, never before the ACK.
            _images?.Enqueue(machineId, rawText);
        }
        return queued;
    }
}
