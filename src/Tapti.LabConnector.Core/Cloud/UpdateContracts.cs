namespace Tapti.LabConnector.Core.Cloud;

/// <summary>
/// <c>GET LabConnector/Update</c>: the connector version this hospital server offers. All fields null when
/// none is offered. <see cref="Sha256"/> is lower-case hex of the MSI; <see cref="PublisherThumbprint"/> is
/// the SHA-1 thumbprint (upper-case hex) of the certificate that must have signed it.
/// <see cref="DownloadUrl"/> is informational: the package is always fetched from this same server
/// (<c>GET LabConnector/Update/Package</c>), never from another address.
/// </summary>
public sealed record ConnectorUpdateInfo(string? Version, string? DownloadUrl, string? Sha256, string? PublisherThumbprint);

/// <summary>The auto-update calls of the HMS lab connector API (implemented by <see cref="LabCloudClient"/>).</summary>
public interface IConnectorUpdateApi
{
    Task<CloudCallResult<ConnectorUpdateInfo>> GetUpdateAsync(CancellationToken ct = default);

    /// <summary>
    /// Downloads the offered package to <paramref name="destinationPath"/> (written to a <c>.part</c> file and
    /// moved into place only when complete). Data = bytes written. More than <paramref name="maxBytes"/> →
    /// <see cref="CloudCallKind.BadRequest"/> and no file; 404 → <see cref="CloudCallKind.NotFound"/>.
    /// </summary>
    Task<CloudCallResult<long>> DownloadUpdatePackageAsync(string destinationPath, long maxBytes, CancellationToken ct = default);
}
