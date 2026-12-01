using System.Text.Json;
using Tapti.LabConnector.Core.Cloud;

namespace Tapti.LabConnector.Tests;

public class CloudContractsJsonTests
{
    [Fact]
    public void Contracts_SerializeCamelCase_LocalTimesNoOffset()
    {
        var machineId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var request = new ResultsRequest(new List<ResultItem>
        {
            new("abc", machineId, new DateTime(2026, 11, 30, 4, 30, 15, 123, DateTimeKind.Local), "H|\\^&"),
        });

        var json = JsonSerializer.Serialize(request, CloudContracts.CloudJson);

        json.Should().Be(
            "{\"items\":[{\"messageHash\":\"abc\",\"labReportMachineID\":\"11111111-2222-3333-4444-555555555555\"," +
            "\"labReceivedAt\":\"2026-11-30T04:30:15\",\"rawText\":\"H|\\\\^\\u0026\"}]}");

        var heartbeat = new HeartbeatRequest("1.0.0", 3, null, new List<MachineHeartbeat>
        {
            new(machineId, true, new DateTime(2026, 11, 30, 23, 59, 59, DateTimeKind.Unspecified)),
            new(machineId, false, null),
        });
        var hbJson = JsonSerializer.Serialize(heartbeat, CloudContracts.CloudJson);
        hbJson.Should().Contain("\"connectorVersion\":\"1.0.0\"")
            .And.Contain("\"queueLength\":3")
            .And.Contain("\"lastError\":null")
            .And.Contain("\"isConnected\":true")
            .And.Contain("\"lastMessageAt\":\"2026-11-30T23:59:59\"")
            .And.Contain("\"lastMessageAt\":null");

        var refused = JsonSerializer.Serialize(
            new MachineHeartbeat(machineId, false, null, "192.168.0.128", new DateTime(2026, 11, 30, 4, 30, 0, DateTimeKind.Unspecified)),
            CloudContracts.CloudJson);
        refused.Should().Contain("\"refusedPeerIP\":\"192.168.0.128\"").And.Contain("\"refusedAt\":\"2026-11-30T04:30:00\"");

        var withProblem = JsonSerializer.Serialize(new MachineHeartbeat(machineId, true, null, LastProblem: "not ASTM"), CloudContracts.CloudJson);
        withProblem.Should().Contain("\"lastProblem\":\"not ASTM\"");
        var withIps = JsonSerializer.Serialize(new HeartbeatRequest("1.0.4", 0, null, new List<MachineHeartbeat>(), new List<string> { "192.168.0.5" }), CloudContracts.CloudJson);
        withIps.Should().Contain("\"localIPs\":[\"192.168.0.5\"]");

        var pair = JsonSerializer.Serialize(new PairRequest("ABCD1234", "LAB-PC", "Windows 11", "1.0.0"), CloudContracts.CloudJson);
        pair.Should().Be("{\"pairingCode\":\"ABCD1234\",\"hostName\":\"LAB-PC\",\"osVersion\":\"Windows 11\",\"connectorVersion\":\"1.0.0\"}");
    }

    [Fact]
    public void Contracts_UtcTime_SentAsLocalWallClock()
    {
        var utc = new DateTime(2026, 11, 29, 23, 0, 0, DateTimeKind.Utc);
        var json = JsonSerializer.Serialize(new MachineHeartbeat(Guid.Empty, true, utc), CloudContracts.CloudJson);

        json.Should().Contain($"\"lastMessageAt\":\"{utc.ToLocalTime():yyyy-MM-ddTHH:mm:ss}\"");
    }

    [Fact]
    public void Contracts_DeserializeConfigEnvelope()
    {
        var json = """
        {"success":true,"message":"","data":{"labConnectorID":"11111111-2222-3333-4444-555555555555",
         "connectorName":"Lab PC","status":"Active","configVersion":"638999","minimumConnectorVersion":"1.0.0",
         "machines":[{"labReportMachineID":"aaaaaaaa-2222-3333-4444-555555555555","machineName":"XN-550",
         "analyzerDriver":"SysmexXnL","framing":"Astm1381","connectionType":"Lan","listenPort":5000,
         "allowedPeerIP":"192.168.1.20","comPort":null,"baudRate":null,"dataBits":null,"parity":null,"stopBits":null}]}}
        """;

        var envelope = JsonSerializer.Deserialize<ApiEnvelope<ConnectorConfig>>(json, CloudContracts.CloudJson)!;

        envelope.Success.Should().BeTrue();
        var config = envelope.Data!;
        config.Status.Should().Be("Active");
        config.ConfigVersion.Should().Be("638999");
        config.Machines.Should().ContainSingle();
        var m = config.Machines[0];
        m.MachineName.Should().Be("XN-550");
        m.Framing.Should().Be("Astm1381");
        m.ListenPort.Should().Be(5000);
        m.AllowedPeerIP.Should().Be("192.168.1.20");
        m.BaudRate.Should().BeNull();
    }
}
