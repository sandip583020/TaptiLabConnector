using System.Net;
using System.Net.Sockets;
using Tapti.LabConnector.Core.Astm;
using Tapti.LabConnector.Service.Hosting;
using Tapti.LabConnector.Service.Sessions;
using Tapti.LabConnector.Service.Transports;
using Tapti.LabConnector.Simulator;

namespace Tapti.LabConnector.Tests;

public sealed class SimulatorRoundTripTests : IDisposable
{
    private readonly ListLogger _logger = new();
    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(60));
    private readonly RecordingSink _sink = new();

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }

    private static string SamplePath(string name) => Path.Combine(AppContext.BaseDirectory, "samples", name);

    /// <summary>A real connector listener (transport + session) on a free loopback port.</summary>
    private async Task<(int Port, Task Run)> StartConnectorAsync()
    {
        var transport = new TcpServerTransport(0, "127.0.0.1", _logger, IPAddress.Loopback);
        var id = Guid.NewGuid();
        var session = new AstmSession(id, "XN-550", _sink, new MachineRuntimeState(id, "XN-550", transport.Describe()), null, _logger, TimeProvider.System);
        var run = transport.RunAsync(session.RunAsync, _cts.Token);
        return (await transport.Listening.WaitAsync(NetTestHelpers.Generous), run);
    }

    private static async Task<SendResult> SendAsync(int port, IReadOnlyList<string> records, AnalyzerOptions options)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        return await AnalyzerClient.SendAsync(client.GetStream(), records, options, CancellationToken.None);
    }

    [Fact]
    public async Task Simulator_SendsCbc_ConnectorStoresIt()
    {
        var (port, _) = await StartConnectorAsync();
        var records = SampleFile.ReadRecords(SamplePath("xn550-cbc.astm"));

        var result = await SendAsync(port, records, new AnalyzerOptions());

        result.Outcome.Should().Be(SendOutcome.Sent);
        result.Resends.Should().Be(0);
        result.Frames.Should().Be(records.Count);
        await _sink.FirstStored.Task.WaitAsync(NetTestHelpers.Generous);
        _sink.Stored.Should().ContainSingle().Which.RawText.Should().Be(string.Join("\r", records));
        records[0].Should().StartWith("H|");
        records[^1].Should().StartWith("L|");
    }

    [Theory]
    [InlineData("xn550-cbc.astm")]
    [InlineData("xn550-rerun.astm")]
    [InlineData("xn550-qc.astm")]
    [InlineData("xn550-error-values.astm")]
    [InlineData("xn550-barcode-err.astm")]
    public async Task Simulator_EverySample_RoundTripsWithSmallFrames(string sample)
    {
        var (port, _) = await StartConnectorAsync();
        var records = SampleFile.ReadRecords(SamplePath(sample));

        var result = await SendAsync(port, records, new AnalyzerOptions(FrameSize: 40));

        result.Outcome.Should().Be(SendOutcome.Sent, result.Message);
        await _sink.FirstStored.Task.WaitAsync(NetTestHelpers.Generous);
        _sink.Stored.Single().RawText.Should().Be(string.Join("\r", records), "ETB-split frames are joined exactly");
    }

    [Fact]
    public async Task Simulator_CorruptOnce_ResendsAndSucceeds()
    {
        var (port, _) = await StartConnectorAsync();
        var records = SampleFile.ReadRecords(SamplePath("xn550-cbc.astm"));

        var result = await SendAsync(port, records, new AnalyzerOptions(CorruptChecksumOnce: true));

        result.Outcome.Should().Be(SendOutcome.Sent);
        result.Resends.Should().Be(1, "the connector NAKs the corrupted frame once");
        await _sink.FirstStored.Task.WaitAsync(NetTestHelpers.Generous);
        _sink.Stored.Should().ContainSingle().Which.RawText.Should().Be(string.Join("\r", records));
    }

    [Fact]
    public async Task Simulator_HostAlwaysNaks_StopsAfterSixResendsWithEot()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var host = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync(_cts.Token);
            var stream = peer.GetStream();
            var received = new List<byte>();
            var buffer = new byte[1024];
            int n;
            while ((n = await stream.ReadAsync(buffer, _cts.Token)) > 0)
            {
                foreach (var b in buffer.AsSpan(0, n))
                {
                    received.Add(b);
                    if (b == AstmControl.ENQ)
                    {
                        stream.WriteByte(AstmControl.ACK);
                    }
                    else if (b == AstmControl.LF)
                    {
                        stream.WriteByte(AstmControl.NAK);
                    }
                    else if (b == AstmControl.EOT)
                    {
                        return received;
                    }
                }
            }
            return received;
        });

        var result = await SendAsync(port, SampleFile.ReadRecords(SamplePath("xn550-qc.astm")), new AnalyzerOptions());

        result.Outcome.Should().Be(SendOutcome.NakLimit);
        result.Resends.Should().Be(6);
        var bytes = await host.WaitAsync(NetTestHelpers.Generous);
        bytes.Count(b => b == AstmControl.STX).Should().Be(7, "the first send plus six resends");
        bytes[^1].Should().Be(AstmControl.EOT, "the analyzer ends the transfer after giving up");
    }

    [Fact]
    public async Task Simulator_HostNeverAnswers_Timeout()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accept = listener.AcceptTcpClientAsync(_cts.Token).AsTask();

        var result = await SendAsync(port, ["H|\\^&", "L|1|N"], new AnalyzerOptions(AckTimeout: TimeSpan.FromMilliseconds(300)));

        result.Outcome.Should().Be(SendOutcome.Timeout);
        result.Message.Should().Contain("No answer");
        (await accept).Dispose();
    }

    [Fact]
    public async Task Command_SendsFileAndRepeats_ExitZero()
    {
        var (port, _) = await StartConnectorAsync();
        var output = new StringWriter();
        var error = new StringWriter();

        var exit = await SimulatorCommand.RunAsync(
            ["--host", "127.0.0.1", "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture), "--file", SamplePath("xn550-cbc.astm"), "--repeat", "2"],
            output, error, CancellationToken.None);

        exit.Should().Be(0, error.ToString());
        output.ToString().Should().Contain("xn550-cbc.astm").And.Contain("2 of 2");
        await NetTestHelpers.WaitUntilAsync(() => _sink.Stored.Count == 2, "both copies are stored");
    }

    [Theory]
    [InlineData("")]
    [InlineData("--port 5000")]
    [InlineData("--port abc --file x.astm")]
    [InlineData("--port 5000 --file missing-file.astm")]
    [InlineData("--port 5000 --file x.astm --frame-size 0")]
    public async Task Command_BadArguments_ExitOneWithReason(string commandLine)
    {
        var args = commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var output = new StringWriter();
        var error = new StringWriter();

        var exit = await SimulatorCommand.RunAsync(args, output, error, CancellationToken.None);

        exit.Should().Be(1);
        error.ToString().Trim().Should().NotBeEmpty().And.NotContain("Exception");
    }
}
