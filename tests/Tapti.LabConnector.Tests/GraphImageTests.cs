using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Astm;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Messages;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Hosting;
using Tapti.LabConnector.Service.Images;
using Tapti.LabConnector.Service.Workers;

namespace Tapti.LabConnector.Tests;

/// <summary>Graphs (spec P5): finding PNG paths, copying from the share, queueing and uploading after the result.</summary>
public sealed class GraphImageTests : IDisposable
{
    private static readonly Guid MachineId = Guid.Parse("eeeeeeee-1111-2222-3333-444444444444");
    private static readonly byte[] PngHeader = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    private static readonly string RawWithGraphs = string.Join("\r",
        "H|\\^&|||XN-550^00-23^11001^^^^12345678||||||||E1394-97",
        "P|1|||100|^Jim^Brown",
        "O|1||^^                2611300042^B|^^^^WBC|||||||N||||||||||||||F",
        "R|1|^^^^WBC^1|7.80|10*3/uL||N||||||20261130101500",
        "R|2|^^^^SCAT_WDF|PNG&R&20261130&R&20261130_101500_WDF.PNG||||||||20261130101500",
        "R|3|^^^^DIST_RBC|PNG&R&20261130&R&20261130_101500_RBC.PNG||||||||20261130101500",
        "L|1|N");

    private readonly TempRoot _temp = new();
    private readonly ListLogger _logger = new();
    private readonly ConfigState _config = new();
    private readonly FakeCloudApi _api = new();
    private readonly OutboxStore _outbox;
    private readonly string _share;

    public GraphImageTests()
    {
        _outbox = new OutboxStore(_temp.Paths, new FakeSecretProtector(), TimeProvider.System);
        _share = Path.Combine(_temp.Root, "share");
        Directory.CreateDirectory(Path.Combine(_share, "20261130"));
        SetShare(_share);
    }

    public void Dispose() => _temp.Dispose();

    private void SetShare(string? share) =>
        _config.Update(new ConnectorConfig(WorkerTestData.ConnectorId, "Lab PC", "Active", "1", null, new List<MachineConfig>
        {
            new(MachineId, "XN-550", "SysmexXnL", "Astm1381", "Lan", 5000, "127.0.0.1", null, null, null, null, null, ImageSharePath: share),
        }));

    private static readonly byte[] IendChunk = { 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82 };

    /// <summary>A complete PNG shape: signature first, IEND chunk last.</summary>
    private static byte[] Png(int size = 100)
    {
        var bytes = new byte[size];
        PngHeader.CopyTo(bytes, 0);
        IendChunk.CopyTo(bytes, size - IendChunk.Length);
        return bytes;
    }

    /// <summary>The start of a PNG the analyzer is still writing (no IEND yet).</summary>
    private static byte[] PartialPng() => Png(100)[..60];

    private string GraphPath(string name) => Path.Combine(_share, "20261130", name);

    private GraphImageCollector NewCollector(TimeSpan? retryDelay = null) =>
        new(_config, _outbox, _logger, TimeProvider.System, retryDelay ?? TimeSpan.FromMilliseconds(200));

    private static string Hash => MessageHash.Compute(MachineId, RawWithGraphs);

    private async Task AcceptMessageAsync()
    {
        await _outbox.EnqueueAsync(MachineId, RawWithGraphs, DateTime.Now);
        await _outbox.MarkOutcomesAsync(new[] { (Hash, OutboxItem.Accepted, (string?)null) });
    }

    // ── finding the graphs ──

    [Fact]
    public void References_SysmexPngPaths_Found()
    {
        var found = AstmImageReferences.Find(RawWithGraphs);

        found.Should().Equal(
            new AstmImageReference("SCAT_WDF", "20261130\\20261130_101500_WDF.PNG"),
            new AstmImageReference("DIST_RBC", "20261130\\20261130_101500_RBC.PNG"));
    }

    [Fact]
    public void References_ResultWithoutGraphs_None() =>
        AstmImageReferences.Find(string.Join("\r", AstmTestFrames.CbcRecords)).Should().BeEmpty();

    [Theory]
    [InlineData("PNG&R&..&R&..&R&windows&R&win.ini.png")]
    [InlineData("C:&R&secret.png")]
    [InlineData("&R&&R&server&R&share&R&x.png")]
    public void References_PathLeavingShare_Ignored(string value)
    {
        var raw = "H|\\^&\rR|1|^^^^SCAT_WDF|" + value + "\rL|1|N";

        AstmImageReferences.Find(raw).Should().BeEmpty();
    }

