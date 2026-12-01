using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Tapti.LabConnector.Core;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Hosting;
using Tapti.LabConnector.Service.Workers;

namespace Tapti.LabConnector.Tests;

public sealed class StatusWorkerTests : IDisposable
{
    private readonly TempRoot _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero));
    private readonly ListLogger _logger = new();
    private readonly MachineRuntimeRegistry _registry = new();
    private readonly OutboxStore _outbox;
    private readonly ConnectorRuntime _runtime;
    private readonly StatusWorker _worker;

    public StatusWorkerTests()
    {
        _outbox = new OutboxStore(_temp.Paths, new FakeSecretProtector(), _time);
        _runtime = new ConnectorRuntime(WorkerTestData.PairedSettings, hasKey: true, _time);
        _worker = new StatusWorker(_outbox, _runtime, _registry, _temp.Paths, _logger, _time);
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Status_WritesSnapshot()
    {
        var machine = new MachineRuntimeState(Guid.NewGuid(), "XN-550", "LAN port 5000 (only 192.168.1.20)");
        machine.MarkConnected("192.168.1.20");
        _registry.Register(machine);
        await _outbox.EnqueueAsync(machine.Id, WorkerTestData.Raw("1"), new DateTime(2026, 11, 30, 5, 0, 0));
        _runtime.RecordHeartbeat("Active");
        _runtime.SetLastError("Cannot reach api.example.com");

        var delay = await _worker.RunOnceAsync(CancellationToken.None);

        delay.Should().Be(TimeSpan.FromSeconds(10));
        var status = StatusFile.Read(_temp.Paths)!;
        status.Mode.Should().Be(ConnectorMode.Paired);
        status.ServiceVersion.Should().Be(ConnectorVersion.Current);
        status.ConnectorStatusFromHms.Should().Be("Active");
        status.QueueLength.Should().Be(1);
        status.LastError.Should().Be("Cannot reach api.example.com");
        status.Machines.Should().ContainSingle().Which.IsConnected.Should().BeTrue();
        status.UpdatedAt.Should().Be(_time.GetLocalNow().DateTime);
    }

    [Fact]
    public async Task Status_UnreadableRows_CountedAndWarnedOncePerNewOccurrence()
    {
        var broken = new OutboxStore(_temp.Paths, new BrokenSecretProtector(), _time);
        await broken.EnqueueAsync(Guid.NewGuid(), WorkerTestData.Raw("1"), new DateTime(2026, 11, 30, 5, 0, 0));
        await broken.GetDueAsync(10);

        await _worker.RunOnceAsync(CancellationToken.None);
        await _worker.RunOnceAsync(CancellationToken.None);

        StatusFile.Read(_temp.Paths)!.UnreadableResultCount.Should().Be(1);
        _logger.Messages(LogLevel.Warning).Should().ContainSingle(m => m.Contains("could not be read"));

        await broken.EnqueueAsync(Guid.NewGuid(), WorkerTestData.Raw("2"), new DateTime(2026, 11, 30, 5, 0, 0));
        await broken.GetDueAsync(10);
        await _worker.RunOnceAsync(CancellationToken.None);

        StatusFile.Read(_temp.Paths)!.UnreadableResultCount.Should().Be(2);
        _logger.Messages(LogLevel.Warning).Where(m => m.Contains("could not be read")).Should().HaveCount(2);
    }
}
