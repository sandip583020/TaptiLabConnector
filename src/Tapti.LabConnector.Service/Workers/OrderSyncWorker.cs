using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Hosting;

namespace Tapti.LabConnector.Service.Workers;

/// <summary>
/// Every minute, while at least one machine asks for orders: fetches the orders changed since the
/// last sync (<c>GET LabConnector/Orders?since=</c>), page after page while a page is full, into
/// the local order cache that answers host queries. Cancelled bills remove their entries. Entries
/// older than 48 hours are purged.
/// </summary>
public sealed class OrderSyncWorker : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    /// <summary>Upper bound of pages per run (2,000 orders each) so one run cannot loop for ever.</summary>
    public const int MaxPagesPerRun = 50;

    private readonly ILabCloudApi _api;
    private readonly OrderCacheStore _cache;
    private readonly ConfigState _config;
    private readonly ConnectorRuntime _runtime;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private string? _lastLoggedFailure;

    public OrderSyncWorker(ILabCloudApi api, OrderCacheStore cache, ConfigState config, ConnectorRuntime runtime, ILoggerFactory loggers, TimeProvider time)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _logger = (loggers ?? throw new ArgumentNullException(nameof(loggers))).CreateLogger<OrderSyncWorker>();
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
                // Disk or database problem: queries fall back to live HMS lookups meanwhile.
                LogFailureOnce($"The local order list could not be updated: {ex.Message}. Order queries ask HMS directly meanwhile; retrying every minute");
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

    /// <summary>One sync. Returns the number of pages applied.</summary>
    internal async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var connectorId = _runtime.LabConnectorID;
        var machines = _config.Current?.Machines;
        if (!_runtime.CanCallHms || connectorId is null || machines is null || !machines.Any(m => m.IsOrderQuery))
        {
            return 0;
        }

        var since = await _cache.GetSinceAsync(connectorId.Value, ct).ConfigureAwait(false);
        var pages = 0;
        var received = 0;
        while (pages < MaxPagesPerRun)
        {
            var result = await _api.GetOrdersAsync(since, ct).ConfigureAwait(false);
            if (result.Kind == CloudCallKind.Unauthorized)
            {
                _runtime.MarkRevoked();
                LogFailureOnce("HMS refused this connector's key: it was revoked — pair again in Tapti Lab Connector Settings");
                break;
            }
            if (result is not { Kind: CloudCallKind.Ok, Data: { } page })
            {
                LogFailureOnce($"Could not fetch the order list from HMS ({result.Kind}): {result.Message}. Order queries use the local list and live lookups; retrying every minute");
                break;
            }

            var orders = page.Orders ?? new List<LabConnectorOrder>();
            await _cache.ApplyPageAsync(orders, page.ServerTicks, ct).ConfigureAwait(false);
            pages++;
            received += orders.Count;
            _lastLoggedFailure = null;

            if (orders.Count < LabConnectorOrdersPage.PageCap)
            {
                break;
            }
            if (page.ServerTicks <= since)
            {
                // A full page that does not move the position would be fetched again for ever.
                _logger.LogWarning("HMS sent a full page of orders without moving the sync position; the rest follows in the next sync");
                break;
            }
            since = page.ServerTicks;
        }

        if (received > 0)
        {
            _logger.LogInformation("Order list updated from HMS: {Count} changes", received);
        }

        var purged = await _cache.PurgeAsync(ct).ConfigureAwait(false);
        if (purged > 0)
        {
            _logger.LogInformation("Removed {Count} orders older than 48 hours from the local order list", purged);
        }
        return pages;
    }

    private void LogFailureOnce(string text)
    {
        if (text == _lastLoggedFailure)
        {
            return;
        }
        _lastLoggedFailure = text;
        _logger.LogWarning("{Problem}", text);
    }
}
