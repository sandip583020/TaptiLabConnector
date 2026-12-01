using System.Text;
using Tapti.LabConnector.Core.Astm;
using static Tapti.LabConnector.Tests.AstmTestFrames;

namespace Tapti.LabConnector.Tests;

public class AstmReceiverTests
{
    private static readonly DateTime T0 = new(2026, 11, 30, 10, 0, 0);

    private static AstmReceiver NewReceiver() => new(TimeSpan.FromSeconds(30));

    private static AstmReceiver Started(out List<ReceiverAction> actions)
    {
        var r = NewReceiver();
        actions = r.OnBytes(Bytes(AstmControl.ENQ), T0).ToList();
        return r;
    }

    private static AstmReceiver Started() => Started(out _);

    private static byte[] SentBytes(IEnumerable<ReceiverAction> actions) =>
        actions.OfType<ReceiverAction.SendByte>().Select(s => s.Value).ToArray();

    private static ReceiverAction.SendByte Ack => new(AstmControl.ACK);

    private static ReceiverAction.SendByte Nak => new(AstmControl.NAK);

    [Fact]
    public void Receiver_FullCbcMessage_MessageReadyBeforeLastAck()
    {
        var r = Started(out var enqActions);
        enqActions.Should().Equal(Ack);
        r.State.Should().Be(ReceiverState.Receiving);

        for (var i = 0; i < CbcRecords.Length - 1; i++)
        {
            r.OnBytes(Frame((i + 1) % 8, CbcRecords[i] + "\r"), T0.AddSeconds(i + 1)).Should().Equal(Ack);
        }

        // The L frame: only MessageReady, no ACK until the session confirms the message is stored.
        var lastFrame = r.OnBytes(Frame(CbcRecords.Length % 8, CbcRecords[^1] + "\r"), T0.AddSeconds(8));
        lastFrame.Should().Equal(new ReceiverAction.MessageReady(string.Join("\r", CbcRecords)));
        r.IsAwaitingStore.Should().BeTrue();

        r.ConfirmStored().Should().Equal(Ack);
        r.IsAwaitingStore.Should().BeFalse();

        r.OnBytes(Bytes(AstmControl.EOT), T0.AddSeconds(10)).Should().BeEmpty();
        r.State.Should().Be(ReceiverState.Idle);
    }

