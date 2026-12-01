using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Messages;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Hosting;
using Tapti.LabConnector.Service.Workers;

namespace Tapti.LabConnector.Tests;

public sealed class UploadWorkerTests : IDisposable
{
    private static readonly DateTime Received = new(2026, 11, 30, 4, 30, 0);
    private readonly TempRoot _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero));
    private readonly FakeCloudApi _api = new();
    private readonly ListLogger _logger = new();
    private readonly OutboxStore _outbox;
    private readonly Guid _machine = Guid.NewGuid();

    public UploadWorkerTests()
    {
        _outbox = new OutboxStore(_temp.Paths, new FakeSecretProtector(), _time);
    }

    public void Dispose() => _temp.Dispose();

    private (UploadWorker Worker, ConnectorRuntime Runtime) NewWorker(ConnectorSettings? settings = null, bool hasKey = true)
    {
        var runtime = new ConnectorRuntime(settings ?? WorkerTestData.PairedSettings, hasKey, _time);
        return (new UploadWorker(_api, _outbox, runtime, _logger, _time), runtime);
    }

    private async Task<List<string>> EnqueueAsync(int count, int padTo = 0)
    {
        var hashes = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var raw = WorkerTestData.Raw($"S{i:D4}", padTo);
            await _outbox.EnqueueAsync(_machine, raw, Received);
            hashes.Add(MessageHash.Compute(_machine, raw));
        }
        return hashes;
    }

    [Fact]
    public async Task Upload_Ok_MarksOutcomes()
    {
        var hashes = await EnqueueAsync(3);
        _api.OnResults = r => new(CloudCallKind.Ok, new ResultsResponse(
        [
            new(hashes[0], "Accepted", null),
            new(hashes[1], "Duplicate", null),
            new(hashes[2], "Rejected", "Machine is not interfaced in HMS"),
        ]), null);
        var (worker, runtime) = NewWorker();

        await worker.RunOnceAsync(CancellationToken.None);

        _api.ResultsCalls.Should().ContainSingle();
        var request = _api.ResultsCalls.Single();
        request.Items.Select(i => i.MessageHash).Should().Equal(hashes);
        request.Items[0].LabReceivedAt.Should().Be(Received);
        request.Items[0].LabReportMachineID.Should().Be(_machine);
        (await _outbox.CountPendingAsync()).Should().Be(0);
        _logger.Messages(LogLevel.Warning).Should().Contain(m => m.Contains("Machine is not interfaced in HMS"));
        runtime.IsHmsReachable.Should().BeTrue();
    }

    [Fact]
    public async Task Upload_ItemMissingFromResponse_RetriedNotRejected()
    {
        var hashes = await EnqueueAsync(2);
        _api.OnResults = _ => new(CloudCallKind.Ok, new ResultsResponse([new(hashes[0], "Accepted", null)]), null);
        var (worker, _) = NewWorker();

        await worker.RunOnceAsync(CancellationToken.None);

        (await _outbox.CountPendingAsync()).Should().Be(1);
        (await _outbox.GetDueAsync(10)).Should().BeEmpty("the unanswered item waits for its backoff");
    }

    [Fact]
    public async Task Upload_401_StopsAndKeepsQueue()
    {
        await EnqueueAsync(40);
        _api.OnResults = _ => FakeCloudApi.Fail<ResultsResponse>(CloudCallKind.Unauthorized, "Connector key not recognised");
        var (worker, runtime) = NewWorker();

        await worker.RunOnceAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromHours(1));
        var step = await worker.RunOnceAsync(CancellationToken.None);

        _api.ResultsCalls.Should().ContainSingle("no retry loop after the connector was revoked");
        runtime.Mode.Should().Be(ConnectorMode.Revoked);
        runtime.LastError.Should().Contain("pair again");
        (await _outbox.CountPendingAsync()).Should().Be(40);
        step.Delay.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(10));
        _logger.Messages(LogLevel.Error).Should().ContainSingle(m => m.Contains("revoked") && m.Contains("pair again"));
    }

    [Fact]
    public async Task Upload_403_WaitsNoRetryStorm()
    {
        await EnqueueAsync(5);
        _api.OnResults = _ => FakeCloudApi.Fail<ResultsResponse>(CloudCallKind.Forbidden, "Waiting for approval");
        var (worker, runtime) = NewWorker();

        var first = await worker.RunOnceAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(30));
        var second = await worker.RunOnceAsync(CancellationToken.None);

        first.WaitForHeartbeat.Should().BeTrue();
        second.WaitForHeartbeat.Should().BeTrue();
        _api.ResultsCalls.Should().ContainSingle("no new attempt until the next heartbeat");
        runtime.LastError.Should().Contain("Waiting for approval in HMS");
        (await _outbox.CountPendingAsync()).Should().Be(5);

        runtime.RecordHeartbeat("WaitingForApproval");
        await worker.RunOnceAsync(CancellationToken.None);
        _api.ResultsCalls.Should().HaveCount(2, "one attempt per heartbeat");

        _api.OnResults = FakeCloudApi.AcceptAll;
        runtime.RecordHeartbeat("Active");
        await worker.RunOnceAsync(CancellationToken.None);
        (await _outbox.CountPendingAsync()).Should().Be(0);
        runtime.LastError.Should().BeNull("approval cleared the waiting message");
    }

    [Fact]
    public async Task Upload_Network_RetriesWithBackoff()
    {
        await EnqueueAsync(2);
        _api.OnResults = _ => FakeCloudApi.Fail<ResultsResponse>(CloudCallKind.Network, "Cannot reach api.example.com");
        var (worker, runtime) = NewWorker();

        await worker.RunOnceAsync(CancellationToken.None);
        runtime.IsHmsReachable.Should().BeFalse();
        runtime.LastError.Should().Contain("Cannot reach api.example.com");

        _time.Advance(TimeSpan.FromSeconds(4));
        await worker.RunOnceAsync(CancellationToken.None);
        _api.ResultsCalls.Should().HaveCount(1, "the first retry waits 5 s");

        _time.Advance(TimeSpan.FromSeconds(1));
        await worker.RunOnceAsync(CancellationToken.None);
        _api.ResultsCalls.Should().HaveCount(2);

        _time.Advance(TimeSpan.FromSeconds(29));
        await worker.RunOnceAsync(CancellationToken.None);
        _api.ResultsCalls.Should().HaveCount(2, "the second retry waits 30 s");

        _api.OnResults = FakeCloudApi.AcceptAll;
        _time.Advance(TimeSpan.FromSeconds(1));
        await worker.RunOnceAsync(CancellationToken.None);
        (await _outbox.CountPendingAsync()).Should().Be(0);
        runtime.LastError.Should().BeNull();
    }

    [Fact]
    public async Task Upload_423_PausesTenMinutes()
    {
        await EnqueueAsync(1);
        _api.OnResults = _ => FakeCloudApi.Fail<ResultsResponse>(CloudCallKind.Locked, "Hospital account is read-only");
        var (worker, runtime) = NewWorker();

        var step = await worker.RunOnceAsync(CancellationToken.None);
        step.Delay.Should().Be(TimeSpan.FromMinutes(10));

        _time.Advance(TimeSpan.FromMinutes(9));
        await worker.RunOnceAsync(CancellationToken.None);
        _api.ResultsCalls.Should().ContainSingle();
        runtime.LastError.Should().Contain("read-only");

        _time.Advance(TimeSpan.FromMinutes(1));
        await worker.RunOnceAsync(CancellationToken.None);
        _api.ResultsCalls.Should().HaveCount(2);
        (await _outbox.CountPendingAsync()).Should().Be(1, "a locked hospital keeps the queue");
    }

    [Fact]
    public async Task Upload_BadRequest_NeverRejects_RetriesWithBackoffAndSurfacesMessage()
    {
        await EnqueueAsync(5);
        _api.OnResults = _ => FakeCloudApi.Fail<ResultsResponse>(CloudCallKind.BadRequest, "Request body is not valid for this HMS version");
        var (worker, runtime) = NewWorker();

        await worker.RunOnceAsync(CancellationToken.None);

        _api.ResultsCalls.Should().HaveCount(9, "5 items are bisected down to single items (1 + 2 + 2 + 4 calls)");
        (await _outbox.CountPendingAsync()).Should().Be(5, "a 400 never rejects queued results");
        runtime.LastError.Should().Be("Request body is not valid for this HMS version");
        (await _outbox.GetDueAsync(10)).Should().BeEmpty("every item waits for its backoff");

        _time.Advance(TimeSpan.FromSeconds(5));
        await worker.RunOnceAsync(CancellationToken.None);
        (await _outbox.CountPendingAsync()).Should().Be(5);
    }

    [Fact]
    public async Task Upload_BadRequestBatch_BisectsKeepsBadItemRetrying_RestUploaded()
    {
        var hashes = await EnqueueAsync(5);
        var bad = hashes[3];
        _api.OnResults = r => r.Items.Any(i => i.MessageHash == bad)
            ? FakeCloudApi.Fail<ResultsResponse>(CloudCallKind.BadRequest, "Request could not be read")
            : FakeCloudApi.AcceptAll(r);
        var (worker, runtime) = NewWorker();

        await worker.RunOnceAsync(CancellationToken.None);

        (await _outbox.CountPendingAsync()).Should().Be(1, "only the item HMS cannot take is still queued");
        _api.ResultsCalls.Should().Contain(c => c.Items.Count == 1 && c.Items[0].MessageHash == bad);
        runtime.LastError.Should().Be("Request could not be read");

        _time.Advance(TimeSpan.FromSeconds(5));
        while (_api.ResultsCalls.TryDequeue(out _))
        {
        }
        await worker.RunOnceAsync(CancellationToken.None);
        _api.ResultsCalls.Should().ContainSingle().Which.Items.Should().ContainSingle().Which.MessageHash.Should().Be(bad);
        (await _outbox.CountPendingAsync()).Should().Be(1, "never rejected — it keeps retrying with backoff");
        (await _outbox.GetDueAsync(10)).Should().BeEmpty("the next retry waits 30 s");
    }

    [Fact]
    public async Task Upload_RepeatedFailure_OneWarningPerDistinctMessage()
    {
        await EnqueueAsync(1);
        var message = "Request body is not valid for this HMS version";
        _api.OnResults = _ => FakeCloudApi.Fail<ResultsResponse>(CloudCallKind.BadRequest, message);
        var (worker, _) = NewWorker();

        await worker.RunOnceAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(5));
        await worker.RunOnceAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(30));
        message = "Hospital code is unknown";
        await worker.RunOnceAsync(CancellationToken.None);

        _api.ResultsCalls.Should().HaveCount(3);
        var warnings = _logger.Messages(LogLevel.Warning).ToList();
        warnings.Count(m => m.Contains("Request body is not valid")).Should().Be(1);
        warnings.Count(m => m.Contains("Hospital code is unknown")).Should().Be(1);
    }

    [Fact]
    public async Task Upload_Misconfigured_RetriesAndSurfacesMessage_NotRejected()
    {
        await EnqueueAsync(2);
        _api.OnResults = _ => FakeCloudApi.Fail<ResultsResponse>(CloudCallKind.Misconfigured, "The server address does not reach HMS (404)");
        var (worker, runtime) = NewWorker();

        await worker.RunOnceAsync(CancellationToken.None);

        (await _outbox.CountPendingAsync()).Should().Be(2);
        runtime.LastError.Should().Be("The server address does not reach HMS (404)");
        _time.Advance(TimeSpan.FromSeconds(5));
        await worker.RunOnceAsync(CancellationToken.None);
        _api.ResultsCalls.Should().HaveCount(2, "misconfiguration is retried with backoff");
    }

    [Fact]
    public async Task Upload_BatchCappedByCountAndBytes()
    {
        await EnqueueAsync(60);
        var (worker, _) = NewWorker();
        await worker.RunOnceAsync(CancellationToken.None);
        _api.ResultsCalls.First().Items.Should().HaveCount(50);

        while (_api.ResultsCalls.TryDequeue(out _))
        {
        }
        await worker.RunOnceAsync(CancellationToken.None);
        (await _outbox.CountPendingAsync()).Should().Be(0);

        await EnqueueAsync(20, padTo: 300_000);
        while (_api.ResultsCalls.TryDequeue(out _))
        {
        }
        await worker.RunOnceAsync(CancellationToken.None);
        var batch = _api.ResultsCalls.Single().Items;
        batch.Sum(i => Encoding.UTF8.GetByteCount(i.RawText)).Should().BeLessThanOrEqualTo(UploadWorker.MaxBatchBytes);
        batch.Should().HaveCount(UploadWorker.MaxBatchBytes / 300_000);
    }

    [Fact]
    public async Task Upload_CaptureModeOrNotPaired_NoCalls()
    {
        await EnqueueAsync(1);
        var (capture, captureRuntime) = NewWorker(WorkerTestData.PairedSettings with { CaptureOnly = true });
        var (unpaired, unpairedRuntime) = NewWorker(hasKey: false);

        await capture.RunOnceAsync(CancellationToken.None);
        await unpaired.RunOnceAsync(CancellationToken.None);

        _api.ResultsCalls.Should().BeEmpty();
        captureRuntime.Mode.Should().Be(ConnectorMode.CaptureOnly);
        unpairedRuntime.Mode.Should().Be(ConnectorMode.NotPaired);
    }

    [Fact]
    public async Task Upload_EmptyQueue_ShortWaitNoCall()
    {
        var (worker, _) = NewWorker();

        var step = await worker.RunOnceAsync(CancellationToken.None);

        _api.ResultsCalls.Should().BeEmpty();
        step.Delay.Should().Be(TimeSpan.FromSeconds(2));
    }
}