    // ── copying from the share ──

    [Fact]
    public async Task Collector_FilesPresent_QueuedProtected()
    {
        File.WriteAllBytes(GraphPath("20261130_101500_WDF.PNG"), Png());
        File.WriteAllBytes(GraphPath("20261130_101500_RBC.PNG"), Png(200));

        var queued = await NewCollector().CollectAsync(MachineId, RawWithGraphs, CancellationToken.None);

        queued.Should().Be(2);
        (await _outbox.CountPendingImagesAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Collector_FileStillBeingWritten_RetriedThenQueued()
    {
        // First attempt sees a truncated file (no complete PNG yet); the IPU finishes writing it meanwhile.
        var path = GraphPath("20261130_101500_WDF.PNG");
        File.WriteAllBytes(path, PartialPng());
        File.WriteAllBytes(GraphPath("20261130_101500_RBC.PNG"), Png());
        var collect = NewCollector(TimeSpan.FromMilliseconds(400)).CollectAsync(MachineId, RawWithGraphs, CancellationToken.None);
        await Task.Delay(150);
        File.WriteAllBytes(path, Png());

        (await collect).Should().Be(2);
    }

    [Fact]
    public async Task Collector_FileMissing_WarnsOnceAndSkips()
    {
        File.WriteAllBytes(GraphPath("20261130_101500_RBC.PNG"), Png());
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var queued = await NewCollector(TimeSpan.FromMilliseconds(100)).CollectAsync(MachineId, RawWithGraphs, CancellationToken.None);

        queued.Should().Be(1, "the graph that exists is still sent");
        watch.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(180), "3 attempts with a wait between them");
        _logger.Messages(LogLevel.Warning).Should().ContainSingle(m => m.Contains("SCAT_WDF") && m.Contains("tried 3 times") && m.Contains("sent without it"));
    }

    [Fact]
    public async Task Collector_PngWithoutIend_RetriedThenSkipped()
    {
        File.WriteAllBytes(GraphPath("20261130_101500_WDF.PNG"), PartialPng());
        File.WriteAllBytes(GraphPath("20261130_101500_RBC.PNG"), Png());

        (await NewCollector(TimeSpan.FromMilliseconds(50)).CollectAsync(MachineId, RawWithGraphs, CancellationToken.None)).Should().Be(1);
        _logger.Messages(LogLevel.Warning).Should().ContainSingle(m => m.Contains("SCAT_WDF") && m.Contains("not a complete PNG"));
    }

    [Fact]
    public void PngFile_RequiresSignatureAndIend()
    {
        PngFile.IsComplete(Png()).Should().BeTrue();
        PngFile.IsComplete(PartialPng()).Should().BeFalse();
        PngFile.IsComplete(Png()[8..]).Should().BeFalse("no signature");
    }

    [Theory]
    [InlineData(@"C:\", @"2026\a.png", @"C:\2026\a.png")]
    [InlineData(@"\\IPU-PC\Graphs", @"2026\a.png", @"\\IPU-PC\Graphs\2026\a.png")]
    [InlineData(@"\\IPU-PC\Graphs\", @"a.png", @"\\IPU-PC\Graphs\a.png")]
    public void Collector_ResolveUnder_DriveRootAndUncShares(string share, string relative, string expected) =>
        GraphImageCollector.ResolveUnder(share, relative).Should().Be(expected);

    [Fact]
    public void Collector_ResolveUnder_SiblingFolderRefused() =>
        GraphImageCollector.ResolveUnder(@"\\IPU-PC\Graphs\XN550", @"..\Other\a.png").Should().BeNull();

    [Fact]
    public void Collector_DefaultRetrySpansAboutTenSeconds() =>
        (GraphImageCollector.DefaultRetryDelay * (GraphImageCollector.MaxAttempts - 1)).Should().Be(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task Collector_TooLarge_SkippedWithoutRetry()
    {
        File.WriteAllBytes(GraphPath("20261130_101500_WDF.PNG"), Png((int)GraphImageCollector.MaxImageBytes + 1));
        File.WriteAllBytes(GraphPath("20261130_101500_RBC.PNG"), Png());

        (await NewCollector().CollectAsync(MachineId, RawWithGraphs, CancellationToken.None)).Should().Be(1);
        _logger.Messages(LogLevel.Warning).Should().Contain(m => m.Contains("larger than 2 MB"));
    }

    [Fact]
    public async Task Collector_NoSharePath_NothingCopied_InfoOnce()
    {
        SetShare(null);
        var collector = NewCollector();

        (await collector.CollectAsync(MachineId, RawWithGraphs, CancellationToken.None)).Should().Be(0);
        await collector.CollectAsync(MachineId, RawWithGraphs, CancellationToken.None);

        _logger.Messages(LogLevel.Information).Should().ContainSingle(m => m.Contains("no image share path"));
        (await _outbox.CountPendingImagesAsync()).Should().Be(0);
    }

    // ── queue ──

    [Fact]
    public async Task ImageOutbox_DueOnlyAfterResultAccepted()
    {
        await _outbox.EnqueueAsync(MachineId, RawWithGraphs, DateTime.Now);
        (await _outbox.EnqueueImageAsync(Hash, "SCAT_WDF", Png())).Should().BeTrue();
        (await _outbox.EnqueueImageAsync(Hash, "SCAT_WDF", Png())).Should().BeFalse("the same graph is queued once");

        (await _outbox.GetDueImagesAsync(10)).Should().BeEmpty("its result is not in HMS yet");

        await _outbox.MarkOutcomesAsync(new[] { (Hash, OutboxItem.Accepted, (string?)null) });
        var due = await _outbox.GetDueImagesAsync(10);
        due.Should().ContainSingle().Which.Png.Should().Equal(Png(), "the bytes come back unprotected");
    }

    [Fact]
    public async Task ImageOutbox_ResultRejected_GraphGivenUpByPurge()
    {
        await _outbox.EnqueueAsync(MachineId, RawWithGraphs, DateTime.Now);
        await _outbox.EnqueueImageAsync(Hash, "SCAT_WDF", Png());
        await _outbox.MarkOutcomesAsync(new[] { (Hash, OutboxItem.Rejected, (string?)"bad") });

        await _outbox.PurgeAsync(TimeSpan.FromDays(7));

        (await _outbox.CountPendingImagesAsync()).Should().Be(0);
    }

    // ── upload ──

    private ImageUploadWorker NewWorker() =>
        new(_api, _outbox, new ConnectorRuntime(WorkerTestData.PairedSettings, hasKey: true, TimeProvider.System), _logger, TimeProvider.System);

    [Fact]
    public async Task Upload_Accepted_MarkedDone()
    {
        await AcceptMessageAsync();
        await _outbox.EnqueueImageAsync(Hash, "SCAT_WDF", Png());

        await NewWorker().RunOnceAsync(CancellationToken.None);

        _api.ImageUploads.Should().ContainSingle().Which.Should().Match<(string MessageHash, string MachineCode, byte[] Png)>(u => u.MessageHash == Hash && u.MachineCode == "SCAT_WDF");
        (await _outbox.CountPendingImagesAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Upload_HmsDoesNotKnowMessageYet_RetriedLater()
    {
        await AcceptMessageAsync();
        await _outbox.EnqueueImageAsync(Hash, "SCAT_WDF", Png());
        _api.OnImage = (_, _) => FakeCloudApi.Fail<ImageUploadResult>(CloudCallKind.NotFound, "not received yet");

        await NewWorker().RunOnceAsync(CancellationToken.None);

        (await _outbox.CountPendingImagesAsync()).Should().Be(1, "kept for a later attempt");
        (await _outbox.GetDueImagesAsync(10)).Should().BeEmpty("the next attempt waits for the backoff");
    }

    [Fact]
    public async Task Upload_OutagesNeverGiveUp_404sDo()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var outbox = new OutboxStore(_temp.Paths, new FakeSecretProtector(), time);
        await outbox.EnqueueAsync(MachineId, RawWithGraphs, DateTime.Now);
        await outbox.MarkOutcomesAsync(new[] { (Hash, OutboxItem.Accepted, (string?)null) });
        await outbox.EnqueueImageAsync(Hash, "SCAT_WDF", Png());
        var worker = new ImageUploadWorker(_api, outbox, new ConnectorRuntime(WorkerTestData.PairedSettings, hasKey: true, time), _logger, time);

        // Server errors many more times than the limit: the graph stays queued.
        _api.OnImage = (_, _) => FakeCloudApi.Fail<ImageUploadResult>(CloudCallKind.ServerError, "HTTP 503");
        for (var i = 0; i < ImageUploadWorker.MaxAttempts * 2; i++)
        {
            await worker.RunOnceAsync(CancellationToken.None);
            time.Advance(TimeSpan.FromHours(2));
        }
        (await outbox.CountPendingImagesAsync()).Should().Be(1, "an outage is never the graph's fault");

        // "HMS does not know the message" counts: given up after MaxAttempts such answers.
        _api.OnImage = (_, _) => FakeCloudApi.Fail<ImageUploadResult>(CloudCallKind.NotFound, "not received");
        for (var i = 0; i < ImageUploadWorker.MaxAttempts; i++)
        {
            await worker.RunOnceAsync(CancellationToken.None);
            time.Advance(TimeSpan.FromHours(2));
        }
        (await outbox.CountPendingImagesAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Upload_Refused_NotSentAgain()
    {
        await AcceptMessageAsync();
        await _outbox.EnqueueImageAsync(Hash, "SCAT_WDF", Png());
        _api.OnImage = (_, _) => FakeCloudApi.Fail<ImageUploadResult>(CloudCallKind.BadRequest, "The graph is not a PNG image.");

        await NewWorker().RunOnceAsync(CancellationToken.None);

        (await _outbox.CountPendingImagesAsync()).Should().Be(0);
        _logger.Messages(LogLevel.Warning).Should().Contain(m => m.Contains("not a PNG"));
    }

    [Fact]
    public async Task Upload_Unauthorized_MarksRevoked()
    {
        await AcceptMessageAsync();
        await _outbox.EnqueueImageAsync(Hash, "SCAT_WDF", Png());
        _api.OnImage = (_, _) => FakeCloudApi.Fail<ImageUploadResult>(CloudCallKind.Unauthorized, "revoked");
        var runtime = new ConnectorRuntime(WorkerTestData.PairedSettings, hasKey: true, TimeProvider.System);

        await new ImageUploadWorker(_api, _outbox, runtime, _logger, TimeProvider.System).RunOnceAsync(CancellationToken.None);

        runtime.IsRevoked.Should().BeTrue();
        (await _outbox.CountPendingImagesAsync()).Should().Be(1, "kept until the connector is paired again");
    }

    // ── HTTP ──

    private sealed class CapturingHandler(HttpStatusCode status, string json) : HttpMessageHandler
    {
        public string? ContentType { get; private set; }

        public string? Body { get; private set; }

        public Uri? Uri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri;
            ContentType = request.Content?.Headers.ContentType?.MediaType;
            Body = request.Content is null ? null : Encoding.Latin1.GetString(await request.Content.ReadAsByteArrayAsync(cancellationToken));
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task Client_UploadImage_SendsMultipart()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK, """{"success":true,"message":"Graph saved.","data":{"outcome":"Accepted"}}""");
        var client = new LabCloudClient(new HttpClient(handler), () => WorkerTestData.PairedSettings, () => "lck_key", "1.0.0");

        var result = await client.UploadImageAsync(Hash, "SCAT_WDF", Png());

        result.Kind.Should().Be(CloudCallKind.Ok);
        result.Data!.Outcome.Should().Be("Accepted");
        handler.Uri.Should().Be(new Uri("https://api.example.com/api/LabConnector/Images"));
        handler.ContentType.Should().Be("multipart/form-data");
        handler.Body.Should().Contain("name=messageHash").And.Contain(Hash).And.Contain("name=machineCode").And.Contain("SCAT_WDF").And.Contain("name=file");
    }

    [Fact]
    public async Task Client_UploadImage_404IsNotFound()
    {
        var handler = new CapturingHandler(HttpStatusCode.NotFound, """{"success":false,"message":"HMS has not received the result message of this graph.","data":null}""");
        var client = new LabCloudClient(new HttpClient(handler), () => WorkerTestData.PairedSettings, () => "lck_key", "1.0.0");

        var result = await client.UploadImageAsync(Hash, "SCAT_WDF", Png());

        result.Kind.Should().Be(CloudCallKind.NotFound);
    }
}
