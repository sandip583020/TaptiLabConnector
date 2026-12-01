using System.Net;
using System.Text;
using System.Text.Json;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Tests;

public class LabCloudClientTests
{
    private const string Key = "lck_AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_ABCDE";
    private static readonly Guid MachineId = Guid.Parse("aaaaaaaa-2222-3333-4444-555555555555");

    private static readonly ConnectorSettings Settings = new()
    {
        ServerAddress = "https://api.example.com",
        HospitalCode = "city-hospital",
        LabConnectorID = Guid.NewGuid(),
    };

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        public List<(HttpRequestMessage Request, string? Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request, body));
            return _respond(request);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (LabCloudClient Client, FakeHandler Handler) Create(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new FakeHandler(respond);
        var client = new LabCloudClient(new HttpClient(handler), () => Settings, () => Key, "1.0.0");
        return (client, handler);
    }

    private static string? Header(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    [Fact]
    public async Task Pair_SendsTenantHeader_NoKey()
    {
        var connectorId = Guid.NewGuid();
        var (client, handler) = Create(_ => Json(HttpStatusCode.OK,
            $$$"""{"success":true,"message":"","data":{"labConnectorID":"{{{connectorId}}}","connectorName":"Lab PC","connectorKey":"{{{Key}}}","status":"WaitingForApproval"}}"""));

        var result = await client.PairAsync(new PairRequest("ABCD1234", "LAB-PC", "Windows 11", "1.0.0"), "https://pair.example.com", "new-hospital");

        result.Kind.Should().Be(CloudCallKind.Ok);
        result.Data!.LabConnectorID.Should().Be(connectorId);
        result.Data.ConnectorKey.Should().Be(Key);
        result.Data.Status.Should().Be("WaitingForApproval");

        var (request, body) = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Post);
        request.RequestUri.Should().Be(new Uri("https://pair.example.com/api/LabConnector/Pair"));
        Header(request, "x-tapti-tenant-subdomain").Should().Be("new-hospital");
        Header(request, "X-Lab-Connector-Version").Should().Be("1.0.0");
        Header(request, "X-Lab-Connector-Key").Should().BeNull();
        body.Should().Be("{\"pairingCode\":\"ABCD1234\",\"hostName\":\"LAB-PC\",\"osVersion\":\"Windows 11\",\"connectorVersion\":\"1.0.0\"}");
    }

    [Fact]
    public async Task Config_SendsKeyAndVersionHeaders()
    {
        var (client, handler) = Create(_ => Json(HttpStatusCode.OK,
            """{"success":true,"message":"","data":{"labConnectorID":"11111111-2222-3333-4444-555555555555","connectorName":"Lab PC","status":"Active","configVersion":"1","minimumConnectorVersion":null,"machines":[]}}"""));

        var result = await client.GetConfigAsync();

        result.Kind.Should().Be(CloudCallKind.Ok);
        result.Data!.Status.Should().Be("Active");
        var request = handler.Requests.Single().Request;
        request.Method.Should().Be(HttpMethod.Get);
        request.RequestUri.Should().Be(new Uri("https://api.example.com/api/LabConnector/Config"));
        Header(request, "x-tapti-tenant-subdomain").Should().Be("city-hospital");
        Header(request, "X-Lab-Connector-Version").Should().Be("1.0.0");
        Header(request, "X-Lab-Connector-Key").Should().Be(Key);
    }

    [Fact]
    public async Task Heartbeat_PostsBody()
    {
        var (client, handler) = Create(_ => Json(HttpStatusCode.OK,
            """{"success":true,"message":"","data":{"status":"Active","configVersion":"42","minimumConnectorVersion":"1.0.0"}}"""));

        var result = await client.HeartbeatAsync(new HeartbeatRequest("1.0.0", 2, null,
            new List<MachineHeartbeat> { new(MachineId, true, new DateTime(2026, 11, 30, 4, 30, 0)) }));

        result.Kind.Should().Be(CloudCallKind.Ok);
        result.Data!.ConfigVersion.Should().Be("42");
        var (request, body) = handler.Requests.Single();
        request.RequestUri!.AbsolutePath.Should().Be("/api/LabConnector/Heartbeat");
        body.Should().Contain("\"lastMessageAt\":\"2026-11-30T04:30:00\"");
    }

    [Fact]
    public async Task Results_200_UnwrapsData()
    {
        var (client, handler) = Create(_ => Json(HttpStatusCode.OK,
            """{"success":true,"message":"","data":{"items":[{"messageHash":"h1","outcome":"Accepted","message":null},{"messageHash":"h2","outcome":"Rejected","message":"Machine not interfaced"}]}}"""));

        var result = await client.SendResultsAsync(new ResultsRequest(new List<ResultItem>
        {
            new("h1", MachineId, new DateTime(2026, 11, 30, 10, 0, 0), "H|\\^&\rL|1|N"),
        }));

        result.Kind.Should().Be(CloudCallKind.Ok);
        result.Data!.Items.Should().HaveCount(2);
        result.Data.Items[1].Outcome.Should().Be("Rejected");
        result.Data.Items[1].Message.Should().Be("Machine not interfaced");
        var (request, body) = handler.Requests.Single();
        request.RequestUri!.AbsolutePath.Should().Be("/api/LabConnector/Results");
        using var doc = JsonDocument.Parse(body!);
        doc.RootElement.GetProperty("items")[0].GetProperty("labReportMachineID").GetString().Should().Be(MachineId.ToString());
    }

    [Fact]
    public async Task Status401_Unauthorized()
    {
        var (client, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var result = await client.SendResultsAsync(new ResultsRequest(new List<ResultItem>()));

        result.Kind.Should().Be(CloudCallKind.Unauthorized);
        result.Data.Should().BeNull();
        result.Message.Should().Contain("pair again");
    }

    [Fact]
    public async Task Status403_Forbidden()
    {
        var (client, _) = Create(_ => Json(HttpStatusCode.Forbidden, """{"success":false,"message":"Waiting for approval in HMS.","data":null}"""));

        var result = await client.SendResultsAsync(new ResultsRequest(new List<ResultItem>()));

        result.Kind.Should().Be(CloudCallKind.Forbidden);
        result.Message.Should().Be("Waiting for approval in HMS.");
    }

    [Fact]
    public async Task Status423_Locked()
    {
        var (client, _) = Create(_ => new HttpResponseMessage((HttpStatusCode)423));

        (await client.HeartbeatAsync(new HeartbeatRequest("1.0.0", 0, null, new()))).Kind.Should().Be(CloudCallKind.Locked);
    }

    [Fact]
    public async Task Status429_TooMany()
    {
        var (client, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));

        (await client.GetConfigAsync()).Kind.Should().Be(CloudCallKind.TooManyRequests);
    }

    [Fact]
    public async Task Status5xx_ServerError()
    {
        var (client, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>bad gateway</html>") });

        var result = await client.GetConfigAsync();

        result.Kind.Should().Be(CloudCallKind.ServerError);
        result.Message.Should().Contain("502");
    }

    [Fact]
    public async Task Network_Exception_NetworkKind()
    {
        var (client, _) = Create(_ => throw new HttpRequestException("No such host is known."));

        var result = await client.GetConfigAsync();

        result.Kind.Should().Be(CloudCallKind.Network);
        result.Message.Should().Contain("api.example.com").And.Contain("No such host is known.");
    }

    [Fact]
    public async Task Network_Timeout_NetworkKind()
    {
        var (client, _) = Create(_ => throw new TaskCanceledException("timed out", new TimeoutException()));

        var result = await client.GetConfigAsync();

        result.Kind.Should().Be(CloudCallKind.Network);
    }

    [Fact]
    public async Task CallerCancellation_Throws()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var (client, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var act = () => client.GetConfigAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task BadRequest_MessageFromEnvelope()
    {
        var (client, _) = Create(_ => Json(HttpStatusCode.BadRequest, """{"success":false,"message":"Pairing code is wrong or has expired.","data":null}"""));

        var result = await client.PairAsync(new PairRequest("XXXX0000", "PC", "Win", "1.0.0"), "https://api.example.com", "demo");

        result.Kind.Should().Be(CloudCallKind.BadRequest);
        result.Message.Should().Be("Pairing code is wrong or has expired.");
    }

    [Fact]
    public async Task BadRequest_FirstFieldErrorWhenNoMessage()
    {
        var (client, _) = Create(_ => Json(HttpStatusCode.BadRequest,
            """{"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,"errors":{"PairingCode":["The PairingCode field is required."]}}"""));

        var result = await client.PairAsync(new PairRequest("", "PC", "Win", "1.0.0"), "https://api.example.com", "demo");

        result.Kind.Should().Be(CloudCallKind.BadRequest);
        result.Message.Should().Be("The PairingCode field is required.");
    }

    [Fact]
    public void CreateHandler_Tls12And13_NoCertificateOverride()
    {
        using var handler = LabCloudClient.CreateHandler();

        handler.SslOptions.EnabledSslProtocols.Should().Be(System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13);
        handler.SslOptions.RemoteCertificateValidationCallback.Should().BeNull();
        handler.PooledConnectionLifetime.Should().Be(TimeSpan.FromMinutes(5));
        handler.AllowAutoRedirect.Should().BeFalse("the key header must never follow a redirect to another host");
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task Redirect_Misconfigured(HttpStatusCode status)
    {
        var (client, _) = Create(_ =>
        {
            var response = new HttpResponseMessage(status);
            response.Headers.Location = new Uri("https://www.example.com/api/LabConnector/Config");
            return response;
        });

        var result = await client.GetConfigAsync();

        result.Kind.Should().Be(CloudCallKind.Misconfigured);
        result.Message.Should().Be("The server address redirected to https://www.example.com/api/LabConnector/Config. Enter the final https address in settings.");
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    public async Task NotFoundOrMethod_Misconfigured(HttpStatusCode status)
    {
        var (client, _) = Create(_ => new HttpResponseMessage(status));

        var result = await client.SendResultsAsync(new ResultsRequest(new List<ResultItem>()));

        result.Kind.Should().Be(CloudCallKind.Misconfigured);
        result.Message.Should().Contain("api.example.com").And.Contain(((int)status).ToString());
    }

    [Fact]
    public async Task Status408_Network()
    {
        var (client, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.RequestTimeout));

        (await client.GetConfigAsync()).Kind.Should().Be(CloudCallKind.Network);
    }

    [Fact]
    public async Task Pair_InvalidServerAddress_BadRequestNoCall()
    {
        var (client, handler) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var result = await client.PairAsync(new PairRequest("ABCD1234", "PC", "Win", "1.0.0"), "http://hms.example.com", "demo");

        result.Kind.Should().Be(CloudCallKind.BadRequest);
        result.Message.Should().Contain("https://");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Pair_InvalidHospitalCode_BadRequestNoCall()
    {
        var (client, handler) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var result = await client.PairAsync(new PairRequest("ABCD1234", "PC", "Win", "1.0.0"), "https://api.example.com", "City Hospital");

        result.Kind.Should().Be(CloudCallKind.BadRequest);
        result.Message.Should().Contain("Hospital code");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Authenticated_InvalidSavedAddress_BadRequestNoCall()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = new LabCloudClient(new HttpClient(handler),
            () => Settings with { ServerAddress = "http://evil.example.com" }, () => Key, "1.0.0");

        var result = await client.GetConfigAsync();

        result.Kind.Should().Be(CloudCallKind.BadRequest);
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Authenticated_NotPaired_MisconfiguredNoCall()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = new LabCloudClient(new HttpClient(handler), () => Settings, () => null, "1.0.0");

        var result = await client.HeartbeatAsync(new HeartbeatRequest("1.0.0", 0, null, new()));

        result.Kind.Should().Be(CloudCallKind.Misconfigured);
        result.Message.Should().Contain("pair");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task BadRequest_PrefersFieldErrorOverGenericMessage()
    {
        var (client, _) = Create(_ => Json(HttpStatusCode.BadRequest,
            """{"success":false,"message":"Validation failed.","data":{"fieldErrors":{"pairingCode":"Pairing code has expired. Ask the HMS admin for a new one."}}}"""));

        var result = await client.PairAsync(new PairRequest("ABCD1234", "PC", "Win", "1.0.0"), "https://api.example.com", "demo");

        result.Message.Should().Be("Pairing code has expired. Ask the HMS admin for a new one.");
    }

    [Fact]
    public async Task Network_MessageIncludesInnerException()
    {
        var (client, _) = Create(_ => throw new HttpRequestException("An error occurred while sending the request.",
            new IOException("The remote certificate is invalid according to the validation procedure.")));

        var result = await client.GetConfigAsync();

        result.Kind.Should().Be(CloudCallKind.Network);
        result.Message.Should().Contain("The remote certificate is invalid");
    }
}
