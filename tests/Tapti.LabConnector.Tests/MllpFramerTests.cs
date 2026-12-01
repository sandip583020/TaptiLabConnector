using System.Text;
using Tapti.LabConnector.Core.Hl7;

namespace Tapti.LabConnector.Tests;

public class MllpFramerTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0);

    internal const string OruA =
        "MSH|^~\\&|BC-5380|Mindray|||20261201101530||ORU^R01|17|P|2.3.1||||||UNICODE\r" +
        "PID|1||^^^^MR||^RAMESH PATEL\r" +
        "OBR|1||2611300042\r" +
        "OBX|1|NM|6690-2^WBC^LN||9.55|10*9/L|4.00-10.00|N|||F";

    internal const string OruB =
        "MSH|^~\\&|BC-5380|Mindray|||20261201101640||ORU^R01|18|P|2.3.1\r" +
        "OBR|1||2611300043\r" +
        "OBX|1|NM|6690-2^WBC^LN||6.10|10*9/L|4.00-10.00|N|||F";

    private static MllpFramer NewFramer(int max = MllpFramer.DefaultMaxMessageBytes) => new(TimeSpan.FromSeconds(30), max);

    internal static byte[] Block(string text) => MllpFramer.Frame(text + "\r", Encoding.UTF8);

    /// <summary>The ACK text inside one SendBytes block.</summary>
    internal static string AckText(MllpAction action)
    {
        var data = action.Should().BeOfType<MllpAction.SendBytes>().Subject.Data;
        data[0].Should().Be(MllpFramer.VT);
        data[^2].Should().Be(MllpFramer.FS);
        data[^1].Should().Be(MllpFramer.CR);
        return Encoding.UTF8.GetString(data, 1, data.Length - 3);
    }

    [Fact]
    public void Mllp_FullBlock_MessageReadyOnly_AckAfterConfirm()
    {
        var f = NewFramer();

        var actions = f.OnBytes(Block(OruA), T0);

        var ready = actions.Should().ContainSingle().Which.Should().BeOfType<MllpAction.MessageReady>().Subject;
        ready.RawText.Should().Be(OruA, "segments joined by CR, trailing CR removed");
        ready.Header.ControlId.Should().Be("17");
        ready.Header.IsKnownNonResult.Should().BeFalse();
        f.IsAwaitingStore.Should().BeTrue();

        var ack = AckText(f.ConfirmStored(T0).Should().ContainSingle().Subject);
        ack.Should().StartWith("MSH|^~\\&|TaptiLabConnector||BC-5380|Mindray|20261201100000||ACK^R01|1|P|2.3.1\r");
        ack.Should().EndWith("MSA|AA|17|Message accepted|||0\r");
        f.IsAwaitingStore.Should().BeFalse();
    }

    [Fact]
    public void Mllp_SplitAndCoalescedFrames()
    {
        var f = NewFramer();
        var a = Block(OruA);
        var b = Block(OruB);

        // Block A arrives in three reads; nothing happens before its FS CR.
        f.OnBytes(a.AsSpan(0, 10), T0).Should().BeEmpty();
        f.OnBytes(a.AsSpan(10, a.Length - 12), T0).Should().BeEmpty();
        var first = f.OnBytes(a.AsSpan(a.Length - 2).ToArray().Concat(b).ToArray(), T0);

        // The tail of A and all of B came in one read: A is offered alone, B waits for A's ACK.
        first.Should().ContainSingle().Which.Should().BeOfType<MllpAction.MessageReady>().Which.RawText.Should().Be(OruA);

        var afterA = f.ConfirmStored(T0);
        afterA.Should().HaveCount(2);
        AckText(afterA[0]).Should().Contain("MSA|AA|17|");
        afterA[1].Should().BeOfType<MllpAction.MessageReady>().Which.RawText.Should().Be(OruB);

        var afterB = f.ConfirmStored(T0);
        AckText(afterB.Should().ContainSingle().Subject).Should().Contain("MSA|AA|18|");
        f.IsAwaitingStore.Should().BeFalse();
    }

    [Fact]
    public void Mllp_StoreRejected_NoAck_BufferedBytesDropped_ResentBlockOfferedAgain()
    {
        var f = NewFramer();
        f.OnBytes(Block(OruA), T0);
        f.OnBytes(Block(OruB), T0).Should().BeEmpty("B waits while A is being stored");

        f.RejectStored().Should().BeEmpty("nothing is acknowledged; the session closes the connection");
        f.IsAwaitingStore.Should().BeFalse();

        // After the analyzer reconnects it resends A; B (dropped with the old connection) comes again after it.
        f.OnBytes(Block(OruA), T0).Should().ContainSingle().Which.Should().BeOfType<MllpAction.MessageReady>().Which.RawText.Should().Be(OruA);
    }

    [Fact]
    public void Mllp_PendingBufferOverflow_ReportedAsDiscarded()
    {
        var f = NewFramer();
        f.OnBytes(Block(OruA), T0);

        f.OnBytes(new byte[600 * 1024], T0).Should().BeEmpty();
        f.OnBytes(new byte[600 * 1024], T0).Should().Equal(new MllpAction.Discarded(MllpFramer.PendingOverflowReason));
    }

    [Fact]
    public void Mllp_NoiseBetweenBlocks_Ignored_FsWithoutCr_Tolerated()
    {
        var f = NewFramer();
        var noFinalCr = Block(OruA)[..^1];

        var actions = f.OnBytes(new byte[] { 0x0D, 0x0A, 0x41 }.Concat(noFinalCr).ToArray(), T0);

        actions.Should().ContainSingle().Which.Should().BeOfType<MllpAction.MessageReady>();
        f.ConfirmStored(T0);
        f.OnBytes(Block(OruB), T0).Should().ContainSingle().Which.Should().BeOfType<MllpAction.MessageReady>().Which.RawText.Should().Be(OruB);
    }

    [Fact]
    public void Mllp_VtInsideBlock_RestartsBlock()
    {
        var f = NewFramer();
        var a = Block(OruA);

        var actions = f.OnBytes(a.AsSpan(0, 20).ToArray().Concat(Block(OruB)).ToArray(), T0);

        actions.Should().HaveCount(2);
        actions[0].Should().Be(new MllpAction.Discarded(MllpFramer.RestartedReason));
        actions[1].Should().BeOfType<MllpAction.MessageReady>().Which.RawText.Should().Be(OruB);
    }

    [Fact]
    public void Mllp_IdleMidBlock_Discarded_IdleBetweenBlocks_Nothing()
    {
        var f = NewFramer();
        f.OnTick(T0.AddMinutes(5)).Should().BeEmpty();

        f.OnBytes(Block(OruA).AsSpan(0, 30), T0);
        f.OnTick(T0.AddSeconds(29)).Should().BeEmpty();
        f.OnTick(T0.AddSeconds(30)).Should().Equal(new MllpAction.Discarded(MllpFramer.IdleReason));
        f.IsReceiving.Should().BeFalse();
    }

    [Fact]
    public void Mllp_LargeImageSegments_Removed_MessageKept()
    {
        var f = NewFramer();
        // Two Mindray-style histogram images of 300 KB each: far above the 256 KiB limit with them, small without.
        var image = new string('Q', 300_000);
        var withImages = OruA + "\r" +
                         $"OBX|2|ED|15000^WBC Histogram. BMP^99MRC||^Image^BMP^Base64^{image}||||||F\r" +
                         "OBX|3|NM|718-7^HGB^LN||13.8|g/dL|12.0-16.0|N|||F\r" +
                         $"OBX|4|ed|15100^RBC Histogram. BMP^99MRC||^Image^BMP^Base64^{image}||||||F";

        var ready = f.OnBytes(Block(withImages), T0).Should().ContainSingle().Which.Should().BeOfType<MllpAction.MessageReady>().Subject;

        ready.RawText.Should().Be(OruA + "\rOBX|3|NM|718-7^HGB^LN||13.8|g/dL|12.0-16.0|N|||F");
        AckText(f.ConfirmStored(T0).Single()).Should().Contain("MSA|AA|17|");
    }

    [Fact]
    public void Mllp_TooLargeWithoutImages_DiscardedUnacknowledged_CountedAsLost()
    {
        var f = NewFramer(max: 200);
        var big = OruA + "\r" + string.Join("\r", Enumerable.Range(1, 20).Select(i => $"OBX|{i}|NM|^X{i}||1"));

        var actions = f.OnBytes(Block(big), T0);

        actions.Should().Equal(new MllpAction.Discarded(MllpFramer.TooLargeReason(200), MessageLost: true));
        f.IsAwaitingStore.Should().BeFalse();
        f.OnBytes(Block(OruB), T0).Should().ContainSingle().Which.Should().BeOfType<MllpAction.MessageReady>();
    }

    [Fact]
    public void Mllp_NotHl7_DiscardedWithoutReply()
    {
        var f = NewFramer();

        f.OnBytes(Block("H|\\^&|||XN-550\rL|1|N"), T0).Should().Equal(new MllpAction.Discarded(MllpFramer.NotHl7Reason));
    }

    [Fact]
    public void Mllp_Latin1Bytes_DecodedOneToOne_AckInSameEncoding()
    {
        var f = NewFramer();
        // "Sé" as one ISO-8859-1 byte (0xE9) is not valid UTF-8.
        var text = "MSH|^~\\&|BS-480||||1||ORU^R01|5|P|2.3.1\rOBR|1|Sé" + "1";
        var block = MllpFramer.Frame(text, Encoding.Latin1);

        var ready = f.OnBytes(block, T0).Single().Should().BeOfType<MllpAction.MessageReady>().Subject;

        ready.RawText.Should().Be(text);
        var ack = f.ConfirmStored(T0).Single().Should().BeOfType<MllpAction.SendBytes>().Subject.Data;
        Encoding.Latin1.GetString(ack).Should().Contain("MSA|AA|5|");
    }

    [Fact]
    public void Mllp_CrLfSegments_NormalisedToCr()
    {
        var f = NewFramer();

        var ready = f.OnBytes(Block(OruB.Replace("\r", "\r\n")), T0).Single().Should().BeOfType<MllpAction.MessageReady>().Subject;

        ready.RawText.Should().Be(OruB);
    }

    [Fact]
    public void Header_OrderQuery_IsNotAResult()
    {
        var header = Hl7Header.TryParse("MSH|^~\\&|BC-5380||||1||QRY^Q02|9|P|2.3.1\rQRD|1")!;

        header.IsKnownNonResult.Should().BeTrue();
        header.MessageTypeText.Should().Be("QRY^Q02");
        Hl7Header.TryParse("MSH|^~\\&|BC-5380||||1||ACK^R01|9")!.IsKnownNonResult.Should().BeTrue();
        Hl7Header.TryParse("MSH|^~\\&|BC-5380||||1||ORU^R01|9")!.IsKnownNonResult.Should().BeFalse();
        Hl7Header.TryParse("MSH|^~\\&|BS-480")!.IsKnownNonResult.Should().BeFalse("a message without a type is stored");
        Hl7Header.TryParse("MSH|^~\\&|X||||1||OUL^R22|9")!.IsKnownNonResult.Should().BeFalse("an unexpected type is stored, HMS decides");
        Hl7Header.TryParse("PID|1").Should().BeNull();
        Hl7Header.TryParse("MSH|^^\\&|A").Should().BeNull();
    }

    [Fact]
    public void Ack_CustomDelimiters_EchoedAndDefaultsFilled()
    {
        var header = Hl7Header.TryParse("MSH#!@$%#ANALYZER#LAB#####ORU!R01#77")!;

        var ack = Hl7Ack.Build(header, "3", T0);

        ack.Should().Be("MSH#!@$%#TaptiLabConnector##ANALYZER#LAB#20261201100000##ACK!R01#3#P#2.3.1\rMSA#AA#77#Message accepted###0\r");
    }
}
