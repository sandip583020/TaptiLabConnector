using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Astm;
using Tapti.LabConnector.Service.Hosting;
using Tapti.LabConnector.Service.Sessions;

namespace Tapti.LabConnector.Tests;

/// <summary>The host's own ASTM transfer (order reply) and how the session schedules it.</summary>
public sealed class AstmSenderTests : IDisposable
{
    internal static readonly string[] QueryRecords =
    {
        "H|\\^&|||XN-550^00-23^11001^^^^12345678||||||||E1394-97",
        "Q|1|2^1^            2611300042^B||||20261130101500",
        "L|1|N",
    };

    private static readonly string[] OrderRecords =
    {
        "H|\\^&|||TaptiLabConnector",
        "O|1|^^" + new string(' ', 12) + "2611300042^B||^^^^WBC\\^^^^RBC||20261130101500|||||N||||||||||||||Q",
        "L|1|N",
    };

    private readonly Guid _machineId = Guid.NewGuid();
    private readonly ListLogger _logger = new();
    private readonly DuplexTestStream _stream = new();
    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(30));

    public void Dispose() => _cts.Dispose();

    /// <summary>Answers each read with the next scripted chunk; null = timeout.</summary>
    private sealed class ScriptedLink(params byte[]?[] replies) : IAstmLink
    {
        private readonly Queue<byte[]?> _replies = new(replies);

        public List<byte[]> Written { get; } = new();

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            Written.Add(data.ToArray());
            return Task.CompletedTask;
        }

        public Task<byte[]?> ReadAsync(TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(_replies.Count > 0 ? _replies.Dequeue() : null);
    }

    private sealed class StubResponder(IReadOnlyList<string>? reply) : IHostQueryResponder
    {
        public List<AstmQuery> Queries { get; } = new();

        public Task<IReadOnlyList<string>?> RespondAsync(Guid machineId, string machineName, AstmQuery query, CancellationToken ct)
        {
            lock (Queries)
            {
                Queries.Add(query);
            }
            return Task.FromResult(reply);
        }
    }

    [Fact]
    public async Task Sender_SendsOrder_AllFramesAcked()
    {
        var frames = AstmFrameBuilder.Build(OrderRecords);
        var link = new ScriptedLink(Enumerable.Repeat<byte[]?>([AstmControl.ACK], frames.Count + 1).ToArray());

        var result = await AstmSender.SendAsync(link, OrderRecords, TimeProvider.System, CancellationToken.None);

        result.Outcome.Should().Be(AstmSendOutcome.Sent);
        link.Written.First().Should().Equal(AstmControl.ENQ);
        link.Written.Skip(1).Take(frames.Count).Should().BeEquivalentTo(frames, o => o.WithStrictOrdering());
        link.Written.Last().Should().Equal(AstmControl.EOT);
        link.Written.Should().HaveCount(frames.Count + 2);
    }

    [Fact]
    public async Task Sender_NakSixTimes_Aborts()
    {
        var naks = Enumerable.Repeat<byte[]?>([AstmControl.NAK], AstmSender.MaxNaksPerFrame);
        var link = new ScriptedLink(new byte[]?[] { [AstmControl.ACK] }.Concat(naks).ToArray());

        var result = await AstmSender.SendAsync(link, OrderRecords, TimeProvider.System, CancellationToken.None);

        result.Outcome.Should().Be(AstmSendOutcome.NakLimit);
        var firstFrame = AstmFrameBuilder.Build(OrderRecords)[0];
        link.Written.Count(w => w.SequenceEqual(firstFrame)).Should().Be(6, "the first frame is sent 6 times, then the transfer ends");
        link.Written.Last().Should().Equal(AstmControl.EOT);
    }

    [Fact]
    public async Task Sender_NoAck_TimesOutWithEot()
    {
        var link = new ScriptedLink(new byte[]?[] { null });

        var result = await AstmSender.SendAsync(link, OrderRecords, TimeProvider.System, CancellationToken.None);

        result.Outcome.Should().Be(AstmSendOutcome.Timeout);
        link.Written.Should().HaveCount(2);
        link.Written.Last().Should().Equal(AstmControl.EOT);
    }

    [Fact]
    public async Task Sender_EnqAnsweredWithEnq_YieldsAndReturnsAnalyzerBytes()
    {
        var link = new ScriptedLink([0x7F, AstmControl.ENQ, AstmControl.STX]);

        var result = await AstmSender.SendAsync(link, OrderRecords, TimeProvider.System, CancellationToken.None);

        result.Outcome.Should().Be(AstmSendOutcome.Contention);
        result.Unconsumed.Should().Equal(AstmControl.ENQ, AstmControl.STX);
        link.Written.Should().ContainSingle("nothing but our ENQ goes out; no EOT on contention").Which.Should().Equal(AstmControl.ENQ);
    }

    [Fact]
    public async Task Sender_PeerClosed_Closed()
    {
        var link = new ScriptedLink(new byte[]?[] { [] });

        var result = await AstmSender.SendAsync(link, OrderRecords, TimeProvider.System, CancellationToken.None);

        result.Outcome.Should().Be(AstmSendOutcome.Closed);
    }

    private AstmSession NewSession(IMessageSink sink, IHostQueryResponder? queries) =>
        new(_machineId, "XN-550", sink, new MachineRuntimeState(_machineId, "XN-550", "LAN port 5000"), null, _logger, TimeProvider.System, queries: queries);

    private async Task SendExpect(byte[] data, byte expected)
    {
        _stream.Feed(data);
        (await _stream.NextWrittenAsync()).Should().Be(expected);
    }

    private async Task SendMessageAsync(IReadOnlyList<string> records)
    {
        await SendExpect([AstmControl.ENQ], AstmControl.ACK);
        foreach (var frame in AstmFrameBuilder.Build(records))
        {
            await SendExpect(frame, AstmControl.ACK);
        }
        _stream.Feed(AstmControl.EOT);
    }

    /// <summary>Plays the analyzer receiving the host's transfer; the first byte expected is the host's ENQ.</summary>
    internal static async Task<string> ReceiveHostMessageAsync(Func<Task<byte>> nextWritten, Action<byte> feed)
    {
        var receiver = new AstmReceiver(TimeSpan.FromSeconds(30));
        string? raw = null;
        while (true)
        {
            var b = await nextWritten();
            var actions = new Queue<ReceiverAction>(receiver.OnBytes([b], DateTime.UtcNow));
            while (actions.TryDequeue(out var action))
            {
                switch (action)
                {
                    case ReceiverAction.SendByte send:
                        feed(send.Value);
                        break;
                    case ReceiverAction.MessageReady ready:
                        raw = ready.RawText;
                        foreach (var next in receiver.ConfirmStored())
                        {
                            actions.Enqueue(next);
                        }
                        break;
                }
            }
            if (b == AstmControl.EOT && raw is not null)
            {
                return raw;
            }
        }
    }

    private Task<string> ReceiveHostMessageAsync() => ReceiveHostMessageAsync(_stream.NextWrittenAsync, _stream.Feed);

    [Fact]
    public async Task QueryMessage_NotUploadedAsResult()
    {
        var sink = new RecordingSink();
        var responder = new StubResponder(OrderRecords);
        var run = NewSession(sink, responder).RunAsync(_stream, "192.168.1.20", _cts.Token);

        await SendMessageAsync(QueryRecords);
        var reply = await ReceiveHostMessageAsync();

        reply.Should().Be(string.Join("\r", OrderRecords));
        responder.Queries.Should().ContainSingle().Which.SampleId.Should().Be("2611300042");
        sink.Stored.Should().BeEmpty("a host query is answered, never uploaded as a result");

        _stream.CompleteInput();
        await run.WaitAsync(NetTestHelpers.Generous);
    }

    [Fact]
    public async Task Sender_Contention_HostYieldsThenSends()
    {
        var sink = new RecordingSink();
        var run = NewSession(sink, new StubResponder(OrderRecords)).RunAsync(_stream, "192.168.1.20", _cts.Token);

        await SendMessageAsync(QueryRecords);
        (await _stream.NextWrittenAsync()).Should().Be(AstmControl.ENQ, "the host opens its own transfer after the analyzer's EOT");
        var firstEnq = Stopwatch.StartNew();

        // The analyzer starts sending a result at the same moment: its ENQ answers ours. The host yields.
        await SendMessageAsync(AstmTestFrames.CbcRecords);
        await sink.FirstStored.Task.WaitAsync(NetTestHelpers.Generous);

        var reply = await ReceiveHostMessageAsync();
        firstEnq.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(900), "the host waits about a second before trying again");
        reply.Should().Be(string.Join("\r", OrderRecords));
        sink.Stored.Should().ContainSingle().Which.RawText.Should().Be(string.Join("\r", AstmTestFrames.CbcRecords));
        _logger.Messages(LogLevel.Information).Should().Contain(m => m.Contains("2611300042") && m.Contains("sent to XN-550"));

        _stream.CompleteInput();
        await run.WaitAsync(NetTestHelpers.Generous);
    }

    [Fact]
    public async Task Session_AnalyzerBusy_WaitsBusyDelayThenSends()
    {
        var sink = new RecordingSink();
        var session = new AstmSession(_machineId, "XN-550", sink, new MachineRuntimeState(_machineId, "XN-550", "LAN port 5000"), null, _logger,
            TimeProvider.System, queries: new StubResponder(OrderRecords))
        {
            BusyRetryDelay = TimeSpan.FromSeconds(2),
            ContentionRetryDelay = TimeSpan.FromMilliseconds(100),
        };
        var run = session.RunAsync(_stream, "192.168.1.20", _cts.Token);

        await SendMessageAsync(QueryRecords);
        (await _stream.NextWrittenAsync()).Should().Be(AstmControl.ENQ);
        var watch = Stopwatch.StartNew();
        _stream.Feed(AstmControl.NAK); // busy, not contention

        var reply = await ReceiveHostMessageAsync();

        watch.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(1.8), "a busy analyzer gets the busy delay, not the 1-second contention delay");
        reply.Should().Be(string.Join("\r", OrderRecords));
        _logger.Messages(LogLevel.Information).Should().Contain(m => m.Contains("is busy") && m.Contains("2611300042"));

        _stream.CompleteInput();
        await run.WaitAsync(NetTestHelpers.Generous);
    }

    [Fact]
    public async Task Session_AnalyzerBusyPastDeadline_GivesUpAndLogs()
    {
        var session = new AstmSession(_machineId, "XN-550", new RecordingSink(), new MachineRuntimeState(_machineId, "XN-550", "LAN port 5000"), null, _logger,
            TimeProvider.System, queries: new StubResponder(OrderRecords))
        {
            BusyRetryDelay = TimeSpan.FromSeconds(2),
            ReplyDeadline = TimeSpan.FromSeconds(1),
        };
        var run = session.RunAsync(_stream, "192.168.1.20", _cts.Token);

        await SendMessageAsync(QueryRecords);
        (await _stream.NextWrittenAsync()).Should().Be(AstmControl.ENQ);
        var written = _stream.WrittenCount;
        _stream.Feed(AstmControl.NAK);

        await NetTestHelpers.WaitUntilAsync(
            () => _logger.Messages(LogLevel.Warning).Any(m => m.Contains("given up") && m.Contains("2611300042")), "the reply was given up");
        await Task.Delay(2500);
        _stream.WrittenCount.Should().Be(written, "no second ENQ after the reply time");

        _stream.CompleteInput();
        await run.WaitAsync(NetTestHelpers.Generous);
    }

    [Fact]
    public async Task Session_ResponderReturnsNull_NothingSent()
    {
        var sink = new RecordingSink();
        var responder = new StubResponder(null);
        var run = NewSession(sink, responder).RunAsync(_stream, "192.168.1.20", _cts.Token);

        await SendMessageAsync(QueryRecords);
        await NetTestHelpers.WaitUntilAsync(() => responder.Queries.Count == 1, "the query reached the responder");
        await Task.Delay(300);

        _stream.CompleteInput();
        await run.WaitAsync(NetTestHelpers.Generous);
        _stream.WrittenCount.Should().Be(1 + AstmFrameBuilder.Build(QueryRecords).Count, "only the ACKs; no host transfer");
        sink.Stored.Should().BeEmpty();
    }

    [Fact]
    public async Task Session_WithoutResponder_QueryStoredLikeAnyMessage()
    {
        var sink = new RecordingSink();
        var run = NewSession(sink, queries: null).RunAsync(_stream, "192.168.1.20", _cts.Token);

        await SendMessageAsync(QueryRecords);
        await sink.FirstStored.Task.WaitAsync(NetTestHelpers.Generous);

        _stream.CompleteInput();
        await run.WaitAsync(NetTestHelpers.Generous);
        sink.Stored.Should().ContainSingle().Which.RawText.Should().Be(string.Join("\r", QueryRecords), "capture-only mode keeps every message");
    }
}
