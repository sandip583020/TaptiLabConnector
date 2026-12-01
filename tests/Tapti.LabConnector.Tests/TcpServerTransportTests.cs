using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Astm;
using Tapti.LabConnector.Service.Hosting;
using Tapti.LabConnector.Service.Sessions;
using Tapti.LabConnector.Service.Transports;

namespace Tapti.LabConnector.Tests;

public sealed class TcpServerTransportTests : IDisposable
{
    private readonly ListLogger _logger = new();
    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(30));

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }

    private TcpServerTransport NewTransport(string? allowed) => new(0, allowed, _logger, IPAddress.Loopback);

    [Fact]
    public async Task Tcp_PeerNotAllowed_Refused()
    {
        var transport = NewTransport("10.255.255.1");
        var sessions = 0;
        var run = transport.RunAsync((_, _, _) =>
        {
            Interlocked.Increment(ref sessions);
            return Task.CompletedTask;
        }, _cts.Token);
        var port = await transport.Listening.WaitAsync(NetTestHelpers.Generous);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        stream.WriteByte(AstmControl.ENQ);

        (await NetTestHelpers.ReadByteOrClosedAsync(stream)).Should().Be(-1, "the connection is closed without an answer");
        sessions.Should().Be(0);
        _logger.Messages(LogLevel.Warning).Should().ContainSingle()
            .Which.Should().Be($"Refused connection from 127.0.0.1 on port {port}: only 10.255.255.1 is allowed");

        _cts.Cancel();
        await run.WaitAsync(NetTestHelpers.Generous);
    }

    [Fact]
    public async Task Tcp_AllowedPeer_SessionRuns()
    {
        var transport = NewTransport("127.0.0.1");
        var sink = new RecordingSink();
        var machineId = Guid.NewGuid();
        var state = new MachineRuntimeState(machineId, "XN-550", transport.Describe());
        var session = new AstmSession(machineId, "XN-550", sink, state, null, _logger, TimeProvider.System);
        var peers = new ConcurrentQueue<string>();
        var run = transport.RunAsync((stream, peer, ct) =>
        {
            peers.Enqueue(peer);
            return session.RunAsync(stream, peer, ct);
        }, _cts.Token);
        var port = await transport.Listening.WaitAsync(NetTestHelpers.Generous);

        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            var stream = client.GetStream();
            stream.WriteByte(AstmControl.ENQ);
            (await NetTestHelpers.ReadByteAsync(stream)).Should().Be(AstmControl.ACK);
            foreach (var frame in AstmFrameBuilder.Build(AstmTestFrames.CbcRecords))
            {
                await stream.WriteAsync(frame);
                (await NetTestHelpers.ReadByteAsync(stream)).Should().Be(AstmControl.ACK);
            }
            stream.WriteByte(AstmControl.EOT);
        }

        await sink.FirstStored.Task.WaitAsync(NetTestHelpers.Generous);
        peers.Should().ContainSingle().Which.Should().Be("127.0.0.1");
        sink.Stored.Single().RawText.Should().Be(string.Join("\r", AstmTestFrames.CbcRecords));
        _logger.Messages(LogLevel.Information).Should().Contain($"Listening on port {port} (only 127.0.0.1)");

        _cts.Cancel();
        await run.WaitAsync(NetTestHelpers.Generous);
    }

    [Fact]
    public async Task Tcp_NoAllowedPeer_AnyComputerAccepted()
    {
        var transport = NewTransport(null);
        var connected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = transport.RunAsync((_, peer, _) =>
        {
            connected.TrySetResult(peer);
            return Task.CompletedTask;
        }, _cts.Token);
        var port = await transport.Listening.WaitAsync(NetTestHelpers.Generous);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);

        (await connected.Task.WaitAsync(NetTestHelpers.Generous)).Should().Be("127.0.0.1");
        _cts.Cancel();
        await run.WaitAsync(NetTestHelpers.Generous);
    }

    [Fact]
    public async Task Tcp_NewAllowedConnection_ClosesPrevious()
    {
        var transport = NewTransport("127.0.0.1");
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var run = transport.RunAsync(async (stream, _, ct) =>
        {
            if (Interlocked.Increment(ref count) == 2)
            {
                second.TrySetResult();
            }
            // Behave like a session: read until the connection ends or is cancelled.
            var buffer = new byte[16];
            try
            {
                while (await stream.ReadAsync(buffer, ct) > 0)
                {
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
        }, _cts.Token);
        var port = await transport.Listening.WaitAsync(NetTestHelpers.Generous);

        using var first = new TcpClient();
        await first.ConnectAsync(IPAddress.Loopback, port);
        await NetTestHelpers.WaitUntilAsync(() => Volatile.Read(ref count) == 1, "the first connection is handed over");

        using var replacement = new TcpClient();
        await replacement.ConnectAsync(IPAddress.Loopback, port);
        await second.Task.WaitAsync(NetTestHelpers.Generous);

        (await NetTestHelpers.ReadByteOrClosedAsync(first.GetStream())).Should().Be(-1, "the analyzer reconnected, so the old link is dropped");

        _cts.Cancel();
        await run.WaitAsync(NetTestHelpers.Generous);
    }

    [Fact]
    public void Tcp_Describe_NamesPortAndAllowedPeer()
    {
        new TcpServerTransport(5000, "192.168.1.20", _logger).Describe().Should().Be("LAN port 5000 (only 192.168.1.20)");
        new TcpServerTransport(5000, null, _logger).Describe().Should().Be("LAN port 5000 (any computer)");
    }

    [Fact]
    public void Tcp_InvalidAllowedPeer_Throws()
    {
        var act = () => new TcpServerTransport(5000, "not-an-ip", _logger);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task Tcp_RefusedPeer_WarningOncePerIpPerTenMinutes()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.Now);
        var transport = new TcpServerTransport(0, "10.255.255.1", _logger, IPAddress.Loopback, time);
        var run = transport.RunAsync((_, _, _) => Task.CompletedTask, _cts.Token);
        var port = await transport.Listening.WaitAsync(NetTestHelpers.Generous);

        async Task ConnectAndWaitForCloseAsync()
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            (await NetTestHelpers.ReadByteOrClosedAsync(client.GetStream())).Should().Be(-1);
        }

        await ConnectAndWaitForCloseAsync();
        await ConnectAndWaitForCloseAsync();
        await ConnectAndWaitForCloseAsync();
        _logger.Messages(LogLevel.Warning).Should().ContainSingle(m => m.StartsWith("Refused connection from 127.0.0.1", StringComparison.Ordinal));

        time.Advance(TimeSpan.FromMinutes(10));
        await ConnectAndWaitForCloseAsync();
        _logger.Messages(LogLevel.Warning).Count(m => m.StartsWith("Refused connection from 127.0.0.1", StringComparison.Ordinal)).Should().Be(2);

        _cts.Cancel();
        await run.WaitAsync(NetTestHelpers.Generous);
    }

    [Fact]
    public async Task Tcp_RefusedPeer_RaisesPeerRefusedEveryTime()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.Now);
        var transport = new TcpServerTransport(0, "10.255.255.1", _logger, IPAddress.Loopback, time);
        var refused = new System.Collections.Concurrent.ConcurrentQueue<string>();
        transport.PeerRefused += refused.Enqueue;
        var run = transport.RunAsync((_, _, _) => Task.CompletedTask, _cts.Token);
        var port = await transport.Listening.WaitAsync(NetTestHelpers.Generous);

        for (var i = 0; i < 2; i++)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            (await NetTestHelpers.ReadByteOrClosedAsync(client.GetStream())).Should().Be(-1);
        }

        refused.Should().Equal(new[] { "127.0.0.1", "127.0.0.1" }, "the throttled log warning must not throttle the hint");
        _logger.Messages(LogLevel.Warning).Should().ContainSingle(m => m.StartsWith("Refused connection from 127.0.0.1", StringComparison.Ordinal));

        _cts.Cancel();
        await run.WaitAsync(NetTestHelpers.Generous);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(5, 10)]
    [InlineData(9, 10)]
    public void Tcp_AcceptFailureDelay_GrowsTo10Seconds(int consecutiveFailures, int expectedSeconds)
    {
        TcpServerTransport.AcceptRetryDelay(consecutiveFailures).Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }
}
