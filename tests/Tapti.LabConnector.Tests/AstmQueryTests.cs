using Tapti.LabConnector.Core.Astm;

namespace Tapti.LabConnector.Tests;

/// <summary>Sysmex XN-L host query (Q record) parsing and the host's order reply (H, O, L).</summary>
public sealed class AstmQueryTests
{
    // Sysmex XN-L interface spec example: rack 2, position 1, id right-aligned in 22 characters, attribute B.
    private const string SysmexQuery =
        "H|\\^&|||XN-550^00-23^11001^^^^12345678||||||||E1394-97\rQ|1|2^1^            1234567890^B||||20261130101500\rL|1|N";

    private static readonly DateTime Now = new(2026, 11, 30, 10, 15, 0, DateTimeKind.Local);

    [Fact]
    public void Parse_QueryWithPaddedId_TrimsIdKeepsRackPositionAttribute()
    {
        var query = AstmQueryParser.TryParse(SysmexQuery);

        query.Should().NotBeNull();
        query!.SampleId.Should().Be("1234567890");
        query.Attribute.Should().Be("B");
        query.Rack.Should().Be("2");
        query.Position.Should().Be("1");
    }

    [Fact]
    public void Parse_LfSeparatedRecords_AlsoParsed()
    {
        var query = AstmQueryParser.TryParse(SysmexQuery.Replace('\r', '\n'));

        query!.SampleId.Should().Be("1234567890");
    }

    [Fact]
    public void Parse_BarcodeReadError_ErrPrefixKept()
    {
        var query = AstmQueryParser.TryParse("H|\\^&\rQ|1|1^3^                ERR001^B||||20261130101500\rL|1|N");

        query!.SampleId.Should().Be("ERR001");
        query.IsBarcodeReadError.Should().BeTrue();
    }

    [Fact]
    public void Parse_ResultMessage_NoQuery()
    {
        AstmQueryParser.TryParse(string.Join("\r", AstmTestFrames.CbcRecords)).Should().BeNull();
    }

    [Fact]
    public void Parse_NoSampleIdNoRack_EmptyIdAndNulls()
    {
        var query = AstmQueryParser.TryParse("H|\\^&\rQ|1|^^^M\rL|1|N");

        query!.SampleId.Should().BeEmpty();
        query.Rack.Should().BeNull();
        query.Position.Should().BeNull();
        query.Attribute.Should().Be("M");
    }

    [Fact]
    public void Parse_CustomDelimitersFromHeader_Used()
    {
        // H defines field '!' repeat '@' component '~' escape '%'.
        var query = AstmQueryParser.TryParse("H!@~%\rQ!1!4~2~   55~A\rL!1!N");

        query!.SampleId.Should().Be("55");
        query.Rack.Should().Be("4");
        query.Attribute.Should().Be("A");
    }

    [Fact]
    public void Build_OrderWithThreeCodes_MatchesSysmexRecordText()
    {
        var query = new AstmQuery("1234567890", "B", "2", "1");

        var records = AstmOrderBuilder.Build(query, new[] { "WBC", "RBC", "HGB" }, OrderReply.Order, "TaptiLabConnector", Now);

        records.Should().Equal(
            "H|\\^&|||TaptiLabConnector",
            "O|1|^^" + new string(' ', 12) + "1234567890^B||^^^^WBC\\^^^^RBC\\^^^^HGB||20261130101500|||||N||||||||||||||Q",
            "L|1|N");
        records[1].Split('|')[25].Should().Be("Q", "field 26 is the report type");
        records[1].Split('|')[2].Split('^')[2].Should().HaveLength(22, "the id is right-aligned in 22 characters");
    }

    [Theory]
    [InlineData(OrderReply.RunDefault, "Y")]
    [InlineData(OrderReply.DoNotRun, "X")]
    public void Build_NoOrderReplies_HaveNoCodes(OrderReply reply, string reportType)
    {
        var query = new AstmQuery("1234567890", "B", "2", "1");

        var records = AstmOrderBuilder.Build(query, Array.Empty<string>(), reply, "TaptiLabConnector", Now);

        var fields = records[1].Split('|');
        fields[4].Should().BeEmpty();
        fields[25].Should().Be(reportType);
        fields.Should().HaveCount(26);
    }

    [Fact]
    public void Build_NoOrderReply_IgnoresCodesPassed()
    {
        var query = new AstmQuery("55", "B", null, null);

        var records = AstmOrderBuilder.Build(query, new[] { "WBC" }, OrderReply.RunDefault, "Tapti", Now);

        records[1].Split('|')[4].Should().BeEmpty();
    }

    [Fact]
    public void Build_OrderWithoutCodes_Throws()
    {
        var act = () => AstmOrderBuilder.Build(new AstmQuery("55", "B", null, null), Array.Empty<string>(), OrderReply.Order, "Tapti", Now);

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("WB|C")]
    [InlineData("WB^C")]
    [InlineData("WB\\C")]
    [InlineData("WB&C")]
    [InlineData("WB\rC")]
    [InlineData(" ")]
    public void Build_CodeWithDelimiter_Throws(string code)
    {
        AstmOrderBuilder.IsValidCode(code).Should().BeFalse();
        var act = () => AstmOrderBuilder.Build(new AstmQuery("55", "B", null, null), new[] { code }, OrderReply.Order, "Tapti", Now);

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("RDW-SD")]
    [InlineData("RET%")]
    [InlineData("NEUT#")]
    public void Build_SysmexCodesWithSymbols_Valid(string code) => AstmOrderBuilder.IsValidCode(code).Should().BeTrue();

    [Fact]
    public void Build_HostNameDelimitersRemoved()
    {
        var records = AstmOrderBuilder.Build(new AstmQuery("55", "B", null, null), Array.Empty<string>(), OrderReply.RunDefault, "Lab|PC^1", Now);

        records[0].Should().Be("H|\\^&|||LabPC1");
    }

    [Fact]
    public void Build_ThenParseFromFrames_RoundTrips()
    {
        var records = AstmOrderBuilder.Build(new AstmQuery("2611300042", "B", "1", "1"), new[] { "WBC", "PLT" }, OrderReply.Order, "Tapti", Now);
        var receiver = new AstmReceiver(TimeSpan.FromSeconds(30));
        receiver.OnBytes([AstmControl.ENQ], DateTime.UtcNow);
        string? raw = null;
        foreach (var frame in AstmFrameBuilder.Build(records))
        {
            foreach (var action in receiver.OnBytes(frame, DateTime.UtcNow))
            {
                if (action is ReceiverAction.MessageReady ready)
                {
                    raw = ready.RawText;
                    receiver.ConfirmStored();
                }
            }
        }

        raw.Should().Be(string.Join("\r", records));
    }
}
