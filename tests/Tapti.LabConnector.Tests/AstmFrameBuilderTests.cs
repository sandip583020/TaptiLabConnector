using System.Text;
using Tapti.LabConnector.Core.Astm;

namespace Tapti.LabConnector.Tests;

public class AstmFrameBuilderTests
{
    private static string Text(byte[] frame) => Encoding.ASCII.GetString(frame, 2, frame.Length - 7);

    private static void AssertWellFormed(byte[] frame, int expectedFn, byte expectedTerminator)
    {
        frame[0].Should().Be(AstmControl.STX);
        frame[1].Should().Be((byte)('0' + expectedFn));
        frame[^5].Should().Be(expectedTerminator);
        frame[^2].Should().Be(AstmControl.CR);
        frame[^1].Should().Be(AstmControl.LF);
        var checksum = Encoding.ASCII.GetString(frame, frame.Length - 4, 2);
        checksum.Should().Be(AstmChecksum.Compute(frame.AsSpan(1, frame.Length - 5)));
    }

    [Fact]
    public void Build_ShortRecords_OneFramePerRecord_EtxAndValidChecksum()
    {
        var frames = AstmFrameBuilder.Build(new[] { "H|\\^&", "L|1|N" });

        frames.Should().HaveCount(2);
        AssertWellFormed(frames[0], 1, AstmControl.ETX);
        AssertWellFormed(frames[1], 2, AstmControl.ETX);
        Text(frames[0]).Should().Be("H|\\^&\r");
        Text(frames[1]).Should().Be("L|1|N\r");
    }

    [Fact]
    public void Build_LongRecord_SplitsAt240WithEtb()
    {
        var record = "R|1|" + new string('7', 500);
        var frames = AstmFrameBuilder.Build(new[] { record });

        frames.Should().HaveCount(3);
        AssertWellFormed(frames[0], 1, AstmControl.ETB);
        AssertWellFormed(frames[1], 2, AstmControl.ETB);
        AssertWellFormed(frames[2], 3, AstmControl.ETX);
        Text(frames[0]).Length.Should().Be(240);
        Text(frames[1]).Length.Should().Be(240);
        string.Concat(frames.Select(Text)).Should().Be(record + "\r");
    }

    [Fact]
    public void Build_FrameNumbersContinueAcrossRecords()
    {
        var records = Enumerable.Range(0, 10).Select(i => $"R|{i}|x").ToList();
        var frames = AstmFrameBuilder.Build(records);

        frames.Select(f => f[1] - '0').Should().Equal(1, 2, 3, 4, 5, 6, 7, 0, 1, 2);
    }

    [Fact]
    public void Build_ThenReceive_RoundTripsRawText()
    {
        var records = new List<string>(AstmTestFrames.CbcRecords);
        records.Insert(3, "R|9|^^^^LONG^1|" + new string('5', 700));
        var receiver = new AstmReceiver(TimeSpan.FromSeconds(30));
        var now = new DateTime(2026, 11, 30, 10, 0, 0);

        var actions = new List<ReceiverAction>(receiver.OnBytes(new[] { AstmControl.ENQ }, now));
        foreach (var frame in AstmFrameBuilder.Build(records, 240))
        {
            var frameActions = receiver.OnBytes(frame, now);
            actions.AddRange(frameActions);
            if (frameActions.Any(a => a is ReceiverAction.MessageReady))
            {
                actions.AddRange(receiver.ConfirmStored());
            }
        }

        actions.OfType<ReceiverAction.SendByte>().Should().OnlyContain(s => s.Value == AstmControl.ACK);
        actions.OfType<ReceiverAction.MessageReady>().Should().ContainSingle()
            .Which.RawText.Should().Be(string.Join("\r", records));
    }
}
