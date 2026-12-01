using System.Net;
using System.Net.Http.Json;
using System.Security.Authentication;
using System.Text.Json;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Core.Cloud;

/// <summary>
/// HTTPS client for <c>/api/LabConnector/*</c> (spec §5). Never throws for HTTP, network or
/// settings problems — every outcome comes back as a <see cref="CloudCallResult{T}"/>. Only
/// cancellation requested by the caller is thrown. See <see cref="CloudCallKind"/> for the rule
/// that a whole-call BadRequest must not reject queued results.
/// </summary>
public sealed class LabCloudClient : ILabCloudApi, IConnectorUpdateApi
{
    public const string TenantHeader = "x-tapti-tenant-subdomain";
    public const string VersionHeader = "X-Lab-Connector-Version";
    public const string KeyHeader = "X-Lab-Connector-Key";

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ResultsTimeout = TimeSpan.FromSeconds(60);

    /// <summary>An MSI of a few tens of MB over a slow lab line.</summary>
    private static readonly TimeSpan PackageTimeout = TimeSpan.FromMinutes(30);

    /// <summary>A live order lookup answers an analyzer waiting at the tube (spec P2: 5 s).</summary>
    public static readonly TimeSpan OrderLookupTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan ImageTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly Func<ConnectorSettings> _settings;
    private readonly Func<string?> _key;
    private readonly string _version;

