using System.Net;
using System.Text;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Tests;

/// <summary>GET LabConnector/Update and GET LabConnector/Update/Package (connector key, never another host).</summary>
public sealed class LabCloudClientUpdateTests : IDisposable
{
    private const string Key = "lck_AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_ABCDE";

    private static readonly ConnectorSettings Settings = new()
    {
        ServerAddress = "https://api.example.com",
        HospitalCode = "city-hospital",
        LabConnectorID = Guid.NewGuid(),
    };

    private readonly string _target = Path.Combine(Path.GetTempPath(), $"update-{Guid.NewGuid():N}.msi");

    public void Dispose()
    {
        if (File.Exists(_target)) File.Delete(_target);
        if (File.Exists(_target + ".part")) File.Delete(_target + ".part");
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private static (LabCloudClient Client, FakeHandler Handler) Create(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new FakeHandler(respond);
        return (new LabCloudClient(new HttpClient(handler), () => Settings, () => Key, "1.0.0"), handler);
    }

    [Fact]
    public async Task GetUpdate_ReadsOffer_WithKeyHeader()
    {
        var (client, handler) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"success":true,"message":"","data":{"version":"1.1.0","downloadUrl":"LabConnector/Update/Package","sha256":"ab","publisherThumbprint":"CD"}}""",
                Encoding.UTF8, "application/json"),
        });

        var result = await client.GetUpdateAsync();

        result.Kind.Should().Be(CloudCallKind.Ok);
        result.Data.Should().Be(new ConnectorUpdateInfo("1.1.0", "LabConnector/Update/Package", "ab", "CD"));
        var request = handler.Requests.Should().ContainSingle().Subject;
        request.RequestUri.Should().Be(new Uri("https://api.example.com/api/LabConnector/Update"));
        request.Headers.GetValues(LabCloudClient.KeyHeader).Should().ContainSingle(Key);
    }

    [Fact]
    public async Task DownloadPackage_WritesFile_FromOwnServerOnly()
    {
        var bytes = Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray();
        var (client, handler) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });

        var result = await client.DownloadUpdatePackageAsync(_target, maxBytes: 1_000_000);

        result.Kind.Should().Be(CloudCallKind.Ok);
        result.Data.Should().Be(bytes.Length);
        (await File.ReadAllBytesAsync(_target)).Should().Equal(bytes);
        var request = handler.Requests.Should().ContainSingle().Subject;
        request.RequestUri.Should().Be(new Uri("https://api.example.com/api/LabConnector/Update/Package"));
        request.Headers.GetValues(LabCloudClient.KeyHeader).Should().ContainSingle(Key);
    }

    [Fact]
    public async Task DownloadPackage_TooLarge_FailsAndLeavesNoFile()
    {
        var (client, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[2048]) });

        var result = await client.DownloadUpdatePackageAsync(_target, maxBytes: 1024);

        result.Kind.Should().Be(CloudCallKind.BadRequest);
        File.Exists(_target).Should().BeFalse();
        File.Exists(_target + ".part").Should().BeFalse();
    }

    [Fact]
    public async Task DownloadPackage_404_NotFound_NoFile()
    {
        var (client, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("""{"success":false,"message":"No connector update package is available on this server."}""", Encoding.UTF8, "application/json"),
        });

        var result = await client.DownloadUpdatePackageAsync(_target, maxBytes: 1024);

        result.Kind.Should().Be(CloudCallKind.NotFound);
        result.Message.Should().Be("No connector update package is available on this server.");
        File.Exists(_target).Should().BeFalse();
    }
}
