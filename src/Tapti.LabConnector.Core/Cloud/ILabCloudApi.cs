namespace Tapti.LabConnector.Core.Cloud;

/// <summary>The HMS lab connector API (implemented by <see cref="LabCloudClient"/>; faked in tests).</summary>
public interface ILabCloudApi
{
    Task<CloudCallResult<PairResult>> PairAsync(PairRequest request, string serverAddress, string hospitalCode, CancellationToken ct = default);

    Task<CloudCallResult<ConnectorConfig>> GetConfigAsync(CancellationToken ct = default);

    Task<CloudCallResult<HeartbeatResult>> HeartbeatAsync(HeartbeatRequest request, CancellationToken ct = default);

    Task<CloudCallResult<ResultsResponse>> SendResultsAsync(ResultsRequest request, CancellationToken ct = default);

    /// <summary>Orders changed after <paramref name="since"/> (ticks; 0 = everything in the HMS window).</summary>
    Task<CloudCallResult<LabConnectorOrdersPage>> GetOrdersAsync(long since, CancellationToken ct = default);

    /// <summary>Live lookup of one tube's order; <see cref="CloudCallKind.NotFound"/> when HMS has none.</summary>
    Task<CloudCallResult<LabConnectorOrder>> GetOrderAsync(string sampleNo, Guid machineId, CancellationToken ct = default);

    /// <summary>
    /// One graph PNG of an uploaded message (multipart <c>messageHash</c>, <c>machineCode</c>, <c>file</c>).
    /// <see cref="CloudCallKind.NotFound"/>: HMS does not know the message (yet).
    /// </summary>
    Task<CloudCallResult<ImageUploadResult>> UploadImageAsync(string messageHash, string machineCode, byte[] png, CancellationToken ct = default);
}
