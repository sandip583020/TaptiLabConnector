using Microsoft.Extensions.Logging;

namespace Tapti.LabConnector.Service.Sessions;

/// <summary>Result of storing one received message before it is acknowledged.</summary>
internal enum StoreOutcome
{
    Stored,
    Duplicate,
    Failed,
}

/// <summary>
/// Stores one received message for a session (ASTM or HL7) before the analyzer gets its acknowledgement.
/// Bounded by <paramref name="timeout"/> on the session's clock even if the sink ignores cancellation: a
/// stuck disk must become a refusal (NAK / AR), never a missed acknowledgement window.
/// </summary>
internal static class SessionStore
{
    public static async Task<StoreOutcome> TryStoreAsync(
        IMessageSink sink, Guid machineId, string machineName, string rawText, DateTime receivedAt,
        TimeSpan timeout, TimeProvider time, ILogger logger, CancellationToken ct)
    {
        using var timeoutCts = new CancellationTokenSource(timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        var store = Task.Run(() => sink.StoreAsync(machineId, rawText, receivedAt, linked.Token), CancellationToken.None);
        try
        {
            var isNew = await store.WaitAsync(timeout, time, ct).ConfigureAwait(false);
            return isNew ? StoreOutcome.Stored : StoreOutcome.Duplicate;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Observe(store);
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && timeoutCts.IsCancellationRequested))
        {
            Observe(store);
            logger.LogError("The message from {Machine} was not stored within {Seconds} seconds; the analyzer is asked to resend it", machineName, timeout.TotalSeconds);
            return StoreOutcome.Failed;
        }
        catch (Exception ex)
        {
            logger.LogError("The message from {Machine} was not stored: {Reason}. The analyzer is asked to resend it", machineName, ex.Message);
            return StoreOutcome.Failed;
        }
    }

    /// <summary>Observes a task that is no longer awaited, so its failure is never unobserved.</summary>
    public static void Observe(Task task) =>
        _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
}
