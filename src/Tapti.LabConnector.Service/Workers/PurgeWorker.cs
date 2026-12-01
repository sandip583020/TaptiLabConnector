using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Service.Workers;

/// <summary>
/// Hourly: removes uploaded results older than 7 days (rejected ones after 30, by the outbox) and
/// trace / log files older than 14 days.
/// </summary>
public sealed class PurgeWorker : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    public static readonly TimeSpan CompletedRetention = TimeSpan.FromDays(7);
    public static readonly TimeSpan FileRetention = TimeSpan.FromDays(14);

    private readonly OutboxStore _outbox;
    private readonly ConnectorPaths _paths;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;

    public PurgeWorker(OutboxStore outbox, ConnectorPaths paths, ILoggerFactory loggers, TimeProvider time)
    {
        _outbox = outbox ?? throw new ArgumentNullException(nameof(outbox));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _logger = (loggers ?? throw new ArgumentNullException(nameof(loggers))).CreateLogger<PurgeWorker>();
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Clean-up of old results and files failed: {Reason}. Trying again in an hour", ex.Message);
            }

            try
            {
                await Task.Delay(Interval, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    internal async Task<TimeSpan> RunOnceAsync(CancellationToken ct)
    {
        var removed = await _outbox.PurgeAsync(CompletedRetention, ct).ConfigureAwait(false);
        if (removed > 0)
        {
            _logger.LogInformation("Removed {Count} uploaded results older than 7 days from the local queue", removed);
        }

        var cutoff = _time.GetUtcNow().UtcDateTime - FileRetention;
        DeleteOldFiles(_paths.TraceDirectory, "*.log", cutoff);
        DeleteOldFiles(_paths.LogsDirectory, "*.log", cutoff);
        return Interval;
    }

    private void DeleteOldFiles(string directory, string pattern, DateTime cutoffUtc)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(directory, pattern))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < cutoffUtc)
                {
                    File.Delete(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file still open by a reader (Settings live log); it goes next hour.
                _logger.LogDebug("Could not delete {File}: {Reason}", file, ex.Message);
            }
        }
    }
}
