using System.Net;
using System.Text;
using System.Text.Json;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Tests;

/// <summary>Host query contract: <c>GET LabConnector/Orders?since=</c> and <c>GET LabConnector/Orders/{sampleNo}?machineId=</c>.</summary>
public sealed class LabCloudClientOrderTests
{
    private static readonly Guid MachineId = Guid.Parse("aaaaaaaa-2222-3333-4444-555555555555");

    private static readonly ConnectorSettings Settings = new()
    {
        ServerAddress = "https://api.example.com",
        HospitalCode = "city-hospital",
        LabConnectorID = Guid.NewGuid(),
    };

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (LabCloudClient Client, FakeHandler Handler) Create(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new FakeHandler(respond);
        return (new LabCloudClient(new HttpClient(handler), () => Settings, () => "lck_key", "1.0.0"), handler);
    }

    [Fact]
    public async Task Orders_SendsSinceTicks_ParsesPage()
    {
        var (client, handler) = Create(_ => Json(HttpStatusCode.OK,
            $$$"""{"success":true,"message":"","data":{"serverTicks":638999000000000000,"orders":[{"sampleNo":"2611300042","labReportMachineID":"{{{MachineId}}}","codes":["WBC","RBC"],"cancelled":false},{"sampleNo":"2611300043","labReportMachineID":"{{{MachineId}}}","codes":[],"cancelled":true}]}}"""));

        var result = await client.GetOrdersAsync(638998000000000000);

        result.Kind.Should().Be(CloudCallKind.Ok);
        result.Data!.ServerTicks.Should().Be(638999000000000000);
        result.Data.Orders.Should().HaveCount(2);
        result.Data.Orders[0].Should().BeEquivalentTo(new LabConnectorOrder("2611300042", MachineId, new List<string> { "WBC", "RBC" }, false));
        result.Data.Orders[1].Cancelled.Should().BeTrue();
        var request = handler.Requests.Single();
        request.Method.Should().Be(HttpMethod.Get);
        request.RequestUri.Should().Be(new Uri("https://api.example.com/api/LabConnector/Orders?since=638998000000000000"));
        request.Headers.GetValues(LabCloudClient.KeyHeader).Single().Should().Be("lck_key");
    }

    [Fact]
    public async Task Order_SingleLookup_EscapesSampleAndSendsMachine()
    {
        var (client, handler) = Create(_ => Json(HttpStatusCode.OK,
            $$$"""{"success":true,"message":"","data":{"sampleNo":"A 1/2","labReportMachineID":"{{{MachineId}}}","codes":["PLT"],"cancelled":false}}"""));

        var result = await client.GetOrderAsync("A 1/2", MachineId);

        result.Kind.Should().Be(CloudCallKind.Ok);
        result.Data!.Codes.Should().Equal("PLT");
        handler.Requests.Single().RequestUri!.AbsoluteUri.Should().Be(
            "https://api.example.com/api/LabConnector/Orders/A%201%2F2?machineId=aaaaaaaa-2222-3333-4444-555555555555");
    }

    [Fact]
    public async Task Order_404_IsNotFoundNotMisconfigured()
    {
        var (client, _) = Create(_ => Json(HttpStatusCode.NotFound, """{"success":false,"message":"No order for sample 99 on this machine.","data":null}"""));

        var result = await client.GetOrderAsync("99", MachineId);

        result.Kind.Should().Be(CloudCallKind.NotFound);
        result.Message.Should().Be("No order for sample 99 on this machine.");
    }

    [Fact]
    public async Task Orders_404_StillMisconfigured()
    {
        var (client, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var result = await client.GetOrdersAsync(0);

        result.Kind.Should().Be(CloudCallKind.Misconfigured, "the order list endpoint missing means HMS needs an update");
    }

    [Fact]
    public void MachineConfig_OrderFieldsMissing_DefaultToOffAndRunDefault()
    {
        var json = $$"""{"labReportMachineID":"{{MachineId}}","machineName":"XN-550","framing":"Astm1381","connectionType":"Lan","listenPort":5000}""";

        var machine = JsonSerializer.Deserialize<MachineConfig>(json, CloudContracts.CloudJson)!;

        machine.IsOrderQuery.Should().BeFalse();
        machine.NoOrderAction.Should().BeNull();
        machine.DoNotRunWithoutOrder.Should().BeFalse();
    }

    [Fact]
    public void MachineConfig_OrderFields_Read()
    {
        var json = $$"""{"labReportMachineID":"{{MachineId}}","machineName":"XN-550","isOrderQuery":true,"noOrderAction":"DoNotRun"}""";

        var machine = JsonSerializer.Deserialize<MachineConfig>(json, CloudContracts.CloudJson)!;

        machine.IsOrderQuery.Should().BeTrue();
        machine.DoNotRunWithoutOrder.Should().BeTrue();
    }
}