    [Fact]
    public void Receiver_StoreFails_NakThenResentLFrame_MessageReadyAgain()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0).Should().Equal(Ack);
        var lFrame = Frame(2, "L|1|N\r");

        r.OnBytes(lFrame, T0).Should().Equal(new ReceiverAction.MessageReady("H|\\^&\rL|1|N"));
        r.RejectStored().Should().Equal(Nak);
        r.IsAwaitingStore.Should().BeFalse();

        // The analyzer resends the same L frame; nothing was committed, so the message comes again.
        r.OnBytes(lFrame, T0.AddSeconds(1)).Should().Equal(new ReceiverAction.MessageReady("H|\\^&\rL|1|N"));
        r.ConfirmStored().Should().Equal(Ack);
    }

    [Fact]
    public void Receiver_RetransmittedLFrameAfterConfirm_AckNoSecondMessage()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0);
        var lFrame = Frame(2, "L|1|N\r");
        r.OnBytes(lFrame, T0).Should().ContainSingle().Which.Should().BeOfType<ReceiverAction.MessageReady>();
        r.ConfirmStored().Should().Equal(Ack);

        // Our ACK was lost: the analyzer resends the L frame with the same number.
        r.OnBytes(lFrame, T0.AddSeconds(1)).Should().Equal(Ack);
    }

    [Fact]
    public void Receiver_ConfirmOrRejectWithNothingPending_Throws()
    {
        var r = Started();
        r.Invoking(x => x.ConfirmStored()).Should().Throw<InvalidOperationException>();
        r.Invoking(x => x.RejectStored()).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Receiver_BytesWhileAwaitingStore_ProcessedAfterConfirm()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0);
        r.OnBytes(Frame(2, "L|1|N\r"), T0).Should().ContainSingle();

        // The analyzer sends EOT before our ACK went out: buffered, not acted on yet.
        r.OnBytes(Bytes(AstmControl.EOT), T0.AddSeconds(1)).Should().BeEmpty();
        r.State.Should().Be(ReceiverState.Receiving);

        r.ConfirmStored().Should().Equal(Ack);
        r.State.Should().Be(ReceiverState.Idle);
    }

    [Fact]
    public void Receiver_NoTimeoutWhileAwaitingStore()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0);
        r.OnBytes(Frame(2, "L|1|N\r"), T0);

        r.OnTick(T0.AddMinutes(5)).Should().BeEmpty();
        r.IsAwaitingStore.Should().BeTrue();
        r.ConfirmStored().Should().Equal(Ack);
    }

    [Fact]
    public void Receiver_BadChecksum_Nak()
    {
        var r = Started();
        r.OnBytes(Frame(1, CbcRecords[0] + "\r", checksumOverride: "00"), T0).Should().Equal(Nak);

        // Same frame number resent correctly is still accepted (no state change on NAK).
        r.OnBytes(Frame(1, CbcRecords[0] + "\r"), T0).Should().Equal(Ack);
    }

    [Fact]
    public void Receiver_WrongFrameNumber_Nak()
    {
        var r = Started();
        r.OnBytes(Frame(2, CbcRecords[0] + "\r"), T0).Should().Equal(Nak);
        r.OnBytes(Frame(1, CbcRecords[0] + "\r"), T0).Should().Equal(Ack);
        r.OnBytes(Frame(3, CbcRecords[1] + "\r"), T0).Should().Equal(Nak);
        r.OnBytes(Frame(2, CbcRecords[1] + "\r"), T0).Should().Equal(Ack);
    }

    [Fact]
    public void Receiver_RetransmittedFrameSameNumber_AckedOnce()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0).Should().Equal(Ack);
        // ACK lost on the wire: the analyzer resends frame 1 with the same number.
        r.OnBytes(Frame(1, "H|\\^&\r"), T0).Should().Equal(Ack);
        r.OnBytes(Frame(2, "R|1|^^^^WBC^1|7.80\r"), T0).Should().Equal(Ack);

        r.OnBytes(Frame(3, "L|1|N\r"), T0)
            .Should().Equal(new ReceiverAction.MessageReady("H|\\^&\rR|1|^^^^WBC^1|7.80\rL|1|N"));
    }

    [Fact]
    public void Receiver_EtbFrames_JoinedIntoOneRecord()
    {
        var longRecord = "R|1|^^^^WBC^1|" + new string('9', 600) + "|10*3/uL";
        var withCr = longRecord + "\r";
        var chunks = Enumerable.Range(0, (withCr.Length + 239) / 240)
            .Select(i => withCr.Substring(i * 240, Math.Min(240, withCr.Length - i * 240)))
            .ToList();
        chunks.Should().HaveCountGreaterThan(2);

        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0).Should().Equal(Ack);
        var fn = 2;
        for (var i = 0; i < chunks.Count; i++)
        {
            r.OnBytes(Frame(fn % 8, chunks[i], last: i == chunks.Count - 1), T0).Should().Equal(Ack);
            fn++;
        }

        r.OnBytes(Frame(fn % 8, "L|1|N\r"), T0)
            .Should().Equal(new ReceiverAction.MessageReady("H|\\^&\r" + longRecord + "\rL|1|N"));
    }

    [Fact]
    public void Receiver_FrameNumberWrapsSevenToZero()
    {
        var r = Started();
        var records = new List<string> { "H|\\^&" };
        records.AddRange(Enumerable.Range(1, 8).Select(i => $"R|{i}|^^^^P{i}^1|{i}.0"));
        records.Add("L|1|N");

        for (var i = 0; i < records.Count - 1; i++)
        {
            r.OnBytes(Frame((i + 1) % 8, records[i] + "\r"), T0).Should().Equal(Ack);
        }

        r.OnBytes(Frame(records.Count % 8, records[^1] + "\r"), T0)
            .Should().Equal(new ReceiverAction.MessageReady(string.Join("\r", records)));
        r.ConfirmStored().Should().Equal(Ack);
    }

    [Fact]
    public void Receiver_MultipleRecordsInOneFrame_EachIsARecord()
    {
        var r = Started();

        r.OnBytes(Frame(1, "H|\\^&\rP|1\rR|1|^^^^WBC^1|7.80\rL|1|N\r"), T0)
            .Should().Equal(new ReceiverAction.MessageReady("H|\\^&\rP|1\rR|1|^^^^WBC^1|7.80\rL|1|N"));
        r.ConfirmStored().Should().Equal(Ack);
    }

    [Fact]
    public void Receiver_TwoMessagesInOneSession_TwoMessageReady()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0);
        r.OnBytes(Frame(2, "L|1|N\r"), T0).Should().Equal(new ReceiverAction.MessageReady("H|\\^&\rL|1|N"));
        r.ConfirmStored().Should().Equal(Ack);
        r.OnBytes(Frame(3, "H|\\^&\r"), T0).Should().Equal(Ack);
        r.OnBytes(Frame(4, "R|1|x\r"), T0).Should().Equal(Ack);
        r.OnBytes(Frame(5, "L|1|N\r"), T0).Should().Equal(new ReceiverAction.MessageReady("H|\\^&\rR|1|x\rL|1|N"));
        r.ConfirmStored().Should().Equal(Ack);
    }

    [Fact]
    public void Receiver_TwoMessagesInOneFrame_ConfirmedOneByOneThenAck()
    {
        var r = Started();

        r.OnBytes(Frame(1, "H|1\rL|1|N\rH|2\rL|1|N\r"), T0)
            .Should().Equal(new ReceiverAction.MessageReady("H|1\rL|1|N"));
        r.ConfirmStored().Should().Equal(new ReceiverAction.MessageReady("H|2\rL|1|N"));
        r.ConfirmStored().Should().Equal(Ack);
    }

    [Fact]
    public void Receiver_Timeout_Aborts()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0);

        r.OnTick(T0.AddSeconds(29)).Should().BeEmpty();
        r.State.Should().Be(ReceiverState.Receiving);

        r.OnTick(T0.AddSeconds(31)).Should().Equal(new ReceiverAction.Aborted("Timed out waiting for the next frame"));
        r.State.Should().Be(ReceiverState.Idle);

        // A fresh session starts cleanly; the partial message is gone.
        r.OnBytes(Bytes(AstmControl.ENQ), T0.AddSeconds(40)).Should().Equal(Ack);
        r.OnBytes(Frame(1, "H|\\^&\r"), T0.AddSeconds(41));
        r.OnBytes(Frame(2, "L|1|N\r"), T0.AddSeconds(42)).Should().Equal(new ReceiverAction.MessageReady("H|\\^&\rL|1|N"));
    }

    [Fact]
    public void Receiver_TimeoutMeasuredFromFrameStart_NotLastByte()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0);
        var frame = Frame(2, "R|1|x\r");

        r.OnBytes(frame.AsSpan(0, 3), T0.AddSeconds(10));       // frame starts
        r.OnBytes(frame.AsSpan(3, 2), T0.AddSeconds(35)).Should().BeEmpty(); // a trickle keeps no session alive

        r.OnTick(T0.AddSeconds(41)).Should().Equal(new ReceiverAction.Aborted("Timed out waiting for the next frame"));
    }

    [Fact]
    public void Receiver_EotWithoutL_MessageCompleted()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0);
        r.OnBytes(Frame(2, "R|1|^^^^WBC^1|7.80\r"), T0);

        r.OnBytes(Bytes(AstmControl.EOT), T0)
            .Should().Equal(new ReceiverAction.MessageCompleted("H|\\^&\rR|1|^^^^WBC^1|7.80"));
        r.IsAwaitingStore.Should().BeTrue();

        r.ConfirmStored().Should().BeEmpty("nothing is sent back after EOT");
        r.State.Should().Be(ReceiverState.Idle);
    }

    [Fact]
    public void Receiver_EotWithoutL_StoreFails_NextEotAbortsAndDrops()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0);
        r.OnBytes(Bytes(AstmControl.EOT), T0).Should().Equal(new ReceiverAction.MessageCompleted("H|\\^&"));

        r.RejectStored().Should().BeEmpty();

        // A rejected store makes the transfer incomplete: it is never offered for upload again.
        r.OnBytes(Bytes(AstmControl.EOT), T0.AddSeconds(1)).Should().Equal(new ReceiverAction.Aborted(AstmReceiver.IncompleteTransferReason));
        r.State.Should().Be(ReceiverState.Idle);
        r.IsAwaitingStore.Should().BeFalse();
    }

    [Fact]
    public void Receiver_NakdFrameThenEot_AbortedNotCompleted()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0).Should().Equal(Ack);
        r.OnBytes(Frame(2, "R|1|^^^^WBC^1|7.80\r", checksumOverride: "00"), T0).Should().Equal(Nak);

        // The analyzer gives up after the NAK: what arrived is a truncated message.
        r.OnBytes(Bytes(AstmControl.EOT), T0).Should().Equal(new ReceiverAction.Aborted(AstmReceiver.IncompleteTransferReason));
        r.State.Should().Be(ReceiverState.Idle);
        r.IsAwaitingStore.Should().BeFalse();
    }

    [Fact]
    public void Receiver_NakdFrameResentThenEotWithoutL_StillAborted()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0);
        r.OnBytes(Frame(2, "R|1|^^^^WBC^1|7.80\r", checksumOverride: "00"), T0).Should().Equal(Nak);
        r.OnBytes(Frame(2, "R|1|^^^^WBC^1|7.80\r"), T0).Should().Equal(Ack);

        r.OnBytes(Bytes(AstmControl.EOT), T0).Should().Equal(new ReceiverAction.Aborted(AstmReceiver.IncompleteTransferReason));
    }

    [Fact]
    public void Receiver_RejectedLStoreThenEot_AbortedNotCompleted()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0);
        r.OnBytes(Frame(2, "R|1|^^^^WBC^1|7.80\r"), T0);
        r.OnBytes(Frame(3, "L|1|N\r"), T0).Should().Equal(new ReceiverAction.MessageReady("H|\\^&\rR|1|^^^^WBC^1|7.80\rL|1|N"));
        r.RejectStored().Should().Equal(Nak);

        // The analyzer gives up instead of resending the L frame: H and R must not be uploaded as a message.
        r.OnBytes(Bytes(AstmControl.EOT), T0).Should().Equal(new ReceiverAction.Aborted(AstmReceiver.IncompleteTransferReason));
        r.State.Should().Be(ReceiverState.Idle);
    }

    [Fact]
    public void Receiver_NakInEarlierTransfer_DoesNotAffectNextTransfer()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r", checksumOverride: "00"), T0).Should().Equal(Nak);
        r.OnBytes(Bytes(AstmControl.EOT), T0).Should().BeEmpty("nothing was received, nothing to report");

        r.OnBytes(Bytes(AstmControl.ENQ), T0).Should().Equal(Ack);
        r.OnBytes(Frame(1, "H|\\^&\r"), T0).Should().Equal(Ack);
        r.OnBytes(Bytes(AstmControl.EOT), T0).Should().Equal(new ReceiverAction.MessageCompleted("H|\\^&"));
    }

    [Fact]
    public void Receiver_EotWithNoRecords_NothingEmitted()
    {
        var r = Started();
        r.OnBytes(Bytes(AstmControl.EOT), T0).Should().BeEmpty();
        r.State.Should().Be(ReceiverState.Idle);
    }

    [Fact]
    public void Receiver_EotWithUnfinishedEtbRecord_Aborted()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0);
        r.OnBytes(Frame(2, "R|1|^^^^WBC", last: false), T0).Should().Equal(Ack);

        var actions = r.OnBytes(Bytes(AstmControl.EOT), T0);

        actions.Should().ContainSingle().Which.Should().BeOfType<ReceiverAction.Aborted>();
        r.State.Should().Be(ReceiverState.Idle);
    }

    [Fact]
    public void Receiver_EotInsideFrame_DropsPartialFrameAndEnds()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0);
        var frame = Frame(2, "L|1|N\r");

        var actions = r.OnBytes(frame.AsSpan(0, 4).ToArray().Append(AstmControl.EOT).ToArray(), T0);

        actions.Should().Equal(new ReceiverAction.MessageCompleted("H|\\^&"));
    }

    [Fact]
    public void Receiver_EnqInsideFrame_RestartsSession()
    {
        var r = Started();
        var frame = Frame(1, "H|\\^&\r");

        var actions = r.OnBytes(frame.AsSpan(0, 4).ToArray().Append(AstmControl.ENQ).ToArray(), T0);

        actions.Should().Equal(Ack);
        r.OnBytes(Frame(1, "H|\\^&\r"), T0).Should().Equal(Ack);
    }

    [Fact]
    public void Receiver_EnqMidTransferWithRecords_Aborted()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0);

        r.OnBytes(Bytes(AstmControl.ENQ), T0)
            .Should().Equal(new ReceiverAction.Aborted("Analyzer restarted the transfer"), Ack);
        r.OnBytes(Frame(1, "H|\\^&\r"), T0).Should().Equal(Ack);
        r.OnBytes(Frame(2, "L|1|N\r"), T0).Should().Equal(new ReceiverAction.MessageReady("H|\\^&\rL|1|N"));
    }

    [Fact]
    public void Receiver_LfInsideText_NotFrameEnd()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0);

        r.OnBytes(Frame(2, "C|1||line1\nline2\rL|1|N\r"), T0)
            .Should().Equal(new ReceiverAction.MessageReady("H|\\^&\rC|1||line1\nline2\rL|1|N"));
    }

    [Fact]
    public void Receiver_FrameOverStandard247Bytes_WithGoodChecksum_Accepted()
    {
        var r = Started();
        var longFrame = Frame(1, "R|1|" + new string('x', 400) + "\r");
        longFrame.Length.Should().BeGreaterThan(AstmReceiver.StandardFrameBytes);

        r.OnBytes(longFrame, T0).Should().Equal(Ack);
        r.TakeLastRefusal().Should().BeNull();
    }

    [Fact]
    public void Receiver_FrameWithoutEndPastTheCap_NakWithReason()
    {
        var r = Started();
        var runaway = new byte[AstmReceiver.MaxFrameBytes + 10];
        Array.Fill(runaway, (byte)'x');
        runaway[0] = AstmControl.STX;
        runaway[1] = (byte)'1';

        r.OnBytes(runaway, T0).Should().Equal(Nak);
        r.TakeLastRefusal().Should().Be($"frame longer than {AstmReceiver.MaxFrameBytes} bytes without an end");
    }

    /// <summary>
    /// The first message from a real Sysmex XN-550 (2026-12-02, patient anonymised): its order record
    /// is one 319-byte frame. Version 1.0.1 refused that frame as over 247 bytes and the analyzer gave up.
    /// </summary>
    [Fact]
    public void Receiver_RealXn550Message_WithOversizedOrderFrame_MessageReady()
    {
        var records = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "samples", "xn550-cbc-full-order.astm"), Encoding.Latin1)
            .TrimEnd('\r').Split('\r');
        var r = Started();

        Frame(4, records[3] + "\r").Length.Should().Be(319);
        for (var i = 0; i < records.Length - 1; i++)
        {
            r.OnBytes(Frame((i + 1) % 8, records[i] + "\r"), T0).Should().Equal(Ack);
        }

        r.OnBytes(Frame(records.Length % 8, records[^1] + "\r"), T0)
            .Should().Equal(new ReceiverAction.MessageReady(string.Join("\r", records)));
    }

    [Fact]
    public void Receiver_BadChecksum_ReasonNamesBothChecksums()
    {
        var r = Started();
        r.OnBytes(Frame(1, "H|\\^&\r", checksumOverride: "00"), T0).Should().Equal(Nak);

        r.TakeLastRefusal().Should().MatchRegex(@"^checksum 00 received, [0-9A-F]{2} calculated \(\d+ bytes\)$");
        r.TakeLastRefusal().Should().BeNull("a reason is reported once");
    }

    [Fact]
    public void Receiver_WrongFrameNumber_ReasonNamesExpectedNumber()
    {
        var r = Started();
        r.OnBytes(Frame(3, "H|\\^&\r"), T0).Should().Equal(Nak);

        r.TakeLastRefusal().Should().Be("frame number 3, expected 1");
    }

    [Fact]
    public void Receiver_NoiseInIdle_Ignored()
    {
        var r = NewReceiver();
        r.OnBytes(Bytes(0x00, 0x41, AstmControl.ACK, AstmControl.EOT, AstmControl.LF), T0).Should().BeEmpty();
        r.OnBytes(Frame(1, "H|\\^&\r"), T0).Should().BeEmpty();
        r.State.Should().Be(ReceiverState.Idle);
        r.OnBytes(Bytes(AstmControl.ENQ), T0).Should().Equal(Ack);
    }

    [Fact]
    public void Receiver_FrameSplitAcrossReads_Accepted()
    {
        var r = Started();
        var frame = Frame(1, "H|\\^&\r");
        r.OnBytes(frame.AsSpan(0, 3), T0).Should().BeEmpty();
        r.OnBytes(frame.AsSpan(3), T0).Should().Equal(Ack);
    }

    [Fact]
    public void Receiver_DefaultMaxMessage_Is256KiB()
    {
        AstmReceiver.DefaultMaxMessageBytes.Should().Be(262_144);
    }

    [Fact]
    public void Receiver_Overflow_MeasuredInUtf8Bytes_NaksUntilEot_AbortedOnce()
    {
        var r = new AstmReceiver(TimeSpan.FromSeconds(30), maxMessageBytes: 50);
        r.OnBytes(Bytes(AstmControl.ENQ), T0);
        r.OnBytes(Frame(1, "H|\\^&\r"), T0).Should().Equal(Ack);

        // 30 'é' = 30 characters but 60 UTF-8 bytes: over a 50-byte limit.
        var actions = r.OnBytes(Frame(2, "R|1|" + new string('é', 30) + "\r"), T0);
        actions.Should().ContainSingle(a => a is ReceiverAction.Aborted);
        SentBytes(actions).Should().Equal(AstmControl.NAK);
        r.State.Should().Be(ReceiverState.Receiving);

        // Every further frame is refused, without a second Aborted.
        r.OnBytes(Frame(2, "R|1|x\r"), T0).Should().Equal(Nak);
        r.OnBytes(Frame(3, "L|1|N\r"), T0).Should().Equal(Nak);

        r.OnBytes(Bytes(AstmControl.EOT), T0).Should().BeEmpty();
        r.State.Should().Be(ReceiverState.Idle);

        // Next session works normally.
        r.OnBytes(Bytes(AstmControl.ENQ), T0).Should().Equal(Ack);
        r.OnBytes(Frame(1, "H|\\^&\r"), T0).Should().Equal(Ack);
    }

    [Fact]
    public void Receiver_NonAstmTextWhileIdle_DetectedOnceAndNothingSent()
    {
        var r = NewReceiver();
        // Sysmex "XN-L series Sysmex Standard": STX-framed text, never an ENQ.
        var text = Encoding.ASCII.GetBytes("D1U" + new string('7', 80));

        r.OnBytes(new[] { AstmControl.STX }.Concat(text).Append(AstmControl.ETX).ToArray(), T0).Should().BeEmpty();

        r.State.Should().Be(ReceiverState.Idle);
        r.TakeNonAstmDetected().Should().BeTrue();
        r.TakeNonAstmDetected().Should().BeFalse("reported once per connection");
        r.OnBytes(text, T0).Should().BeEmpty();
        r.TakeNonAstmDetected().Should().BeFalse("still once per connection");
    }

    [Fact]
    public void Receiver_ShortNoiseOrNormalAstm_NotReportedAsNonAstm()
    {
        var r = NewReceiver();
        r.OnBytes(Encoding.ASCII.GetBytes(new string('x', AstmReceiver.NonAstmThresholdBytes - 1)), T0).Should().BeEmpty();
        r.OnBytes(Bytes(AstmControl.ENQ), T0).Should().Equal(Ack); // an ENQ starts the count over
        r.OnBytes(Frame(1, "H|x", last: false), T0).Should().Equal(Ack);
        r.OnBytes(Bytes(AstmControl.EOT), T0);
        r.OnBytes(Encoding.ASCII.GetBytes(new string('x', AstmReceiver.NonAstmThresholdBytes - 1)), T0).Should().BeEmpty();

        r.TakeNonAstmDetected().Should().BeFalse();
    }
}