    public LabCloudClient(HttpClient http, Func<ConnectorSettings> settings, Func<string?> key, string version)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _key = key ?? throw new ArgumentNullException(nameof(key));
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        _version = version;
    }

    /// <summary>
    /// TLS 1.2/1.3 with default certificate validation; no automatic redirects (the key header
    /// must never be replayed to another address); connections recycled every 5 min (DNS changes).
    /// </summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        SslOptions = { EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 },
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AllowAutoRedirect = false,
    };

    /// <summary>Anonymous: server address and hospital code come from the pairing screen, not saved settings.</summary>
    public Task<CloudCallResult<PairResult>> PairAsync(PairRequest request, string serverAddress, string hospitalCode, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (FindAddressError(serverAddress, hospitalCode) is { } error)
        {
            return Task.FromResult(new CloudCallResult<PairResult>(CloudCallKind.BadRequest, default, error));
        }
        return SendAsync<PairResult>(HttpMethod.Post, serverAddress, hospitalCode, key: null, "Pair", request, DefaultTimeout, ct);
    }

    public Task<CloudCallResult<ConnectorConfig>> GetConfigAsync(CancellationToken ct = default) =>
        SendAuthenticatedAsync<ConnectorConfig>(HttpMethod.Get, "Config", body: null, DefaultTimeout, ct);

    public Task<CloudCallResult<HeartbeatResult>> HeartbeatAsync(HeartbeatRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAuthenticatedAsync<HeartbeatResult>(HttpMethod.Post, "Heartbeat", request, DefaultTimeout, ct);
    }

    public Task<CloudCallResult<ResultsResponse>> SendResultsAsync(ResultsRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAuthenticatedAsync<ResultsResponse>(HttpMethod.Post, "Results", request, ResultsTimeout, ct);
    }

    public Task<CloudCallResult<LabConnectorOrdersPage>> GetOrdersAsync(long since, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(since);
        return SendAuthenticatedAsync<LabConnectorOrdersPage>(
            HttpMethod.Get, "Orders?since=" + since.ToString(System.Globalization.CultureInfo.InvariantCulture), body: null, DefaultTimeout, ct);
    }

    /// <summary>404 means "no order for this tube" here (<see cref="CloudCallKind.NotFound"/>), not a wrong address.</summary>
    public Task<CloudCallResult<LabConnectorOrder>> GetOrderAsync(string sampleNo, Guid machineId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sampleNo);
        var action = $"Orders/{Uri.EscapeDataString(sampleNo)}?machineId={machineId:D}";
        return SendAuthenticatedAsync<LabConnectorOrder>(HttpMethod.Get, action, body: null, OrderLookupTimeout, ct, notFoundIsAnswer: true);
    }

    public Task<CloudCallResult<ConnectorUpdateInfo>> GetUpdateAsync(CancellationToken ct = default) =>
        SendAuthenticatedAsync<ConnectorUpdateInfo>(HttpMethod.Get, "Update", body: null, DefaultTimeout, ct);

    /// <summary>Always from this connector's own server (<c>Update/Package</c>), with the key; never another address.</summary>
    public async Task<CloudCallResult<long>> DownloadUpdatePackageAsync(string destinationPath, long maxBytes, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        var settings = _settings();
        var key = _key();
        if (string.IsNullOrWhiteSpace(settings.ServerAddress) || string.IsNullOrWhiteSpace(settings.HospitalCode) || string.IsNullOrWhiteSpace(key))
        {
            return new(CloudCallKind.Misconfigured, default, "This connector is not paired with HMS yet. Open Tapti Lab Connector Settings and pair it.");
        }
        if (FindAddressError(settings.ServerAddress, settings.HospitalCode) is { } error)
        {
            return new(CloudCallKind.BadRequest, default, error);
        }

        var uri = new Uri($"{settings.ServerAddress}/api/LabConnector/Update/Package");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add(TenantHeader, settings.HospitalCode);
        request.Headers.Add(VersionHeader, _version);
        request.Headers.Add(KeyHeader, key);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(PackageTimeout);
        var partPath = destinationPath + ".part";
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var content = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return new(CloudCallKind.NotFound, default, ExtractMessage(content) ?? "HMS has no connector update package.");
                }
                var mapped = Map<object>(response, content, uri);
                return new(mapped.Kind, default, mapped.Message);
            }

            if (response.Content.Headers.ContentLength is long declared && declared > maxBytes)
            {
                return TooLarge(maxBytes);
            }

            long written = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false))
            await using (var target = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false)) > 0)
                {
                    written += read;
                    if (written > maxBytes)
                    {
                        break;
                    }
                    await target.WriteAsync(buffer.AsMemory(0, read), timeoutCts.Token).ConfigureAwait(false);
                }
            }

            if (written > maxBytes)
            {
                File.Delete(partPath);
                return TooLarge(maxBytes);
            }

            File.Move(partPath, destinationPath, overwrite: true);
            return new(CloudCallKind.Ok, written, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDelete(partPath);
            throw;
        }
        catch (OperationCanceledException)
        {
            TryDelete(partPath);
            return new(CloudCallKind.Network, default, $"The update download from {uri.Host} did not finish within {PackageTimeout.TotalMinutes:0} minutes; it is tried again later.");
        }
        catch (HttpRequestException ex)
        {
            TryDelete(partPath);
            return new(CloudCallKind.Network, default, $"Cannot reach {uri.Host} to download the update: {ex.Message}");
        }
        catch (IOException ex)
        {
            TryDelete(partPath);
            return new(CloudCallKind.Network, default, $"The update download from {uri.Host} was interrupted: {ex.Message}");
        }
    }

    private static CloudCallResult<long> TooLarge(long maxBytes) =>
        new(CloudCallKind.BadRequest, default, $"The update package is larger than {maxBytes / (1024 * 1024)} MB and was not downloaded.");

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Overwritten by the next download.
        }
    }

    /// <summary>404 here means HMS has not received this graph's message (<see cref="CloudCallKind.NotFound"/>).</summary>
    public async Task<CloudCallResult<ImageUploadResult>> UploadImageAsync(string messageHash, string machineCode, byte[] png, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(machineCode);
        ArgumentNullException.ThrowIfNull(png);
        using var form = new MultipartFormDataContent
        {
            { new StringContent(messageHash), "messageHash" },
            { new StringContent(machineCode), "machineCode" },
        };
        var file = new ByteArrayContent(png);
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        form.Add(file, "file", "graph.png");
        return await SendAuthenticatedAsync<ImageUploadResult>(HttpMethod.Post, "Images", form, ImageTimeout, ct, notFoundIsAnswer: true).ConfigureAwait(false);
    }

    private Task<CloudCallResult<T>> SendAuthenticatedAsync<T>(HttpMethod method, string action, object? body, TimeSpan timeout, CancellationToken ct, bool notFoundIsAnswer = false)
    {
        var settings = _settings();
        var key = _key();
        if (string.IsNullOrWhiteSpace(settings.ServerAddress) || string.IsNullOrWhiteSpace(settings.HospitalCode) || string.IsNullOrWhiteSpace(key))
        {
            return Task.FromResult(new CloudCallResult<T>(CloudCallKind.Misconfigured, default,
                "This connector is not paired with HMS yet. Open Tapti Lab Connector Settings and pair it."));
        }

        if (FindAddressError(settings.ServerAddress, settings.HospitalCode) is { } error)
        {
            return Task.FromResult(new CloudCallResult<T>(CloudCallKind.BadRequest, default, error));
        }

        return SendAsync<T>(method, settings.ServerAddress, settings.HospitalCode, key, action, body, timeout, ct, notFoundIsAnswer);
    }

    private static string? FindAddressError(string? serverAddress, string? hospitalCode) =>
        ConnectorSettingsStore.ValidateServerAddress(serverAddress) ?? ConnectorSettingsStore.ValidateHospitalCode(hospitalCode);

    private async Task<CloudCallResult<T>> SendAsync<T>(
        HttpMethod method, string serverAddress, string hospitalCode, string? key, string action, object? body, TimeSpan timeout, CancellationToken ct, bool notFoundIsAnswer = false)
    {
        var uri = new Uri($"{serverAddress}/api/LabConnector/{action}");
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Add(TenantHeader, hospitalCode);
        request.Headers.Add(VersionHeader, _version);
        if (key is not null)
        {
            request.Headers.Add(KeyHeader, key);
        }
        if (body is HttpContent httpContent)
        {
            request.Content = httpContent; // the caller owns and disposes it
        }
        else if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: CloudContracts.CloudJson);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
            var content = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            if (notFoundIsAnswer && response.StatusCode == HttpStatusCode.NotFound)
            {
                return new(CloudCallKind.NotFound, default, ExtractMessage(content) ?? "HMS has no order for this sample.");
            }
            return Map<T>(response, content, uri);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the caller is shutting down
        }
        catch (OperationCanceledException)
        {
            return new(CloudCallKind.Network, default,
                $"No answer from {uri.Host} within {timeout.TotalSeconds:0} s. Check the internet connection; the connector will retry.");
        }
        catch (HttpRequestException ex)
        {
            var detail = ex.InnerException is { } inner ? $"{ex.Message} ({inner.Message})" : ex.Message;
            return new(CloudCallKind.Network, default,
                $"Cannot reach {uri.Host}: {detail} Check the internet connection and the server address.");
        }
    }

    private static CloudCallResult<T> Map<T>(HttpResponseMessage response, string content, Uri requestUri)
    {
        var code = (int)response.StatusCode;
        if (code is 200 or 201)
        {
            ApiEnvelope<T>? envelope;
            try
            {
                envelope = JsonSerializer.Deserialize<ApiEnvelope<T>>(content, CloudContracts.CloudJson);
            }
            catch (JsonException)
            {
                envelope = null;
            }

            if (envelope is null)
            {
                return new(CloudCallKind.ServerError, default, $"The hospital server sent an unreadable answer (HTTP {code}).");
            }
            return envelope.Success
                ? new(CloudCallKind.Ok, envelope.Data, NullIfEmpty(envelope.Message))
                : new(CloudCallKind.BadRequest, default, NullIfEmpty(envelope.Message) ?? "The hospital server refused the request.");
        }

        if (code is >= 300 and < 400)
        {
            var location = response.Headers.Location is { } target
                ? (target.IsAbsoluteUri ? target : new Uri(requestUri, target)).ToString()
                : "another address";
            return new(CloudCallKind.Misconfigured, default,
                $"The server address redirected to {location}. Enter the final https address in settings.");
        }

        var serverMessage = ExtractMessage(content);
        return code switch
        {
            400 => new(CloudCallKind.BadRequest, default, serverMessage ?? "The hospital server refused the request (HTTP 400)."),
            401 => new(CloudCallKind.Unauthorized, default,
                serverMessage ?? "Disconnected from hospital: HMS no longer accepts this connector (revoked or key replaced) — pair again."),
            403 => new(CloudCallKind.Forbidden, default, serverMessage ?? "Waiting for approval in HMS."),
            404 or 405 => new(CloudCallKind.Misconfigured, default,
                $"{requestUri.Host} does not offer the HMS lab connector service (HTTP {code}). Check the server address in settings, or HMS needs an update."),
            408 => new(CloudCallKind.Network, default, $"{requestUri.Host} timed out waiting for the request (HTTP 408); the connector will retry."),
            423 => new(CloudCallKind.Locked, default,
                serverMessage ?? "The hospital account is read-only or suspended in HMS; results are kept and retried every 10 minutes."),
            429 => new(CloudCallKind.TooManyRequests, default, serverMessage ?? "HMS asked the connector to slow down; it will retry shortly."),
            >= 500 => new(CloudCallKind.ServerError, default, $"The hospital server had an error (HTTP {code}); the connector will retry."),
            _ => new(CloudCallKind.BadRequest, default,
                serverMessage ?? $"The hospital server refused the request (HTTP {code}). Check the server address and that HMS is up to date."),
        };
    }

    /// <summary>
    /// The most specific message in an error body: the first field error (ASP.NET <c>errors</c>,
    /// or an envelope's <c>data.fieldErrors</c>), else the envelope's <c>message</c>.
    /// </summary>
    private static string? ExtractMessage(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (TryGetProperty(root, "errors", out var errors) && FirstFieldError(errors) is { } fieldError)
            {
                return fieldError;
            }

            if (TryGetProperty(root, "data", out var data) && data.ValueKind == JsonValueKind.Object
                && TryGetProperty(data, "fieldErrors", out var fieldErrors) && FirstFieldError(fieldErrors) is { } dataFieldError)
            {
                return dataFieldError;
            }

            if (TryGetProperty(root, "message", out var message) && message.ValueKind == JsonValueKind.String)
            {
                return NullIfEmpty(message.GetString());
            }
            return null;
        }
        catch (JsonException)
        {
            return null; // e.g. an HTML error page from a proxy
        }
    }

    private static string? FirstFieldError(JsonElement errors)
    {
        if (errors.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var field in errors.EnumerateObject())
        {
            if (field.Value.ValueKind == JsonValueKind.String && NullIfEmpty(field.Value.GetString()) is { } single)
            {
                return single;
            }
            if (field.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in field.Value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && NullIfEmpty(item.GetString()) is { } first)
                    {
                        return first;
                    }
                }
            }
        }
        return null;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
