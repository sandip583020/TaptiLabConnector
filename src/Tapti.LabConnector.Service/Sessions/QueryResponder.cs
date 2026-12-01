using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Astm;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Hosting;

namespace Tapti.LabConnector.Service.Sessions;

/// <summary>
/// Answers Sysmex host queries (spec P2–P4): the local order cache first, then one live HMS
/// lookup bounded by <see cref="LiveLookupTimeout"/>, else the machine's "When no order is found"
/// setting (<c>RunDefault</c> → Y, <c>DoNotRun</c> → X). A barcode read failure (<c>ERR…</c>) or a
/// query without a sample id never calls HMS. One log line per query with the sample number and
/// the outcome — never patient data.
/// </summary>
public sealed class QueryResponder : IHostQueryResponder
{
    public const string HostName = "TaptiLabConnector";

    /// <summary>Spec P2: a cache miss waits at most 5 s for HMS.</summary>
    public static readonly TimeSpan DefaultLiveLookupTimeout = TimeSpan.FromSeconds(5);

    private readonly ConfigState _config;
    private readonly OrderCacheStore _cache;
    private readonly ILabCloudApi _api;
    private readonly ConnectorRuntime _runtime;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;

    public QueryResponder(ConfigState config, OrderCacheStore cache, ILabCloudApi api, ConnectorRuntime runtime, ILoggerFactory loggers, TimeProvider time)
        : this(config, cache, api, runtime, loggers, time, DefaultLiveLookupTimeout)
    {
    }

