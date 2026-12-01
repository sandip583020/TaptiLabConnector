using System.Text;
using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Hl7;
using Tapti.LabConnector.Service.Hosting;
using Tapti.LabConnector.Service.Sessions;
using static Tapti.LabConnector.Tests.MllpFramerTests;

namespace Tapti.LabConnector.Tests;

public sealed class Hl7SessionTests : IDisposable
{
    private readonly Guid _machineId = Guid.NewGuid();
    private readonly MachineRuntimeState _state;
    private readonly ListLogger _logger = new();
    private readonly DuplexTestStream _stream = new();
    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(30));

    public Hl7SessionTests()
    {
        _state = new MachineRuntimeState(_machineId, "BC-5380", "LAN port 5100");
    }

    public void Dispose() => _cts.Dispose();

    private Hl7Session NewSession(IMessageSink sink) =>
        new(_machineId, "BC-5380", sink, _state, trace: null, _logger, TimeProvider.System);

    /// <summary>Reads one MLLP block (VT … FS CR) and returns its text.</summary>
    internal static async Task<string> ReadBlockAsync(Stream stream)
    {
        var bytes = new List<byte>();
        (await NetTestHelpers.ReadByteAsync(stream)).Should().Be(MllpFramer.VT);
        while (true)
        {
            var b = await NetTestHelpers.ReadByteAsync(stream);
            if (b == MllpFramer.FS)
            {
                (await NetTestHelpers.ReadByteAsync(stream)).Should().Be(MllpFramer.CR);
                return Encoding.UTF8.GetString(bytes.ToArray());
            }
            bytes.Add(b);
        }
    }

    private async Task<string> NextAckAsync()
    {
        var bytes = new List<byte>();
        (await _stream.NextWrittenAsync()).Should().Be(MllpFramer.VT);
        while (true)
        {
            var b = await _stream.NextWrittenAsync();
            if (b == MllpFramer.FS)
            {
                (await _stream.NextWrittenAsync()).Should().Be(MllpFramer.CR);
                return Encoding.UTF8.GetString(bytes.ToArray());
            }
            bytes.Add(b);
        }
    }

    private async Task FinishAsync(Task run)
    {
        _stream.CompleteInput();
        await run.WaitAsync(NetTestHelpers.Generous);
    }

    [Fact]
    public async Task Hl7Session_AckSentOnlyAfterStore()
    {
        var sink = new BlockingSink();
        var run = NewSession(sink).RunAsync(_stream, "192.168.1.30", _cts.Token);

        _stream.Feed(Block(OruA));
        await sink.Entered.Task.WaitAsync(NetTestHelpers.Generous);
        _stream.WrittenCount.Should().Be(0, "no ACK before the message is stored");

        sink.Release.SetResult();
        (await NextAckAsync()).Should().Contain("MSA|AA|17|");
        sink.Stored.Should().ContainSingle().Which.Should().Be(OruA);

        await FinishAsync(run);
        _state.Snapshot(DateTime.Now).MessagesToday.Should().Be(1);
    }

    [Fact]
    public async Task Hl7Session_StoreFails_NoAckConnectionClosed_ResendOnNewConnectionStoredOnce()
    {
        var sink = new FlakySink(failures: 1);
        var session = NewSession(sink);
        var run = session.RunAsync(_stream, "192.168.1.30", _cts.Token);

        _stream.Feed(Block(OruA));
        // The session ends by itself (the transport then closes the socket) without writing anything.
        await run.WaitAsync(NetTestHelpers.Generous);
        _stream.WrittenCount.Should().Be(0, "neither AA nor AR: the analyzer's ACK timeout makes it resend");
        _logger.Messages(LogLevel.Error).Should().Contain(m => m.Contains("BC-5380") && m.Contains("disk full"));
        _logger.Messages(LogLevel.Error).Should().Contain(m => m.Contains("closing the connection"));
        _state.Snapshot(DateTime.Now).IsLinkOpen.Should().BeFalse();

        // The analyzer reconnects and resends: stored once, acknowledged.
        var second = new DuplexTestStream();
        var rerun = session.RunAsync(second, "192.168.1.30", _cts.Token);
        second.Feed(Block(OruA));
        var bytes = new List<byte>();
        while (true)
        {
            var b = await second.NextWrittenAsync();
            bytes.Add(b);
            if (b == MllpFramer.CR && bytes.Count > 1 && bytes[^2] == MllpFramer.FS)
            {
                break;
            }
        }
        Encoding.UTF8.GetString(bytes.ToArray()).Should().Contain("MSA|AA|17|");
        second.CompleteInput();
        await rerun.WaitAsync(NetTestHelpers.Generous);
        sink.Stored.Should().ContainSingle().Which.Should().Be(OruA);
    }

    [Fact]
    public async Task Hl7Session_TooLargeMessage_NotAcked_CountedInStatus()
    {
        var sink = new RecordingSink();
        var run = NewSession(sink).RunAsync(_stream, "192.168.1.30", _cts.Token);
        var huge = OruA + "\r" + string.Join("\r", Enumerable.Range(1, 5000).Select(i => $"OBX|{i}|ST|^NOTE{i}||{new string('x', 60)}"));

        _stream.Feed(Block(huge));
        _stream.Feed(Block(OruB));
        (await NextAckAsync()).Should().Contain("MSA|AA|18|", "only the message that fits is acknowledged");

        await FinishAsync(run);
        sink.Stored.Select(s => s.RawText).Should().Equal(OruB);
        _state.Snapshot(DateTime.Now).DiscardedToday.Should().Be(1);
        _logger.Messages(LogLevel.Warning).Should().Contain(m => m.Contains("larger than"));
    }

    [Fact]
    public async Task Hl7Session_MessageWithoutType_Stored()
    {
        var sink = new RecordingSink();
        var run = NewSession(sink).RunAsync(_stream, "192.168.1.30", _cts.Token);
        const string untyped = "MSH|^~\\&|BS-480||||20261201|||41|P|2.3.1\rOBR|1|2611300057\rOBX|1|NM|1|GLU|98|mg/dL";

        _stream.Feed(Block(untyped));
        (await NextAckAsync()).Should().Contain("MSA|AA|41|");

        await FinishAsync(run);
        sink.Stored.Select(s => s.RawText).Should().Equal(untyped);
    }

    [Fact]
    public async Task Hl7Session_TwoMessagesInOneRead_EachStoredAndAckedInOrder()
    {
        var sink = new RecordingSink();
        var run = NewSession(sink).RunAsync(_stream, "192.168.1.30", _cts.Token);

        _stream.Feed(Block(OruA).Concat(Block(OruB)).ToArray());
        (await NextAckAsync()).Should().Contain("MSA|AA|17|");
        (await NextAckAsync()).Should().Contain("MSA|AA|18|");

        await FinishAsync(run);
        sink.Stored.Select(s => s.RawText).Should().Equal(OruA, OruB);
    }

    [Fact]
    public async Task Hl7Session_Duplicate_AckedNotCounted()
    {
        var sink = new RecordingSink { ReportDuplicate = true };
        var run = NewSession(sink).RunAsync(_stream, "192.168.1.30", _cts.Token);

        _stream.Feed(Block(OruA));
        (await NextAckAsync()).Should().Contain("MSA|AA|17|");

        await FinishAsync(run);
        _state.Snapshot(DateTime.Now).MessagesToday.Should().Be(0);
    }

    [Fact]
    public async Task Hl7Session_OrderQuery_AckedNotStored()
    {
        var sink = new RecordingSink();
        var run = NewSession(sink).RunAsync(_stream, "192.168.1.30", _cts.Token);

        _stream.Feed(Block("MSH|^~\\&|BC-5380||||20261201||QRY^Q02|31|P|2.3.1\rQRD|20261201|R|D|1|||RD|2611300042|OTH"));
        (await NextAckAsync()).Should().Contain("MSA|AA|31|");

        await FinishAsync(run);
        sink.Stored.Should().BeEmpty();
        _logger.Messages(LogLevel.Warning).Should().Contain(m => m.Contains("QRY^Q02"));
    }
}
