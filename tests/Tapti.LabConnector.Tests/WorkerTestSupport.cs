using System.Collections.Concurrent;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Tests;

/// <summary>Scriptable HMS: each call is recorded and answered by the configured handler.</summary>
internal sealed class FakeCloudApi : ILabCloudApi
{
    public ConcurrentQueue<ResultsRequest> ResultsCalls { get; } = new();

    public ConcurrentQueue<HeartbeatRequest> HeartbeatCalls { get; } = new();

    public int ConfigCalls;

    public Func<ResultsRequest, CloudCallResult<ResultsResponse>> OnResults { get; set; } = AcceptAll;

    public Func<HeartbeatRequest, CloudCallResult<HeartbeatResult>> OnHeartbeat { get; set; } =
        _ => new(CloudCallKind.Ok, new HeartbeatResult("Active", "1", null), null);

    public Func<CloudCallResult<ConnectorConfig>> OnConfig { get; set; } =
        () => new(CloudCallKind.Ok, new ConnectorConfig(Guid.NewGuid(), "Lab PC", "Active", "1", null, new List<MachineConfig>()), null);

    public static CloudCallResult<ResultsResponse> AcceptAll(ResultsRequest request) =>
        new(CloudCallKind.Ok, new ResultsResponse(request.Items.Select(i => new ResultItemOutcome(i.MessageHash, "Accepted", null)).ToList()), null);

    public static CloudCallResult<T> Fail<T>(CloudCallKind kind, string message) => new(kind, default, message);

    public Task<CloudCallResult<PairResult>> PairAsync(PairRequest request, string serverAddress, string hospitalCode, CancellationToken ct = default) =>
        throw new NotSupportedException("The service never pairs.");

    public Task<CloudCallResult<ConnectorConfig>> GetConfigAsync(CancellationToken ct = default)
    {
        Interlocked.Increment(ref ConfigCalls);
        return Task.FromResult(OnConfig());
    }

    public Task<CloudCallResult<HeartbeatResult>> HeartbeatAsync(HeartbeatRequest request, CancellationToken ct = default)
    {
        HeartbeatCalls.Enqueue(request);
        return Task.FromResult(OnHeartbeat(request));
    }

    public Task<CloudCallResult<ResultsResponse>> SendResultsAsync(ResultsRequest request, CancellationToken ct = default)
    {
        ResultsCalls.Enqueue(request);
        return Task.FromResult(OnResults(request));
    }

    public ConcurrentQueue<long> OrdersCalls { get; } = new();

    public ConcurrentQueue<(string SampleNo, Guid MachineId)> OrderLookups { get; } = new();

    public Func<long, CloudCallResult<LabConnectorOrdersPage>> OnOrders { get; set; } =
        since => new(CloudCallKind.Ok, new LabConnectorOrdersPage(since, new List<LabConnectorOrder>()), null);

    /// <summary>Default: HMS has no order for the tube.</summary>
    public Func<string, Guid, CancellationToken, Task<CloudCallResult<LabConnectorOrder>>> OnOrder { get; set; } =
        (_, _, _) => Task.FromResult(new CloudCallResult<LabConnectorOrder>(CloudCallKind.NotFound, null, "No order"));

    public Task<CloudCallResult<LabConnectorOrdersPage>> GetOrdersAsync(long since, CancellationToken ct = default)
    {
        OrdersCalls.Enqueue(since);
        return Task.FromResult(OnOrders(since));
    }

    public Task<CloudCallResult<LabConnectorOrder>> GetOrderAsync(string sampleNo, Guid machineId, CancellationToken ct = default)
    {
        OrderLookups.Enqueue((sampleNo, machineId));
        return OnOrder(sampleNo, machineId, ct);
    }

    public ConcurrentQueue<(string MessageHash, string MachineCode, byte[] Png)> ImageUploads { get; } = new();

    public Func<string, string, CloudCallResult<ImageUploadResult>> OnImage { get; set; } =
        (_, _) => new(CloudCallKind.Ok, new ImageUploadResult("Accepted"), null);

    public Task<CloudCallResult<ImageUploadResult>> UploadImageAsync(string messageHash, string machineCode, byte[] png, CancellationToken ct = default)
    {
        ImageUploads.Enqueue((messageHash, machineCode, png));
        return Task.FromResult(OnImage(messageHash, machineCode));
    }
}

internal static class WorkerTestData
{
    public static readonly Guid ConnectorId = Guid.Parse("6f2b1c1e-1111-4a4a-9b9b-000000000001");

    public static ConnectorSettings PairedSettings => new()
    {
        ServerAddress = "https://api.example.com",
        HospitalCode = "demo",
        LabConnectorID = ConnectorId,
        ConnectorName = "Lab PC",
    };

    public static string Raw(string sample, int padTo = 0)
    {
        var raw = $"H|\\^&\rP|1|||100|^Jim^Brown\rO|1||^^{sample}^B\rR|1|^^^^WBC^1|7.80\rL|1|N";
        return padTo > raw.Length ? raw.Replace("L|1|N", "C|1|" + new string('x', padTo - raw.Length) + "\rL|1|N", StringComparison.Ordinal) : raw;
    }
}

/// <summary>Writes rows that this PC can no longer decrypt (simulates a changed DPAPI key).</summary>
internal sealed class BrokenSecretProtector : ISecretProtector
{
    public byte[] Protect(byte[] data) => data;

    public byte[] Unprotect(byte[] data) =>
        throw new System.Security.Cryptography.CryptographicException("Key not valid for use in specified state.");
}