    internal QueryResponder(ConfigState config, OrderCacheStore cache, ILabCloudApi api, ConnectorRuntime runtime, ILoggerFactory loggers, TimeProvider time, TimeSpan liveLookupTimeout)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _logger = (loggers ?? throw new ArgumentNullException(nameof(loggers))).CreateLogger<QueryResponder>();
        _time = time ?? throw new ArgumentNullException(nameof(time));
        LiveLookupTimeout = liveLookupTimeout;
    }

    public TimeSpan LiveLookupTimeout { get; }

    public async Task<IReadOnlyList<string>?> RespondAsync(Guid machineId, string machineName, AstmQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var machine = _config.Current?.Machines?.FirstOrDefault(m => m.LabReportMachineID == machineId);
        if (machine is null || !machine.IsOrderQuery)
        {
            _logger.LogWarning(
                "{Machine} asked which tests to run for sample {SampleNo}, but \"Analyzer asks for orders\" is off for this machine in HMS; no answer sent. Turn it on in HMS, or turn host query off on the analyzer",
                machineName, Describe(query));
            return null;
        }

        var noOrder = machine.DoNotRunWithoutOrder ? OrderReply.DoNotRun : OrderReply.RunDefault;
        var noOrderText = noOrder == OrderReply.DoNotRun ? "the tube is not run" : "the analyzer runs its default tests";

        if (query.SampleId.Length == 0)
        {
            _logger.LogWarning("Order query from {Machine} without a sample id (rack {Rack}, position {Position}): {Outcome}. Work-list mode is not supported — use barcoded tubes",
                machineName, query.Rack ?? "-", query.Position ?? "-", noOrderText);
            return Build(query, Array.Empty<string>(), noOrder);
        }

        if (query.IsBarcodeReadError)
        {
            _logger.LogWarning("Order query from {Machine}: the barcode could not be read ({SampleNo}); {Outcome}. Check the tube label", machineName, query.SampleId, noOrderText);
            return Build(query, Array.Empty<string>(), noOrder);
        }

        var cached = await LookupCacheAsync(query.SampleId, machineId, machineName, ct).ConfigureAwait(false);
        if (cached is { Count: > 0 })
        {
            _logger.LogInformation("Order query from {Machine} for sample {SampleNo}: {Count} tests sent (from the local order list)", machineName, query.SampleId, cached.Count);
            return Build(query, cached, OrderReply.Order);
        }

        var live = await LookupHmsAsync(query.SampleId, machineId, ct).ConfigureAwait(false);
        switch (live)
        {
            case { Codes.Count: > 0 } found:
                _logger.LogInformation("Order query from {Machine} for sample {SampleNo}: {Count} tests sent (asked HMS)", machineName, query.SampleId, found.Codes.Count);
                return Build(query, found.Codes, OrderReply.Order);
            case { Problem: { } problem }:
                _logger.LogWarning("Order query from {Machine} for sample {SampleNo}: {Problem}; {Outcome}", machineName, query.SampleId, problem, noOrderText);
                return Build(query, Array.Empty<string>(), noOrder);
            default:
                _logger.LogInformation("Order query from {Machine} for sample {SampleNo}: no order in HMS; {Outcome}", machineName, query.SampleId, noOrderText);
                return Build(query, Array.Empty<string>(), noOrder);
        }
    }

    private async Task<IReadOnlyList<string>?> LookupCacheAsync(string sampleNo, Guid machineId, string machineName, CancellationToken ct)
    {
        try
        {
            return Sendable(await _cache.GetAsync(sampleNo, machineId, ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("The local order list could not be read for {Machine} ({Reason}); asking HMS instead", machineName, ex.Message);
            return null;
        }
    }

    /// <summary>Codes found (empty = HMS has no order) or the reason HMS could not answer.</summary>
    private async Task<LiveResult> LookupHmsAsync(string sampleNo, Guid machineId, CancellationToken ct)
    {
        if (!_runtime.CanCallHms)
        {
            return new LiveResult([], "the sample is not in the local order list and this connector cannot ask HMS (not paired or revoked)");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(LiveLookupTimeout);
        var call = _api.GetOrderAsync(sampleNo, machineId, timeout.Token);
        CloudCallResult<LabConnectorOrder> result;
        try
        {
            // Bounded on our clock even if the call ignores cancellation: the analyzer is waiting.
            result = await call.WaitAsync(LiveLookupTimeout, _time, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            _ = call.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return new LiveResult([], $"the sample is not in the local order list and HMS did not answer within {LiveLookupTimeout.TotalSeconds:0} seconds");
        }

        switch (result.Kind)
        {
            case CloudCallKind.Ok when result.Data is { } order:
                await RememberAsync(order).ConfigureAwait(false);
                return order.Cancelled ? new LiveResult([], null) : new LiveResult(Sendable(order.Codes) ?? [], null);
            case CloudCallKind.NotFound:
                return new LiveResult([], null);
            case CloudCallKind.Unauthorized:
                _runtime.MarkRevoked();
                return new LiveResult([], "HMS refused this connector's key (revoked) — pair again");
            default:
                return new LiveResult([], $"the sample is not in the local order list and HMS could not be asked ({result.Message ?? result.Kind.ToString()})");
        }
    }

    /// <summary>Keeps a live answer for the analyzer's re-query; a failure only costs another live call.</summary>
    private async Task RememberAsync(LabConnectorOrder order)
    {
        try
        {
            await _cache.PutAsync(order).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("Could not keep the order for sample {SampleNo} in the local list: {Reason}", order.SampleNo, ex.Message);
        }
    }

    /// <summary>Codes that can go to the analyzer, without duplicates; null when none.</summary>
    private IReadOnlyList<string>? Sendable(IReadOnlyList<string>? codes)
    {
        if (codes is null)
        {
            return null;
        }
        var valid = codes.Where(c => c is not null).Select(c => c.Trim()).Distinct(StringComparer.Ordinal).ToList();
        var refused = valid.Where(c => !AstmOrderBuilder.IsValidCode(c)).ToList();
        if (refused.Count > 0)
        {
            _logger.LogWarning("Test codes {Codes} from HMS cannot be sent to the analyzer (blank or containing | \\ ^ &); check the machine's code mapping in HMS", string.Join(", ", refused));
            valid.RemoveAll(c => refused.Contains(c));
        }
        return valid.Count > 0 ? valid : null;
    }

    private IReadOnlyList<string> Build(AstmQuery query, IReadOnlyList<string> codes, OrderReply reply) =>
        AstmOrderBuilder.Build(query, codes, reply, HostName, _time.GetLocalNow().DateTime);

    private static string Describe(AstmQuery query) => query.SampleId.Length > 0 ? query.SampleId : "(no sample id)";

    private sealed record LiveResult(IReadOnlyList<string> Codes, string? Problem);
}
