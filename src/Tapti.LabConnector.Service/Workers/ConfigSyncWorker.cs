using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Service.Hosting;

namespace Tapti.LabConnector.Service.Workers;

/// <summary>
/// Fetches the machine configuration from HMS at start, when the heartbeat reports a new config
/// version (<see cref="RequestRefresh"/>), and at least every 10 minutes. A failed fetch keeps
/// the last configuration so the analyzers stay connected.
/// </summary>
public sealed class ConfigSyncWorker : BackgroundService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);

    private readonly ILabCloudApi _api;
    private readonly ConfigState _config;
    private readonly ConnectorRuntime _runtime;
    private readonly ConfigCache _cache;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly object _cacheGate = new();
    private TaskCompletionSource _refresh = NewSignal();
    private bool _refreshRequested;
    private string? _lastLoggedFailure;

    public ConfigSyncWorker(ILabCloudApi api, ConfigState config, ConnectorRuntime runtime, ConfigCache cache, ILoggerFactory loggers, TimeProvider time)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        // A revoked connector must not bring its old machines back after a restart.
        _runtime.Revoked += ClearSavedCopy;
        _logger = (loggers ?? throw new ArgumentNullException(nameof(loggers))).CreateLogger<ConfigSyncWorker>();
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    public bool IsRefreshRequested
    {
        get
        {
            lock (_gate)
            {
                return _refreshRequested;
            }
        }
    }

    /// <summary>Fetch the configuration now (HMS reported a new config version).</summary>
    public void RequestRefresh()
    {
        TaskCompletionSource signal;
        lock (_gate)
        {
            _refreshRequested = true;
            signal = _refresh;
        }
        signal.TrySetResult();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var first = true;
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay;
            Task refresh;
            try
            {
                delay = first
                    ? await RunFirstAsync(stoppingToken).ConfigureAwait(false)
                    : await RunOnceAsync(stoppingToken).ConfigureAwait(false);
                first = false;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Never let one bad response or bug stop configuration updates for good.
                first = false;
                _logger.LogError(ex, "Fetching the configuration failed unexpectedly: {Reason}. Retrying in 1 minute", ex.Message);
                delay = RetryInterval;
            }
            lock (_gate)
            {
                refresh = _refreshRequested ? Task.CompletedTask : _refresh.Task;
            }

            try
            {
                await Task.WhenAny(Task.Delay(delay, _time, stoppingToken), refresh).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Service start: machines start at once from the saved configuration (if it belongs to this
    /// connector), then the configuration is fetched from HMS.
    /// </summary>
    internal async Task<TimeSpan> RunFirstAsync(CancellationToken ct)
    {
        CachedConfig? saved = null;
        if (_runtime.CanCallHms && _config.Current is null)
        {
            saved = _cache.TryLoad(_runtime.LabConnectorID);
            if (saved is not null)
            {
                _config.Update(saved.Config);
            }
        }

        var delay = await RunOnceAsync(ct).ConfigureAwait(false);
        if (saved is not null && ReferenceEquals(_config.Current, saved.Config) && !_runtime.IsRevoked)
        {
            _logger.LogInformation("Started from saved settings of {SavedAt} — HMS not reachable yet", saved.SavedAt.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
        }
        return delay;
    }

    internal async Task<TimeSpan> RunOnceAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            _refreshRequested = false;
            _refresh = NewSignal();
        }

        if (!_runtime.CanCallHms)
        {
            return RefreshInterval;
        }

        var result = await _api.GetConfigAsync(ct).ConfigureAwait(false);
        switch (result.Kind)
        {
            case CloudCallKind.Ok when result.Data is { } received:
                var config = received;
                if (config.Machines is null)
                {
                    _logger.LogWarning("HMS sent a configuration with no machine list; treating it as no machines assigned");
                    config = config with { Machines = new List<MachineConfig>() };
                }
                _runtime.RecordHmsAnswer();
                _runtime.SetHmsStatus(config.Status);
                _config.Update(config);
                SaveCopy(config);
                _lastLoggedFailure = null;
                _logger.LogInformation("Configuration received from HMS: {Count} machines (version {Version})", config.Machines.Count, config.ConfigVersion);
                return RefreshInterval;

            case CloudCallKind.Unauthorized:
                _runtime.RecordHmsAnswer();
                _runtime.MarkRevoked();
                _logger.LogError("HMS refused this connector's key: it was revoked — pair again in Tapti Lab Connector Settings");
                return RefreshInterval;

            case CloudCallKind.Network:
                _runtime.RecordNoAnswer(result.Message);
                LogFailureOnce(result);
                return RetryInterval;

            default:
                if (result.Kind != CloudCallKind.Ok)
                {
                    _runtime.RecordHmsAnswer();
                }
                _runtime.SetLastError(result.Message ?? "HMS sent an empty configuration");
                LogFailureOnce(result);
                return RetryInterval;
        }
    }

    /// <summary>
    /// Saves the copy for the next restart unless the connector is revoked. Revocation clears the
    /// copy under the same lock, and the check is repeated after saving, so a revoked connector
    /// never keeps a saved configuration.
    /// </summary>
    private void SaveCopy(ConnectorConfig config)
    {
        lock (_cacheGate)
        {
            if (_runtime.IsRevoked)
            {
                return;
            }
            try
            {
                _cache.Save(config, _time.GetLocalNow().DateTime);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The live configuration is in use; only the copy for the next restart is missing.
                _logger.LogWarning("Could not save a copy of the configuration: {Reason}", ex.Message);
            }
            if (_runtime.IsRevoked)
            {
                _cache.Clear();
            }
        }
    }

    private void ClearSavedCopy()
    {
        lock (_cacheGate)
        {
            _cache.Clear();
        }
    }

    private void LogFailureOnce(CloudCallResult<ConnectorConfig> result)
    {
        var text = $"{result.Kind}: {result.Message}";
        if (text == _lastLoggedFailure)
        {
            return;
        }
        _lastLoggedFailure = text;
        _logger.LogWarning("Could not fetch the configuration from HMS ({Kind}): {Message}. The last configuration stays in use; retrying every minute", result.Kind, result.Message);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
