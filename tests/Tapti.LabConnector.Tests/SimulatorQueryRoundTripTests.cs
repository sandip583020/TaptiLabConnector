using System.Net;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Hosting;
using Tapti.LabConnector.Service.Sessions;
using Tapti.LabConnector.Service.Transports;
using Tapti.LabConnector.Simulator;

namespace Tapti.LabConnector.Tests;

/// <summary>Simulator <c>--query</c> against a real connector listener (transport + session + responder) and a fake HMS.</summary>
public sealed class SimulatorQueryRoundTripTests : IDisposable
{
    private static readonly Guid MachineId = Guid.Parse("dddddddd-1111-2222-3333-444444444444");

    private readonly TempRoot _temp = new();
    private readonly ListLogger _logger = new();
    private readonly FakeCloudApi _api = new();
    private readonly ConfigState _config = new();
    private readonly RecordingSink _sink = new();
    private readonly OrderCacheStore _cache;
    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(60));

    public SimulatorQueryRoundTripTests()
    {
        _cache = new OrderCacheStore(_temp.Paths, TimeProvider.System);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        _temp.Dispose();
    }

    private async Task<int> StartConnectorAsync(string? noOrderAction = null)
    {
        _config.Update(new ConnectorConfig(WorkerTestData.ConnectorId, "Lab PC", "Active", "1", null, new List<MachineConfig>
        {
            new(MachineId, "XN-550", "SysmexXnL", "Astm1381", "Lan", 5000, "127.0.0.1", null, null, null, null, null, IsOrderQuery: true, NoOrderAction: noOrderAction),
        }));
        var runtime = new ConnectorRuntime(WorkerTestData.PairedSettings, hasKey: true, TimeProvider.System);
        var responder = new QueryResponder(_config, _cache, _api, runtime, _logger, TimeProvider.System);
        var transport = new TcpServerTransport(0, "127.0.0.1", _logger, IPAddress.Loopback);
        var session = new AstmSession(MachineId, "XN-550", _sink, new MachineRuntimeState(MachineId, "XN-550", transport.Describe()), null, _logger, TimeProvider.System, queries: responder);
        _ = transport.RunAsync(session.RunAsync, _cts.Token);
        return await transport.Listening.WaitAsync(NetTestHelpers.Generous);
    }

    private async Task<(int Exit, string Output, string Error)> QueryAsync(int port, string sampleId)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await SimulatorCommand.RunAsync(["--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture), "--query", sampleId], output, error, _cts.Token);
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task SimulatorQuery_CachedOrder_PrintsCodes()
    {
        await _cache.ApplyPageAsync(new[] { new LabConnectorOrder("2611300042", MachineId, new List<string> { "WBC", "RBC", "PLT" }, false) }, 1);
        var port = await StartConnectorAsync();

        var (exit, output, error) = await QueryAsync(port, "2611300042");

        exit.Should().Be(0, error);
        output.Should().Contain("Sample 2611300042: report type Q").And.Contain("WBC, RBC, PLT");
        _sink.Stored.Should().BeEmpty("the query is not a result");
    }

    [Fact]
    public async Task SimulatorQuery_UnknownSampleDoNotRun_PrintsX()
    {
        var port = await StartConnectorAsync(noOrderAction: "DoNotRun");

        var (exit, output, error) = await QueryAsync(port, "999");

        exit.Should().Be(0, error);
        output.Should().Contain("Sample 999: report type X");
        _api.OrderLookups.Should().ContainSingle("a cache miss asks HMS once");
    }

    [Fact]
    public void SimulatorQuery_ParseOrder_ReadsReportTypeAndCodes()
    {
        var records = Tapti.LabConnector.Core.Astm.AstmOrderBuilder.Build(
            new Tapti.LabConnector.Core.Astm.AstmQuery("42", "B", null, null), new[] { "WBC", "RET%" }, Tapti.LabConnector.Core.Astm.OrderReply.Order, "Tapti", DateTime.Now);

        var reply = QueryClient.ParseOrder(string.Join("\r", records));

        reply.Should().BeEquivalentTo(new OrderReplyInfo("Q", "42", new[] { "WBC", "RET%" }));
    }

    [Fact]
    public async Task SimulatorQuery_FileAndQuery_Refused()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exit = await SimulatorCommand.RunAsync(["--port", "5000", "--query", "1", "--file", "x.astm"], output, error, CancellationToken.None);

        exit.Should().Be(1);
        error.ToString().Should().Contain("either --file or --query");
    }
}
