using Microsoft.Extensions.Time.Testing;
using Tapti.LabConnector.Core;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Hosting;
using Tapti.LabConnector.Service.Workers;

namespace Tapti.LabConnector.Tests;

public sealed class HeartbeatWorkerTests : IDisposable
{
    private readonly TempRoot _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero));
    private readonly FakeCloudApi _api = new();
    private readonly ListLogger _logger = new();
    private readonly ConfigState _config = new();
    private readonly MachineRuntimeRegistry _registry = new();
    private readonly OutboxStore _outbox;
    private readonly ConnectorRuntime _runtime;
    private readonly ConfigSyncWorker _configSync;
    private readonly HeartbeatWorker _worker;

    public HeartbeatWorkerTests()
    {
        _outbox = new OutboxStore(_temp.Paths, new FakeSecretProtector(), _time);
        _runtime = new ConnectorRuntime(WorkerTestData.PairedSettings, hasKey: true, _time);
        _configSync = new ConfigSyncWorker(_api, _config, _runtime, new ConfigCache(_temp.Paths, _logger), _logger, _time);
        _worker = new HeartbeatWorker(_api, _outbox, _runtime, _registry, _config, _configSync, _logger, _time);
    }

    public void Dispose() => _temp.Dispose();

    private static ConnectorConfig Config(string version) =>
        new(WorkerTestData.ConnectorId, "Lab PC", "Active", version, null, new List<MachineConfig>());

    [Fact]
    public async Task Heartbeat_SendsQueueAndMachines_EveryMinute()
    {
        var machine = new MachineRuntimeState(Guid.NewGuid(), "XN-550", "LAN port 5000");
        machine.MarkConnected("192.168.1.20");
        var lastMessage = new DateTime(2026, 11, 30, 5, 0, 0);
        machine.RecordMessage(lastMessage);
        _registry.Register(machine);
        await _outbox.EnqueueAsync(machine.Id, WorkerTestData.Raw("1"), lastMessage);
        _runtime.SetLastError("Cannot reach api.example.com");

        var delay = await _worker.RunOnceAsync(CancellationToken.None);

        delay.Should().Be(TimeSpan.FromSeconds(60));
        var request = _api.HeartbeatCalls.Single();
        request.ConnectorVersion.Should().Be(ConnectorVersion.Current);
        request.QueueLength.Should().Be(1);
        request.LastError.Should().Be("Cannot reach api.example.com");
        request.Machines.Should().ContainSingle().Which.Should().Be(new MachineHeartbeat(machine.Id, true, lastMessage));
        _runtime.LastHmsContactAt.Should().NotBeNull();
        _runtime.HmsStatus.Should().Be("Active");
    }

    [Fact]
    public async Task Heartbeat_CarriesLastRefusedPeer()
    {
        var machine = new MachineRuntimeState(Guid.NewGuid(), "XN-550", "LAN port 5000 (only 192.168.0.10)");
        var refusedAt = new DateTime(2026, 11, 30, 4, 30, 0);
        machine.RecordRefusedPeer("192.168.0.128", refusedAt);
        _registry.Register(machine);

        await _worker.RunOnceAsync(CancellationToken.None);

        _api.HeartbeatCalls.Single().Machines.Should().ContainSingle()
            .Which.Should().Be(new MachineHeartbeat(machine.Id, false, null, "192.168.0.128", refusedAt));
    }

    [Fact]
    public async Task Heartbeat_CarriesLocalIPsAndMachineProblem()
    {
        var machine = new MachineRuntimeState(Guid.NewGuid(), "XN-550", "LAN port 5000");
        machine.RecordProblem("XN-550 sent data that is not ASTM");
        machine.RecordRefusedPeer("192.168.0.128", new DateTime(2026, 11, 30, 4, 30, 0));
        _registry.Register(machine);
        List<System.Net.IPAddress>? analyzers = null;
        var worker = new HeartbeatWorker(_api, _outbox, _runtime, _registry, _config, _configSync, _logger, _time)
        {
            ReadLocalIPs = peers =>
            {
                analyzers = peers.ToList();
                return new List<string> { "192.168.0.5", "10.8.0.2" };
            },
        };

        await worker.RunOnceAsync(CancellationToken.None);

        var request = _api.HeartbeatCalls.Single();
        request.LocalIPs.Should().Equal("192.168.0.5", "10.8.0.2");
        request.Machines.Single().LastProblem.Should().Be("XN-550 sent data that is not ASTM");
        analyzers.Should().ContainSingle().Which.ToString().Should().Be("192.168.0.128", "the refused analyzer's subnet is preferred");
    }

    [Fact]
    public async Task Heartbeat_NewConfigVersion_TriggersConfigRefresh()
    {
        _config.Update(Config("100"));
        _api.OnHeartbeat = _ => new(CloudCallKind.Ok, new HeartbeatResult("Active", "100", null), null);
        await _worker.RunOnceAsync(CancellationToken.None);
        _configSync.IsRefreshRequested.Should().BeFalse("same version, nothing to fetch");

        _api.OnHeartbeat = _ => new(CloudCallKind.Ok, new HeartbeatResult("Active", "200", null), null);
        await _worker.RunOnceAsync(CancellationToken.None);
        _configSync.IsRefreshRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Heartbeat_RevokedStatusOr401_RevokedModeAndStops()
    {
        _api.OnHeartbeat = _ => new(CloudCallKind.Ok, new HeartbeatResult("Revoked", "1", null), null);
        await _worker.RunOnceAsync(CancellationToken.None);
        _runtime.Mode.Should().Be(ConnectorMode.Revoked);

        await _worker.RunOnceAsync(CancellationToken.None);
        _api.HeartbeatCalls.Should().ContainSingle("a revoked connector stops calling HMS");
    }

    [Fact]
    public async Task Heartbeat_401_RevokedMode()
    {
        _api.OnHeartbeat = _ => FakeCloudApi.Fail<HeartbeatResult>(CloudCallKind.Unauthorized, "Connector key not recognised");

        await _worker.RunOnceAsync(CancellationToken.None);

        _runtime.Mode.Should().Be(ConnectorMode.Revoked);
        _runtime.LastError.Should().Contain("pair again");
    }

    [Fact]
    public async Task Heartbeat_Network_UnreachableKeepsGoing()
    {
        _api.OnHeartbeat = _ => FakeCloudApi.Fail<HeartbeatResult>(CloudCallKind.Network, "Cannot reach api.example.com");

        var delay = await _worker.RunOnceAsync(CancellationToken.None);

        delay.Should().Be(TimeSpan.FromSeconds(60));
        _runtime.IsHmsReachable.Should().BeFalse();
        _runtime.LastError.Should().Be("Cannot reach api.example.com");
        _runtime.Mode.Should().Be(ConnectorMode.Paired);
    }

    [Fact]
    public async Task Heartbeat_CountsAsApprovalCheckForUploads()
    {
        var before = _runtime.HeartbeatSequence;

        await _worker.RunOnceAsync(CancellationToken.None);

        _runtime.HeartbeatSequence.Should().Be(before + 1);
    }
}
