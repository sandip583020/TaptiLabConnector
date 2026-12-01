using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Hosting;
using Tapti.LabConnector.Service.Workers;

namespace Tapti.LabConnector.Tests;

public sealed class ConfigSyncWorkerTests : IDisposable
{
    private readonly TempRoot _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero));
    private readonly FakeCloudApi _api = new();
    private readonly ListLogger _logger = new();
    private readonly ConfigState _config = new();

    public void Dispose() => _temp.Dispose();

    private ConfigCache NewCache() => new(_temp.Paths, _logger);

    private (ConfigSyncWorker Worker, ConnectorRuntime Runtime) NewWorker(ConnectorSettings? settings = null)
    {
        var runtime = new ConnectorRuntime(settings ?? WorkerTestData.PairedSettings, hasKey: true, _time);
        return (new ConfigSyncWorker(_api, _config, runtime, NewCache(), _logger, _time), runtime);
    }

    private static MachineConfig Machine(int port = 5000) =>
        new(Guid.Parse("0b6c1f0e-2222-4b4b-8c8c-000000000002"), "XN-550", "SysmexXnL", "Astm1381", "Lan", port, "192.168.1.20", null, null, null, null, null);

    private static ConnectorConfig ConfigFor(Guid connectorId, string version = "42", string status = "Active") =>
        new(connectorId, "Lab PC", status, version, null, [Machine()]);

    [Fact]
    public async Task ConfigSync_Ok_UpdatesState()
    {
        var config = ConfigFor(WorkerTestData.ConnectorId, status: "WaitingForApproval");
        _api.OnConfig = () => new(CloudCallKind.Ok, config, null);
        var changed = 0;
        _config.Changed += () => changed++;
        var (worker, runtime) = NewWorker();
        worker.RequestRefresh();

        var delay = await worker.RunOnceAsync(CancellationToken.None);

        _config.Current.Should().BeSameAs(config);
        changed.Should().Be(1);
        delay.Should().Be(TimeSpan.FromMinutes(10));
        worker.IsRefreshRequested.Should().BeFalse("the refresh was served");
        runtime.HmsStatus.Should().Be("WaitingForApproval");
        runtime.IsHmsReachable.Should().BeTrue();
    }

    [Fact]
    public async Task ConfigSync_Ok_SavesConfigFileWithoutSecrets()
    {
        _api.OnConfig = () => new(CloudCallKind.Ok, ConfigFor(WorkerTestData.ConnectorId), null);
        var (worker, _) = NewWorker();

        await worker.RunOnceAsync(CancellationToken.None);

        File.Exists(_temp.Paths.ConfigPath).Should().BeTrue();
        var text = File.ReadAllText(_temp.Paths.ConfigPath);
        text.Should().Contain("\"labReportMachineID\"").And.Contain("\"savedAt\":\"2026-11-30T");
        text.Should().NotContain("lck_").And.NotContain("connectorKey");
        var cached = NewCache().TryLoad(WorkerTestData.ConnectorId)!;
        cached.Config.Machines.Should().ContainSingle().Which.Should().Be(Machine());
        cached.SavedAt.Should().Be(_time.GetLocalNow().DateTime);
        Directory.GetFiles(_temp.Paths.Root, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public async Task ConfigSync_HmsUnreachableAtStart_StartsFromSavedConfigAndLogs()
    {
        NewCache().Save(ConfigFor(WorkerTestData.ConnectorId), new DateTime(2026, 11, 29, 18, 45, 0));
        _api.OnConfig = () => FakeCloudApi.Fail<ConnectorConfig>(CloudCallKind.Network, "Cannot reach api.example.com");
        var (worker, _) = NewWorker();

        var delay = await worker.RunFirstAsync(CancellationToken.None);

        _config.Current.Should().NotBeNull();
        _config.Current!.Machines.Should().ContainSingle().Which.MachineName.Should().Be("XN-550");
        delay.Should().Be(TimeSpan.FromMinutes(1));
        _logger.Messages(LogLevel.Information).Should().Contain("Started from saved settings of 2026-11-29 18:45 — HMS not reachable yet");
    }

    [Fact]
    public async Task ConfigSync_HmsReachableAtStart_FreshConfigWinsNoSavedSettingsLine()
    {
        NewCache().Save(ConfigFor(WorkerTestData.ConnectorId, version: "1"), new DateTime(2026, 11, 29, 18, 45, 0));
        var fresh = ConfigFor(WorkerTestData.ConnectorId, version: "2");
        _api.OnConfig = () => new(CloudCallKind.Ok, fresh, null);
        var (worker, _) = NewWorker();

        await worker.RunFirstAsync(CancellationToken.None);

        _config.Current.Should().BeSameAs(fresh);
        _logger.Messages(LogLevel.Information).Should().NotContain(m => m.StartsWith("Started from saved settings", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConfigSync_SavedConfigOfAnotherConnector_Ignored()
    {
        NewCache().Save(ConfigFor(Guid.NewGuid()), new DateTime(2026, 11, 29, 18, 45, 0));
        _api.OnConfig = () => FakeCloudApi.Fail<ConnectorConfig>(CloudCallKind.Network, "Cannot reach api.example.com");
        var (worker, _) = NewWorker();

        await worker.RunFirstAsync(CancellationToken.None);

        _config.Current.Should().BeNull("a configuration saved for a previous pairing is not used");
    }

    [Fact]
    public void ConfigCache_CorruptFile_IgnoredWithWarning()
    {
        File.WriteAllText(_temp.Paths.ConfigPath, "{ not json");

        NewCache().TryLoad(WorkerTestData.ConnectorId).Should().BeNull();

        _logger.Messages(LogLevel.Warning).Should().Contain(m => m.Contains("config.json"));
    }

    [Fact]
    public async Task ConfigSync_Failure_KeepsLastConfigAndRetriesSooner()
    {
        var (worker, runtime) = NewWorker();
        await worker.RunOnceAsync(CancellationToken.None);
        var previous = _config.Current;
        _api.OnConfig = () => FakeCloudApi.Fail<ConnectorConfig>(CloudCallKind.Network, "Cannot reach api.example.com");

        var delay = await worker.RunOnceAsync(CancellationToken.None);

        _config.Current.Should().BeSameAs(previous, "the machines keep running on the last known config");
        delay.Should().Be(TimeSpan.FromMinutes(1));
        runtime.LastError.Should().Be("Cannot reach api.example.com");
    }

    [Fact]
    public async Task ConfigSync_401_RevokedStopsCallingAndClearsSavedConfig()
    {
        NewCache().Save(ConfigFor(WorkerTestData.ConnectorId), new DateTime(2026, 11, 29, 18, 45, 0));
        _api.OnConfig = () => FakeCloudApi.Fail<ConnectorConfig>(CloudCallKind.Unauthorized, "Connector key not recognised");
        var (worker, runtime) = NewWorker();

        await worker.RunOnceAsync(CancellationToken.None);
        await worker.RunOnceAsync(CancellationToken.None);

        runtime.Mode.Should().Be(ConnectorMode.Revoked);
        _api.ConfigCalls.Should().Be(1);
        File.Exists(_temp.Paths.ConfigPath).Should().BeFalse();
    }

    [Fact]
    public void ConfigSync_RevokedByAnotherWorker_ClearsSavedConfig()
    {
        NewCache().Save(ConfigFor(WorkerTestData.ConnectorId), new DateTime(2026, 11, 29, 18, 45, 0));
        var (_, runtime) = NewWorker();

        runtime.MarkRevoked();

        File.Exists(_temp.Paths.ConfigPath).Should().BeFalse("heartbeat or upload saw the revocation");
    }

    [Fact]
    public async Task ConfigSync_CaptureMode_NoCall()
    {
        var (worker, _) = NewWorker(WorkerTestData.PairedSettings with { CaptureOnly = true });

        await worker.RunFirstAsync(CancellationToken.None);

        _api.ConfigCalls.Should().Be(0);
        _config.Current.Should().BeNull();
    }

    [Fact]
    public async Task ConfigSync_NullMachines_TreatedAsEmptyWithWarning()
    {
        _api.OnConfig = () => new(CloudCallKind.Ok, new ConnectorConfig(WorkerTestData.ConnectorId, "Lab PC", "Active", "7", null, null!), null);
        var (worker, _) = NewWorker();

        await worker.RunOnceAsync(CancellationToken.None);

        _config.Current!.Machines.Should().BeEmpty();
        _logger.Messages(LogLevel.Warning).Should().Contain(m => m.Contains("no machine list"));
    }

    [Fact]
    public async Task ConfigSync_UnexpectedError_LoggedAndRetried()
    {
        var calls = 0;
        _api.OnConfig = () => Interlocked.Increment(ref calls) == 1
            ? throw new InvalidOperationException("unexpected failure")
            : new CloudCallResult<ConnectorConfig>(CloudCallKind.Ok, ConfigFor(WorkerTestData.ConnectorId), null);
        var (worker, _) = NewWorker();

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await NetTestHelpers.WaitUntilAsync(() => _logger.Messages(LogLevel.Error).Any(m => m.Contains("unexpected failure")), "the error is logged");
            await NetTestHelpers.WaitUntilAsync(() =>
            {
                _time.Advance(TimeSpan.FromMinutes(1));
                return _config.Current is not null;
            }, "the worker keeps running and retries");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }
}
