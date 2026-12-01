using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Astm;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Hosting;
using Tapti.LabConnector.Service.Sessions;
using Tapti.LabConnector.Service.Transports;

namespace Tapti.LabConnector.Tests;

public sealed class MachineHostTests : IDisposable
{
    private readonly TempRoot _temp = new();
    private readonly ListLogger _logger = new();
    private readonly ConfigState _config = new();
    private readonly MachineRuntimeRegistry _registry = new();
    private readonly RecordingSink _outbox = new();

    public void Dispose() => _temp.Dispose();

    private MachineHost NewHost(ConnectorSettings settings, ITransportFactory transports) =>
        new(_config, settings, _outbox, _temp.Paths, _registry, new MessageTrace(_temp.Paths, enabled: false), transports, _logger, TimeProvider.System);

    private static MachineConfig Lan(Guid id, string name, int port, string? framing = "Astm1381") =>
        new(id, name, "SysmexXnL", framing, "Lan", port, "127.0.0.1", null, null, null, null, null);

    private static ConnectorConfig Config(params MachineConfig[] machines) =>
        new(Guid.NewGuid(), "Lab PC", "Active", "1", null, machines.ToList());

    [Fact]
    public async Task MachineHost_CaptureMode_ReceivesAndWritesCaptureFile()
    {
        var port = NetTestHelpers.FreeLoopbackPort();
        var settings = new ConnectorSettings
        {
            CaptureOnly = true,
            CaptureMachines = [new CaptureMachine { Name = "XN-550", ConnectionType = "Lan", ListenPort = port, AllowedPeerIP = "127.0.0.1" }],
        };
        using var host = NewHost(settings, new TransportFactory(IPAddress.Loopback));
        await host.StartAsync(CancellationToken.None);
        try
        {
            using (var client = await NetTestHelpers.ConnectWithRetryAsync(port))
            {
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

            Directory.GetFiles(_temp.Paths.CaptureDirectory, "*_XN-550.astm", SearchOption.AllDirectories).Should().ContainSingle();
            _outbox.Stored.Should().BeEmpty("capture-only mode never queues for upload");
            _registry.Snapshot(DateTime.Now).Should().ContainSingle().Which.Name.Should().Be("XN-550");
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
        _registry.Snapshot(DateTime.Now).Should().BeEmpty();
    }

    [Fact]
    public async Task MachineHost_RefusedPeer_RecordedOnMachineState()
    {
        var transports = new FakeTransportFactory();
        using var host = NewHost(new ConnectorSettings(), transports);
        await host.StartAsync(CancellationToken.None);
        try
        {
            var id = Guid.NewGuid();
            _config.Update(Config(Lan(id, "XN-550", 5000)));
            await NetTestHelpers.WaitUntilAsync(() => _registry.All.Count == 1, "the machine starts");

            var before = DateTime.Now;
            transports.Created.Single().Refuse("192.168.0.128");

            var status = _registry.Snapshot(DateTime.Now).Single();
            status.RefusedPeerIP.Should().Be("192.168.0.128");
            status.RefusedAt.Should().NotBeNull().And.BeOnOrAfter(before.AddSeconds(-1));
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task MachineHost_ConfigChange_RestartsOnlyChangedMachine()
    {
        var transports = new FakeTransportFactory();
        using var host = NewHost(new ConnectorSettings(), transports);
        await host.StartAsync(CancellationToken.None);
        try
        {
            var a = Guid.NewGuid();
            var b = Guid.NewGuid();
            _config.Update(Config(Lan(a, "XN-550", 5000), Lan(b, "XP-100", 5001)));
            await NetTestHelpers.WaitUntilAsync(() => transports.Created.Count == 2, "both machines start");

            _config.Update(Config(Lan(a, "XN-550", 5000), Lan(b, "XP-100", 5002)));
            await NetTestHelpers.WaitUntilAsync(() => transports.Created.Count == 3, "the changed machine restarts");

            var created = transports.Created.ToArray();
            created.Count(t => t.Settings.ListenPort == 5000).Should().Be(1, "an unchanged machine keeps its connection");
            created.Single(t => t.Settings.ListenPort == 5000).Stopped.Task.IsCompleted.Should().BeFalse();
            await created.Single(t => t.Settings.ListenPort == 5001).Stopped.Task.WaitAsync(NetTestHelpers.Generous);
            created.Single(t => t.Settings.ListenPort == 5002).Stopped.Task.IsCompleted.Should().BeFalse();

            _config.Update(Config(Lan(b, "XP-100", 5002)));
            await created.Single(t => t.Settings.ListenPort == 5000).Stopped.Task.WaitAsync(NetTestHelpers.Generous);
            await NetTestHelpers.WaitUntilAsync(() => _registry.Snapshot(DateTime.Now).Count == 1, "the removed machine leaves the status list");
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
        transports.Created.Should().OnlyContain(t => t.Stopped.Task.IsCompleted, "stopping the service stops every machine");
    }

    [Fact]
    public async Task MachineHost_UnknownFraming_SkippedAndLogged()
    {
        var transports = new FakeTransportFactory();
        using var host = NewHost(new ConnectorSettings(), transports);
        await host.StartAsync(CancellationToken.None);
        try
        {
            _config.Update(Config(Lan(Guid.NewGuid(), "Future analyzer", 5000, framing: "Poct1A"), Lan(Guid.NewGuid(), "XN-550", 5001)));
            await NetTestHelpers.WaitUntilAsync(() => transports.Created.Count == 1, "the valid machine starts");
            await NetTestHelpers.WaitUntilAsync(
                () => _logger.Messages(LogLevel.Error).Any(m => m.Contains("Future analyzer") && m.Contains("Poct1A")),
                "the skipped machine is reported");
            transports.Created.Single().Settings.ListenPort.Should().Be(5001);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task MachineHost_Hl7MllpMachine_ReceivesStoresThenAcks()
    {
        var port = NetTestHelpers.FreeLoopbackPort();
        var id = Guid.NewGuid();
        using var host = NewHost(new ConnectorSettings(), new TransportFactory(IPAddress.Loopback));
        await host.StartAsync(CancellationToken.None);
        try
        {
            _config.Update(Config(Lan(id, "BC-5380", port, framing: "hl7mllp")));
            using var client = await NetTestHelpers.ConnectWithRetryAsync(port);
            var stream = client.GetStream();

            await stream.WriteAsync(MllpFramerTests.Block(MllpFramerTests.OruA));
            var ack = await Hl7SessionTests.ReadBlockAsync(stream);

            ack.Should().Contain("MSA|AA|17|");
            var stored = _outbox.Stored.Should().ContainSingle("the ACK is sent only after the message is stored").Subject;
            stored.MachineId.Should().Be(id);
            stored.RawText.Should().Be(MllpFramerTests.OruA);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task MachineHost_FramingChange_RestartsMachine()
    {
        var transports = new FakeTransportFactory();
        using var host = NewHost(new ConnectorSettings(), transports);
        await host.StartAsync(CancellationToken.None);
        try
        {
            var id = Guid.NewGuid();
            _config.Update(Config(Lan(id, "Analyzer", 5000)));
            await NetTestHelpers.WaitUntilAsync(() => transports.Created.Count == 1, "the machine starts");

            _config.Update(Config(Lan(id, "Analyzer", 5000, framing: "Hl7Mllp")));
            await NetTestHelpers.WaitUntilAsync(() => transports.Created.Count == 2, "a new framing restarts the link");
            await transports.Created.First().Stopped.Task.WaitAsync(NetTestHelpers.Generous);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task MachineHost_DuplicatePort_SecondMachineSkipped()
    {
        var transports = new FakeTransportFactory();
        using var host = NewHost(new ConnectorSettings(), transports);
        await host.StartAsync(CancellationToken.None);
        try
        {
            _config.Update(Config(Lan(Guid.NewGuid(), "XN-550", 5000), Lan(Guid.NewGuid(), "XP-100", 5000)));
            await NetTestHelpers.WaitUntilAsync(
                () => _logger.Messages(LogLevel.Error).Any(m => m.Contains("XP-100") && m.Contains("5000")),
                "the port clash is reported");
            transports.Created.Should().ContainSingle();
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task MachineHost_PairedModeUsesOutboxSink()
    {
        var port = NetTestHelpers.FreeLoopbackPort();
        using var host = NewHost(new ConnectorSettings(), new TransportFactory(IPAddress.Loopback));
        await host.StartAsync(CancellationToken.None);
        try
        {
            var id = Guid.NewGuid();
            _config.Update(Config(Lan(id, "XN-550", port)));
            using (var client = await NetTestHelpers.ConnectWithRetryAsync(port))
            {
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

            _outbox.Stored.Should().ContainSingle().Which.MachineId.Should().Be(id);
            Directory.GetFiles(_temp.Paths.CaptureDirectory, "*", SearchOption.AllDirectories).Should().BeEmpty();
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task MachineHost_LanMachineWithoutAllowedIp_NotStarted()
    {
        var transports = new FakeTransportFactory();
        using var host = NewHost(new ConnectorSettings(), transports);
        await host.StartAsync(CancellationToken.None);
        try
        {
            var open = new MachineConfig(Guid.NewGuid(), "XP-100", "SysmexXnL", "Astm1381", "Lan", 5000, null, null, null, null, null, null);
            _config.Update(Config(open, Lan(Guid.NewGuid(), "XN-550", 5001)));
            await NetTestHelpers.WaitUntilAsync(() => transports.Created.Count == 1, "the machine with an allowed IP starts");
            await NetTestHelpers.WaitUntilAsync(
                () => _logger.Messages(LogLevel.Error).Any(m => m.Contains("Enter the analyzer's IP address for XP-100 in HMS")),
                "the open machine is refused with an actionable message");
            transports.Created.Single().Settings.ListenPort.Should().Be(5001);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task MachineHost_DuplicateMachineId_ReportedNotThrown()
    {
        var transports = new FakeTransportFactory();
        using var host = NewHost(new ConnectorSettings(), transports);
        await host.StartAsync(CancellationToken.None);
        try
        {
            var id = Guid.NewGuid();
            _config.Update(Config(Lan(id, "XN-550", 5000), Lan(id, "XN-550 copy", 5001)));
            await NetTestHelpers.WaitUntilAsync(
                () => _logger.Messages(LogLevel.Error).Any(m => m.Contains("XN-550 copy") && m.Contains("more than once")),
                "the duplicate is reported");
            // The error is logged before the first machine starts: wait for its transport, then check no second one.
            await NetTestHelpers.WaitUntilAsync(() => !transports.Created.IsEmpty, "the first machine starts");
            await NetTestHelpers.WaitUntilAsync(() => _registry.All.Count == 1, "the first machine is registered");
            transports.Created.Should().ContainSingle();

            // The host is still alive and follows the next configuration.
            _config.Update(Config(Lan(id, "XN-550", 5002)));
            await NetTestHelpers.WaitUntilAsync(() => transports.Created.Count == 2, "the next configuration is applied");
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private sealed class FakeTransportFactory : ITransportFactory
    {
        public ConcurrentQueue<FakeTransport> Created { get; } = new();

        public ITransport Create(TransportSettings settings, ILogger logger)
        {
            var transport = new FakeTransport(settings);
            Created.Enqueue(transport);
            return transport;
        }
    }

    private sealed class FakeTransport(TransportSettings settings) : ITransport
    {
        public TransportSettings Settings { get; } = settings;

        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RunAsync(Func<Stream, string, CancellationToken, Task> onConnection, CancellationToken ct)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                Stopped.TrySetResult();
            }
        }

        public string Describe() => $"fake {Settings.ListenPort}";

        public event Action<string>? PeerRefused;

        public void Refuse(string peer) => PeerRefused?.Invoke(peer);
    }
}
