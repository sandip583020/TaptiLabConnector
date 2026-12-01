using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Tapti.LabConnector.Core.Astm;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Hosting;
using Tapti.LabConnector.Service.Sessions;
using Tapti.LabConnector.Service.Workers;

namespace Tapti.LabConnector.Tests;

/// <summary>Order cache, order sync and query answering (spec P2–P4).</summary>
public sealed class QueryResponderTests : IDisposable
{
    private static readonly Guid MachineId = Guid.Parse("bbbbbbbb-1111-2222-3333-444444444444");
    private static readonly Guid OtherMachineId = Guid.Parse("cccccccc-1111-2222-3333-444444444444");

    private readonly TempRoot _temp = new();
    private readonly ListLogger _logger = new();
    private readonly FakeCloudApi _api = new();
    private readonly ConfigState _config = new();
    private readonly OrderCacheStore _cache;
    private readonly ConnectorRuntime _runtime;

    public QueryResponderTests()
    {
        _cache = new OrderCacheStore(_temp.Paths, TimeProvider.System);
        _runtime = new ConnectorRuntime(WorkerTestData.PairedSettings, hasKey: true, TimeProvider.System);
        SetMachines(Machine(MachineId, isOrderQuery: true));
    }

    public void Dispose() => _temp.Dispose();

    private static MachineConfig Machine(Guid id, bool isOrderQuery, string? noOrderAction = null) =>
        new(id, "XN-550", "SysmexXnL", "Astm1381", "Lan", 5000, "127.0.0.1", null, null, null, null, null, isOrderQuery, noOrderAction);

    private void SetMachines(params MachineConfig[] machines) =>
        _config.Update(new ConnectorConfig(WorkerTestData.ConnectorId, "Lab PC", "Active", "1", null, machines.ToList()));

    private QueryResponder NewResponder(TimeSpan? liveTimeout = null) =>
        new(_config, _cache, _api, _runtime, _logger, TimeProvider.System, liveTimeout ?? QueryResponder.DefaultLiveLookupTimeout);

    private static AstmQuery Query(string sampleId) => new(sampleId, "B", "1", "1");

    private static LabConnectorOrder Order(string sampleNo, Guid machineId, bool cancelled = false, params string[] codes) =>
        new(sampleNo, machineId, codes.ToList(), cancelled);

    private static string[] Fields(IReadOnlyList<string>? records) => records![1].Split('|');

    private static string ReportType(IReadOnlyList<string>? records) => Fields(records)[25];

    private static string Tests(IReadOnlyList<string>? records) => Fields(records)[4];

    [Fact]
    public async Task Cache_CancelledEntry_Removed()
    {
        await _cache.GetSinceAsync(WorkerTestData.ConnectorId);
        await _cache.ApplyPageAsync(new[] { Order("2611300042", MachineId, false, "WBC", "RBC") }, 10);
        (await _cache.GetAsync("2611300042", MachineId)).Should().Equal("WBC", "RBC");

        await _cache.ApplyPageAsync(new[] { Order("2611300042", MachineId, cancelled: true) }, 20);

        (await _cache.GetAsync("2611300042", MachineId)).Should().BeNull();
        (await _cache.GetSinceAsync(WorkerTestData.ConnectorId)).Should().Be(20);
        var reply = await NewResponder().RespondAsync(MachineId, "XN-550", Query("2611300042"), CancellationToken.None);
        ReportType(reply).Should().Be("Y", "the bill was cancelled: the machine's no-order action applies");
        Tests(reply).Should().BeEmpty();
    }

    [Fact]
    public async Task Cache_OrdersAreKeptPerMachine()
    {
        await _cache.ApplyPageAsync(new[] { Order("77", MachineId, false, "WBC"), Order("77", OtherMachineId, false, "RET%") }, 5);

        (await _cache.GetAsync("77", MachineId)).Should().Equal("WBC");
        (await _cache.GetAsync("77", OtherMachineId)).Should().Equal("RET%");
    }

