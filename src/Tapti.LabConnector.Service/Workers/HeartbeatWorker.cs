using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Network;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Hosting;

namespace Tapti.LabConnector.Service.Workers;

/// <summary>
/// Every 60 s tells HMS the connector is alive (version, queue length, last error, machine links)
/// and reads back its status and config version.
/// </summary>
public sealed class HeartbeatWorker : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private readonly ILabCloudApi _api;
    private readonly OutboxStore _outbox;
    private readonly ConnectorRuntime _runtime;
    private readonly MachineRuntimeRegistry _registry;
    private readonly ConfigState _config;
    private readonly ConfigSyncWorker _configSync;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private string? _lastLoggedFailure;
    private bool _updateWarningLogged;

    /// <summary>Reads this PC's LAN addresses given the analyzers' addresses (subnet preference). Settable for tests.</summary>
    internal Func<IEnumerable<IPAddress>, List<string>> ReadLocalIPs { get; init; } = LocalAddresses.Current;

    public HeartbeatWorker(
        ILabCloudApi api,
        OutboxStore outbox,
        ConnectorRuntime runtime,
        MachineRuntimeRegistry registry,
        ConfigState config,
        ConfigSyncWorker configSync,
        ILoggerFactory loggers,
        TimeProvider time)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _outbox = outbox ?? throw new ArgumentNullException(nameof(outbox));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _configSync = configSync ?? throw new ArgumentNullException(nameof(configSync));
        _logger = (loggers ?? throw new ArgumentNullException(nameof(loggers))).CreateLogger<HeartbeatWorker>();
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
                _logger.LogError(ex, "Heartbeat failed: {Reason}", ex.Message);
                delay = Interval;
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

    internal async Task<TimeSpan> RunOnceAsync(CancellationToken ct)
    {
        if (!_runtime.CanCallHms)
        {
            return Interval;
        }

        var localNow = _time.GetLocalNow().DateTime;
        var snapshot = _registry.Snapshot(localNow);
        var machines = snapshot
            .Select(m => new MachineHeartbeat(m.Id, m.IsConnected, m.LastMessageAt, m.RefusedPeerIP, m.RefusedAt, m.LastProblem))
            .ToList();
        var request = new HeartbeatRequest(
            ConnectorVersion.Current,
            await _outbox.CountPendingAsync(ct).ConfigureAwait(false),
            _runtime.LastError,
            machines,
            ReadLocalIPs(AnalyzerAddresses(snapshot)));

        var result = await _api.HeartbeatAsync(request, ct).ConfigureAwait(false);
        switch (result.Kind)
        {
            case CloudCallKind.Ok when result.Data is { } data:
                _runtime.RecordHeartbeat(data.Status);
                _lastLoggedFailure = null;
                if (_runtime.IsRevoked)
                {
                    _logger.LogError("HMS reports this connector as revoked — pair again in Tapti Lab Connector Settings");
                }
                if (!string.Equals(data.ConfigVersion, _config.Current?.ConfigVersion, StringComparison.Ordinal))
                {
                    _configSync.RequestRefresh();
                }
                WarnIfOutdated(data.MinimumConnectorVersion);
                break;

            case CloudCallKind.Unauthorized:
                _runtime.RecordHmsAnswer();
                _runtime.MarkRevoked();
                _logger.LogError("HMS refused this connector's key: it was revoked — pair again in Tapti Lab Connector Settings");
                break;

            case CloudCallKind.Network:
                _runtime.RecordNoAnswer(result.Message);
                LogFailureOnce(result);
                break;

            default:
                if (result.Kind != CloudCallKind.Ok)
                {
                    _runtime.RecordHmsAnswer();
                }
                _runtime.SetLastError(result.Message);
                LogFailureOnce(result);
                break;
        }

        return Interval;
    }

    /// <summary>Every analyzer address known: configured allowed IPs, connected peers and refused peers.</summary>
    private List<IPAddress> AnalyzerAddresses(IReadOnlyList<MachineStatus> snapshot)
    {
        var texts = (_config.Current?.Machines ?? new List<MachineConfig>()).Select(m => m.AllowedPeerIP)
            .Concat(snapshot.SelectMany(m => new[] { m.PeerIP, m.RefusedPeerIP }));
        var addresses = new List<IPAddress>();
        foreach (var text in texts)
        {
            if (!string.IsNullOrWhiteSpace(text) && IPAddress.TryParse(text, out var address))
            {
                addresses.Add(address);
            }
        }
        return addresses;
    }

    private void WarnIfOutdated(string? minimumVersion)
    {
        if (_updateWarningLogged || !Version.TryParse(minimumVersion, out var minimum) || !Version.TryParse(ConnectorVersion.Current, out var current))
        {
            return;
        }
        if (current < minimum)
        {
            _updateWarningLogged = true;
            _logger.LogWarning("HMS needs Tapti Lab Connector {Minimum} or later; this PC runs {Current}. Install the latest version", minimumVersion, ConnectorVersion.Current);
        }
    }

    private void LogFailureOnce<T>(CloudCallResult<T> result)
    {
        var text = $"{result.Kind}: {result.Message}";
        if (text == _lastLoggedFailure)
        {
            return;
        }
        _lastLoggedFailure = text;
        _logger.LogWarning("Heartbeat to HMS failed ({Kind}): {Message}", result.Kind, result.Message);
    }
}
