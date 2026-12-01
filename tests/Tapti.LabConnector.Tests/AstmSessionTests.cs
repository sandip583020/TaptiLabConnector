using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Astm;
using Tapti.LabConnector.Service.Hosting;
using Tapti.LabConnector.Service.Sessions;

namespace Tapti.LabConnector.Tests;

public sealed class AstmSessionTests : IDisposable
{
    private static readonly string ExpectedRaw = string.Join("\r", AstmTestFrames.CbcRecords);
    private readonly Guid _machineId = Guid.NewGuid();
    private readonly MachineRuntimeState _state;
    private readonly ListLogger _logger = new();
    private readonly DuplexTestStream _stream = new();
    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(30));
    private readonly IReadOnlyList<byte[]> _frames = AstmFrameBuilder.Build(AstmTestFrames.CbcRecords);

    public AstmSessionTests()
    {
        _state = new MachineRuntimeState(_machineId, "XN-550", "LAN port 5000");
    }

    public void Dispose() => _cts.Dispose();

    private AstmSession NewSession(IMessageSink sink, MessageTrace? trace = null, TimeProvider? time = null, bool connectedOnFirstByte = false) =>
        new(_machineId, "XN-550", sink, _state, trace, _logger, time ?? TimeProvider.System, connectedOnFirstByte);

    private async Task SendExpect(byte[] data, byte expected)
    {
        _stream.Feed(data);
        (await _stream.NextWrittenAsync()).Should().Be(expected);
    }

    private async Task FinishAsync(Task run)
    {
        _stream.Feed(AstmControl.EOT);
        _stream.CompleteInput();
        await run.WaitAsync(NetTestHelpers.Generous);
    }

    [Fact]
    public async Task Session_FullMessage_StoredOnce_AllAcksSent()
    {
        var sink = new RecordingSink();
        var run = NewSession(sink).RunAsync(_stream, "192.168.1.20", _cts.Token);

        await SendExpect([AstmControl.ENQ], AstmControl.ACK);
        foreach (var frame in _frames)
        {
            await SendExpect(frame, AstmControl.ACK);
        }
        _state.Snapshot(DateTime.Now).IsConnected.Should().BeTrue();
        _state.Snapshot(DateTime.Now).PeerIP.Should().Be("192.168.1.20");

        await FinishAsync(run);

        _stream.WrittenCount.Should().Be(1 + _frames.Count, "one ACK for ENQ and one per frame, nothing else");
        sink.Stored.Should().ContainSingle();
        sink.Stored.Single().MachineId.Should().Be(_machineId);
        sink.Stored.Single().RawText.Should().Be(ExpectedRaw);
        var status = _state.Snapshot(DateTime.Now);
        status.MessagesToday.Should().Be(1);
        status.LastMessageAt.Should().NotBeNull();
        status.IsConnected.Should().BeFalse("the analyzer closed the connection");
    }

    [Fact]
    public async Task Session_LastFrameAckSentOnlyAfterEnqueue()
    {
        var sink = new BlockingSink();
        var run = NewSession(sink).RunAsync(_stream, "192.168.1.20", _cts.Token);

        await SendExpect([AstmControl.ENQ], AstmControl.ACK);
        for (var i = 0; i < _frames.Count - 1; i++)
        {
            await SendExpect(_frames[i], AstmControl.ACK);
        }

        _stream.Feed(_frames[^1]);
        await sink.Entered.Task.WaitAsync(NetTestHelpers.Generous);
        _stream.WrittenCount.Should().Be(_frames.Count, "the ACK of the L frame must wait until the message is stored");

        sink.Release.SetResult();
        (await _stream.NextWrittenAsync()).Should().Be(AstmControl.ACK);
        sink.Stored.Should().ContainSingle().Which.Should().Be(ExpectedRaw);

        await FinishAsync(run);
    }

    [Fact]
    public async Task Session_SinkThrows_NakSent()
    {
        var sink = new FlakySink(failures: 1);
        var run = NewSession(sink).RunAsync(_stream, "192.168.1.20", _cts.Token);

        await SendExpect([AstmControl.ENQ], AstmControl.ACK);
        for (var i = 0; i < _frames.Count - 1; i++)
        {
            await SendExpect(_frames[i], AstmControl.ACK);
        }

        await SendExpect(_frames[^1], AstmControl.NAK);
        _logger.Messages(LogLevel.Error).Should().Contain(m => m.Contains("XN-550") && m.Contains("disk full"));

        // The analyzer resends the L frame after the NAK: this time the store works.
        await SendExpect(_frames[^1], AstmControl.ACK);
        await FinishAsync(run);

        sink.Calls.Should().Be(2);
        sink.Stored.Should().ContainSingle().Which.Should().Be(ExpectedRaw);
    }

    [Fact]
    public async Task Session_StoreFails_NakThenResendStoredOnce()
    {
        var sink = new FlakySink(failures: 2);
        var run = NewSession(sink).RunAsync(_stream, "192.168.1.20", _cts.Token);

        await SendExpect([AstmControl.ENQ], AstmControl.ACK);
        for (var i = 0; i < _frames.Count - 1; i++)
        {
            await SendExpect(_frames[i], AstmControl.ACK);
        }
        await SendExpect(_frames[^1], AstmControl.NAK);
        await SendExpect(_frames[^1], AstmControl.NAK);
        await SendExpect(_frames[^1], AstmControl.ACK);
        await FinishAsync(run);

        sink.Calls.Should().Be(3);
        sink.Stored.Should().ContainSingle().Which.Should().Be(ExpectedRaw);
        _stream.WrittenCount.Should().Be(1 + _frames.Count + 2, "ENQ ACK, one ACK per frame, two NAKs");
        _state.Snapshot(DateTime.Now).MessagesToday.Should().Be(1);
    }

    [Fact]
    public async Task Session_TwoMessagesOneFrame_BothStored()
    {
        const string first = "H|\\^&\rP|1\rO|1||^^S1^B\rR|1|^^^^WBC^1|7.80\rL|1|N";
        const string second = "H|\\^&\rP|1\rO|1||^^S2^B\rR|1|^^^^WBC^1|6.10\rL|1|N";
        var sink = new RecordingSink();
        var run = NewSession(sink).RunAsync(_stream, "192.168.1.20", _cts.Token);

        await SendExpect([AstmControl.ENQ], AstmControl.ACK);
        await SendExpect(AstmTestFrames.Frame(1, first + "\r" + second + "\r"), AstmControl.ACK);
        await FinishAsync(run);

        sink.Stored.Select(s => s.RawText).Should().Equal(first, second);
        _stream.WrittenCount.Should().Be(2, "one ACK for ENQ and one for the frame, written after both stores");
        _state.Snapshot(DateTime.Now).MessagesToday.Should().Be(2);
    }

    [Fact]
    public async Task Session_SinkKeepsFailing_AnalyzerGivesUp_NothingStoredAndErrorLogged()
    {
        var sink = new FlakySink(failures: int.MaxValue);
        var run = NewSession(sink).RunAsync(_stream, "192.168.1.20", _cts.Token);

        await SendExpect([AstmControl.ENQ], AstmControl.ACK);
        for (var i = 0; i < _frames.Count - 1; i++)
        {
            await SendExpect(_frames[i], AstmControl.ACK);
        }
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await SendExpect(_frames[^1], AstmControl.NAK);
        }

        await FinishAsync(run);

        sink.Stored.Should().BeEmpty();
        _logger.Messages(LogLevel.Error).Should().Contain(m => m.Contains("XN-550") && m.Contains("not stored"));
        _logger.Messages(LogLevel.Warning).Should().Contain(m => m.Contains("XN-550") && m.Contains(AstmReceiver.IncompleteTransferReason),
            "the analyzer gave up after our NAKs: the truncated transfer is dropped, never stored as a message");
        _state.Snapshot(DateTime.Now).MessagesToday.Should().Be(0);
    }

    [Fact]
    public async Task Session_TraceEnabled_WritesMaskedTrace()
    {
        using var temp = new TempRoot();
        var trace = new MessageTrace(temp.Paths, enabled: true);
        var sink = new RecordingSink();
        var run = NewSession(sink, trace).RunAsync(_stream, "192.168.1.20", _cts.Token);

        await SendExpect([AstmControl.ENQ], AstmControl.ACK);
        foreach (var frame in _frames)
        {
            await SendExpect(frame, AstmControl.ACK);
        }
        await FinishAsync(run);

        var files = Directory.GetFiles(temp.Paths.TraceDirectory);
        files.Should().ContainSingle();
        var text = File.ReadAllText(files[0]);
        text.Should().Contain("XN-550").And.Contain("2611300042");
        text.Should().NotContain("Jim").And.NotContain("Brown").And.NotContain("WEST");
    }

    [Fact]
    public async Task Session_StoreHangsPastTimeout_NakSent()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.Now);
        var sink = new BlockingSink { IgnoreCancellation = true };
        var run = NewSession(sink, time: time).RunAsync(_stream, "192.168.1.20", _cts.Token);

        await SendExpect([AstmControl.ENQ], AstmControl.ACK);
        for (var i = 0; i < _frames.Count - 1; i++)
        {
            await SendExpect(_frames[i], AstmControl.ACK);
        }
        _stream.Feed(_frames[^1]);
        await sink.Entered.Task.WaitAsync(NetTestHelpers.Generous);
        _stream.WrittenCount.Should().Be(_frames.Count);

        time.Advance(AstmSession.StoreTimeout);

        (await _stream.NextWrittenAsync()).Should().Be(AstmControl.NAK, "a store that ignores cancellation still cannot hold the ACK past the timeout");
        _logger.Messages(LogLevel.Error).Should().Contain(m => m.Contains("XN-550") && m.Contains("within"));
        sink.Release.SetResult();
        await FinishAsync(run);
    }

    [Fact]
    public async Task Session_DuplicateStore_AckedButNotCountedOrTraced()
    {
        using var temp = new TempRoot();
        var sink = new RecordingSink { ReportDuplicate = true };
        var run = NewSession(sink, new MessageTrace(temp.Paths, enabled: true)).RunAsync(_stream, "192.168.1.20", _cts.Token);

        await SendExpect([AstmControl.ENQ], AstmControl.ACK);
        foreach (var frame in _frames)
        {
            await SendExpect(frame, AstmControl.ACK);
        }
        await FinishAsync(run);

        _state.Snapshot(DateTime.Now).MessagesToday.Should().Be(0, "the analyzer resent a message that was already stored");
        Directory.GetFiles(temp.Paths.TraceDirectory).Should().BeEmpty();
        _logger.Messages(LogLevel.Information).Should().Contain(m => m.Contains("already received"));
    }

    [Fact]
    public async Task Session_SerialLink_ConnectedOnlyAfterFirstByteFromAnalyzer()
    {
        var sink = new RecordingSink();
        var run = NewSession(sink, connectedOnFirstByte: true).RunAsync(_stream, "COM3", _cts.Token);
        await NetTestHelpers.WaitUntilAsync(() => _state.Snapshot(DateTime.Now).IsLinkOpen, "the port is open");

        var waiting = _state.Snapshot(DateTime.Now);
        waiting.IsConnected.Should().BeFalse("an open COM port says nothing about the analyzer");
        waiting.IsLinkOpen.Should().BeTrue();

        await SendExpect([AstmControl.ENQ], AstmControl.ACK);
        _state.Snapshot(DateTime.Now).IsConnected.Should().BeTrue();

        await FinishAsync(run);
        _state.Snapshot(DateTime.Now).IsLinkOpen.Should().BeFalse();
    }

    [Fact]
    public async Task Session_NonAstmData_OneWarningWithoutTheBytes_ProblemOnState()
    {
        var sink = new RecordingSink();
        var run = NewSession(sink).RunAsync(_stream, "192.168.1.20", _cts.Token);
        var text = System.Text.Encoding.ASCII.GetBytes("D1U" + new string('7', 120) + "PATIENTNAME");

        _stream.Feed(text);
        await NetTestHelpers.WaitUntilAsync(() => _state.Snapshot(DateTime.Now).LastProblem is not null, "the problem is recorded");
        _stream.Feed(text);
        await SendExpect([AstmControl.ENQ], AstmControl.ACK); // the line still works for real ASTM afterwards
        await FinishAsync(run);

        var expected = string.Format(System.Globalization.CultureInfo.InvariantCulture, AstmSession.NonAstmProblemFormat, "XN-550");
        _state.Snapshot(DateTime.Now).LastProblem.Should().Be(expected);
        _logger.Messages(LogLevel.Warning).Where(m => m.Contains("not ASTM")).Should().ContainSingle().Which.Should().Be(expected);
        _logger.Entries.Should().NotContain(e => e.Message.Contains("PATIENTNAME"), "received bytes may hold patient data");
        sink.Stored.Should().BeEmpty();
    }

    [Fact]
    public async Task Session_LanLink_ConnectedImmediately()
    {
        var run = NewSession(new RecordingSink()).RunAsync(_stream, "192.168.1.20", _cts.Token);
        await NetTestHelpers.WaitUntilAsync(() => _state.Snapshot(DateTime.Now).IsConnected, "the TCP connection counts as connected");
        await FinishAsync(run);
    }
}