    [Fact]
    public async Task Cache_RepairedToAnotherConnector_StartsEmpty()
    {
        await _cache.GetSinceAsync(WorkerTestData.ConnectorId);
        await _cache.ApplyPageAsync(new[] { Order("77", MachineId, false, "WBC") }, 99);

        (await _cache.GetSinceAsync(Guid.NewGuid())).Should().Be(0);
        (await _cache.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Cache_EntriesOlderThan48Hours_ExpireAndArePurged()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 4, 30, 0, TimeSpan.Zero));
        var cache = new OrderCacheStore(_temp.Paths, time);
        await cache.ApplyPageAsync(new[] { Order("77", MachineId, false, "WBC") }, 1);

        time.Advance(TimeSpan.FromHours(48) + TimeSpan.FromMinutes(1));

        (await cache.GetAsync("77", MachineId)).Should().BeNull();
        (await cache.PurgeAsync()).Should().Be(1);
        (await cache.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Cache_ExpiresAtFromHms_Honoured()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 4, 30, 0, TimeSpan.Zero));
        var cache = new OrderCacheStore(_temp.Paths, time);
        // HMS sends local wall-clock time.
        var expiresLocal = time.GetUtcNow().UtcDateTime.AddHours(1).ToLocalTime();
        await cache.ApplyPageAsync(new[] { Order("77", MachineId, false, "WBC") with { ExpiresAt = DateTime.SpecifyKind(expiresLocal, DateTimeKind.Unspecified) } }, 1);

        time.Advance(TimeSpan.FromMinutes(59));
        (await cache.GetAsync("77", MachineId)).Should().Equal("WBC");

        time.Advance(TimeSpan.FromMinutes(2));
        (await cache.GetAsync("77", MachineId)).Should().BeNull("HMS's expiry passed, long before 48 hours");
        (await cache.PurgeAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Cache_NoExpiresAt_UpdateDoesNotExtendFirst48Hours()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 4, 30, 0, TimeSpan.Zero));
        var cache = new OrderCacheStore(_temp.Paths, time);
        await cache.ApplyPageAsync(new[] { Order("77", MachineId, false, "WBC") }, 1);

        time.Advance(TimeSpan.FromHours(47));
        await cache.ApplyPageAsync(new[] { Order("77", MachineId, false, "WBC", "RBC") }, 2);
        (await cache.GetAsync("77", MachineId)).Should().Equal("WBC", "RBC");

        time.Advance(TimeSpan.FromHours(2));
        (await cache.GetAsync("77", MachineId)).Should().BeNull("48 hours from the first receipt, not from the update");
    }

    [Fact]
    public async Task Cache_LaterExpiresAtFromHms_Replaces48HourDefault()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 4, 30, 0, TimeSpan.Zero));
        var cache = new OrderCacheStore(_temp.Paths, time);
        await cache.ApplyPageAsync(new[] { Order("77", MachineId, false, "WBC") }, 1);
        var expiresLocal = time.GetUtcNow().UtcDateTime.AddHours(72).ToLocalTime();
        await cache.ApplyPageAsync(new[] { Order("77", MachineId, false, "WBC") with { ExpiresAt = expiresLocal } }, 2);

        time.Advance(TimeSpan.FromHours(60));

        (await cache.GetAsync("77", MachineId)).Should().Equal("WBC");
    }

    [Fact]
    public async Task Query_CacheHit_RepliesWithCodes()
    {
        await _cache.ApplyPageAsync(new[] { Order("2611300042", MachineId, false, "WBC", "RBC", "HGB") }, 10);

        var reply = await NewResponder().RespondAsync(MachineId, "XN-550", Query("2611300042"), CancellationToken.None);

        ReportType(reply).Should().Be("Q");
        Tests(reply).Should().Be("^^^^WBC\\^^^^RBC\\^^^^HGB");
        Fields(reply)[2].Should().Be("^^" + "2611300042".PadLeft(22) + "^B");
        _api.OrderLookups.Should().BeEmpty("a cached order needs no call to HMS");
        _logger.Messages(LogLevel.Information).Should().Contain(m => m.Contains("2611300042") && m.Contains("3 tests"));
    }

    [Fact]
    public async Task Query_CacheMissLiveHit_Replies()
    {
        _api.OnOrder = (sample, machine, _) => Task.FromResult(new CloudCallResult<LabConnectorOrder>(CloudCallKind.Ok, Order(sample, machine, false, "PLT", "WBC"), null));

        var reply = await NewResponder().RespondAsync(MachineId, "XN-550", Query("2611300099"), CancellationToken.None);

        ReportType(reply).Should().Be("Q");
        Tests(reply).Should().Be("^^^^PLT\\^^^^WBC");
        _api.OrderLookups.Should().ContainSingle().Which.Should().Be(("2611300099", MachineId));
        (await _cache.GetAsync("2611300099", MachineId)).Should().Equal("PLT", "WBC");
    }

    [Fact]
    public async Task Query_CacheMissLiveNotFound_NoOrderAction()
    {
        SetMachines(Machine(MachineId, isOrderQuery: true, noOrderAction: "DoNotRun"));

        var reply = await NewResponder().RespondAsync(MachineId, "XN-550", Query("404"), CancellationToken.None);

        ReportType(reply).Should().Be("X", "the machine is set to not run tubes without an order");
        _logger.Messages(LogLevel.Information).Should().Contain(m => m.Contains("404") && m.Contains("no order in HMS"));
    }

    [Fact]
    public async Task Query_CacheMissHmsDown_NoOrderActionWithinDeadline()
    {
        SetMachines(Machine(MachineId, isOrderQuery: true, noOrderAction: "DoNotRun"));
        var hung = new TaskCompletionSource<CloudCallResult<LabConnectorOrder>>();
        _api.OnOrder = (_, _, _) => hung.Task; // ignores cancellation, never answers

        var watch = Stopwatch.StartNew();
        var reply = await NewResponder(TimeSpan.FromMilliseconds(300)).RespondAsync(MachineId, "XN-550", Query("2611300100"), CancellationToken.None);

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        ReportType(reply).Should().Be("X");
        _logger.Messages(LogLevel.Warning).Should().Contain(m => m.Contains("2611300100") && m.Contains("did not answer"));
    }

    [Fact]
    public async Task Query_CacheMissHmsNetworkError_RunDefault()
    {
        _api.OnOrder = (_, _, _) => Task.FromResult(FakeCloudApi.Fail<LabConnectorOrder>(CloudCallKind.Network, "Cannot reach api.example.com"));

        var reply = await NewResponder().RespondAsync(MachineId, "XN-550", Query("55"), CancellationToken.None);

        ReportType(reply).Should().Be("Y");
        _logger.Messages(LogLevel.Warning).Should().Contain(m => m.Contains("55") && m.Contains("Cannot reach"));
    }

    [Fact]
    public async Task Query_ErrBarcode_NoLiveCall()
    {
        var reply = await NewResponder().RespondAsync(MachineId, "XN-550", Query("ERR0000001"), CancellationToken.None);

        ReportType(reply).Should().Be("Y");
        _api.OrderLookups.Should().BeEmpty("a barcode read failure is never looked up");
        _logger.Messages(LogLevel.Warning).Should().Contain(m => m.Contains("barcode could not be read"));
    }

    [Fact]
    public async Task Query_NoSampleId_NoLiveCall()
    {
        var reply = await NewResponder().RespondAsync(MachineId, "XN-550", new AstmQuery(string.Empty, "A", "3", "4"), CancellationToken.None);

        ReportType(reply).Should().Be("Y");
        _api.OrderLookups.Should().BeEmpty();
    }

    [Fact]
    public async Task Query_NotOrderQueryMachine_Ignored()
    {
        SetMachines(Machine(MachineId, isOrderQuery: false));
        await _cache.ApplyPageAsync(new[] { Order("2611300042", MachineId, false, "WBC") }, 10);

        var reply = await NewResponder().RespondAsync(MachineId, "XN-550", Query("2611300042"), CancellationToken.None);

        reply.Should().BeNull();
        _api.OrderLookups.Should().BeEmpty();
        _logger.Messages(LogLevel.Warning).Should().Contain(m => m.Contains("Analyzer asks for orders") && m.Contains("2611300042"));
    }

    [Fact]
    public async Task Query_InvalidCodeFromHms_Dropped()
    {
        await _cache.ApplyPageAsync(new[] { Order("88", MachineId, false, "WBC", "BAD|CODE") }, 10);

        var reply = await NewResponder().RespondAsync(MachineId, "XN-550", Query("88"), CancellationToken.None);

        Tests(reply).Should().Be("^^^^WBC");
        _logger.Messages(LogLevel.Warning).Should().Contain(m => m.Contains("BAD|CODE"));
    }

    [Fact]
    public async Task Query_OneLogLinePerQuery()
    {
        await _cache.ApplyPageAsync(new[] { Order("2611300042", MachineId, false, "WBC") }, 10);

        await NewResponder().RespondAsync(MachineId, "XN-550", Query("2611300042"), CancellationToken.None);

        _logger.Entries.Should().ContainSingle("one log line per query");
    }

    private OrderSyncWorker NewSyncWorker() => new(_api, _cache, _config, _runtime, _logger, TimeProvider.System);

    [Fact]
    public async Task OrderSync_FullPage_LoopsAndPersistsSince()
    {
        var full = Enumerable.Range(0, LabConnectorOrdersPage.PageCap).Select(i => Order($"S{i}", MachineId, false, "WBC")).ToList();
        _api.OnOrders = since => since switch
        {
            0 => new(CloudCallKind.Ok, new LabConnectorOrdersPage(100, full), null),
            100 => new(CloudCallKind.Ok, new LabConnectorOrdersPage(200, new List<LabConnectorOrder> { Order("S1", MachineId, cancelled: true) }), null),
            _ => new(CloudCallKind.Ok, new LabConnectorOrdersPage(since, new List<LabConnectorOrder>()), null),
        };

        (await NewSyncWorker().RunOnceAsync(CancellationToken.None)).Should().Be(2);

        _api.OrdersCalls.Should().Equal(0, 100);
        (await _cache.CountAsync()).Should().Be(LabConnectorOrdersPage.PageCap - 1);
        (await _cache.GetAsync("S1", MachineId)).Should().BeNull();

        await NewSyncWorker().RunOnceAsync(CancellationToken.None);
        _api.OrdersCalls.Last().Should().Be(200, "the next sync continues from the stored position");
    }

    [Fact]
    public async Task OrderSync_NoOrderQueryMachine_NoCall()
    {
        SetMachines(Machine(MachineId, isOrderQuery: false));

        (await NewSyncWorker().RunOnceAsync(CancellationToken.None)).Should().Be(0);

        _api.OrdersCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task OrderSync_HmsDown_KeepsCacheAndPosition()
    {
        await _cache.GetSinceAsync(WorkerTestData.ConnectorId);
        await _cache.ApplyPageAsync(new[] { Order("77", MachineId, false, "WBC") }, 42);
        _api.OnOrders = _ => FakeCloudApi.Fail<LabConnectorOrdersPage>(CloudCallKind.Network, "Cannot reach api.example.com");

        var worker = NewSyncWorker();
        await worker.RunOnceAsync(CancellationToken.None);
        await worker.RunOnceAsync(CancellationToken.None);

        (await _cache.GetAsync("77", MachineId)).Should().Equal("WBC");
        (await _cache.GetSinceAsync(WorkerTestData.ConnectorId)).Should().Be(42);
        _logger.Messages(LogLevel.Warning).Should().ContainSingle(m => m.Contains("Cannot reach"));
    }

    [Fact]
    public async Task OrderSync_Unauthorized_MarksRevoked()
    {
        _api.OnOrders = _ => FakeCloudApi.Fail<LabConnectorOrdersPage>(CloudCallKind.Unauthorized, "revoked");

        await NewSyncWorker().RunOnceAsync(CancellationToken.None);

        _runtime.IsRevoked.Should().BeTrue();
    }
}
