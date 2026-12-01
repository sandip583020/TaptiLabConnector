using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Hosting;

namespace Tapti.LabConnector.Service.Workers;

/// <summary>Every 10 s writes <c>status.json</c> for the Settings app and reports newly unreadable results.</summary>
public sealed class StatusWorker : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private readonly OutboxStore _outbox;
    private readonly ConnectorRuntime _runtime;
    private readonly MachineRuntimeRegistry _registry;
    private readonly ConnectorPaths _paths;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private int _reportedUnreadable;

    public StatusWorker(OutboxStore outbox, ConnectorRuntime runtime, MachineRuntimeRegistry registry, ConnectorPaths paths, ILoggerFactory loggers, TimeProvider time)
    {
        _outbox = outbox ?? throw new ArgumentNullException(nameof(outbox));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _logger = (loggers ?? throw new ArgumentNullException(nameof(loggers))).CreateLogger<StatusWorker>();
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                _logger.LogWarning("Could not write the status file: {Reason}", ex.Message);
            }
            catch (Exception ex)
            {
                // Status is diagnostic: log and keep going rather than stop the service.
                _logger.LogError(ex, "Writing the status failed unexpectedly: {Reason}", ex.Message);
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
        var unreadable = await _outbox.CountUnreadableAsync(ct).ConfigureAwait(false);
        if (unreadable > _reportedUnreadable)
        {
            _logger.LogWarning(
                "{New} stored results could not be read and were not sent to HMS ({Total} in the last 30 days). The PC's protection key may have changed; resend these results from the analyzer",
                unreadable - _reportedUnreadable, unreadable);
        }
        _reportedUnreadable = unreadable;
        _runtime.SetUnreadableResultCount(unreadable);

        var localNow = _time.GetLocalNow().DateTime;
        StatusFile.Write(_paths, new ConnectorStatus
        {
            UpdatedAt = localNow,
            ServiceVersion = ConnectorVersion.Current,
            Mode = _runtime.Mode,
            ConnectorStatusFromHms = _runtime.HmsStatus,
            IsHmsReachable = _runtime.IsHmsReachable,
            LastHmsContactAt = _runtime.LastHmsContactAt,
            QueueLength = await _outbox.CountPendingAsync(ct).ConfigureAwait(false),
            LastError = _runtime.LastError,
            UnreadableResultCount = unreadable,
            Machines = _registry.Snapshot(localNow).ToList(),
            LastUpdateResult = UpdateStatusFile.TryRead(_paths),
        });
        return Interval;
    }
}
