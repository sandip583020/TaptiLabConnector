using Tapti.LabConnector.Core.Messages;

namespace Tapti.LabConnector.Tests;

public class PatientNameMaskerTests
{
    private const string Header = "H|\\^&|||XN-550^00-23^11001^^^^12345678||||||||E1394-97";

    [Fact]
    public void Mask_PatientName_Masked_OtherRecordsSame()
    {
        var patient = "P|1|||100|^Jim^Brown||20010820|M|||||^Dr.1||||||||||||^^^WEST";
        var order = "O|1||^^2611300042^B|^^^^WBC|||||||N";
        var text = string.Join("\r", Header, patient, order, "L|1|N");

        var masked = PatientNameMasker.Mask(text);

        var lines = masked.Split('\r');
        lines[0].Should().Be(Header);
        lines[1].Should().Be("P|1|||***|***||***|M|||||^Dr.1||||||||||||***");
        lines[2].Should().Be(order, "the sample number in the O record is not patient identity");
        lines[3].Should().Be("L|1|N");
        masked.Should().NotContain("Brown").And.NotContain("WEST").And.NotContain("20010820");
    }

    [Theory]
    [InlineData(3)]  // practice-assigned patient ID
    [InlineData(4)]  // laboratory-assigned patient ID
    [InlineData(5)]  // patient ID No. 3
    [InlineData(6)]  // patient name
    [InlineData(7)]  // mother's maiden name
    [InlineData(8)]  // birthdate
    [InlineData(11)] // patient address
    [InlineData(13)] // patient telephone number
    [InlineData(26)] // location
    public void Mask_PatientIdentityField_Masked(int fieldNumber)
    {
        var fields = Enumerable.Range(1, 30).Select(n => n == 1 ? "P" : $"v{n}").ToArray();

        var masked = PatientNameMasker.Mask(string.Join('|', fields)).Split('|');

        masked[fieldNumber - 1].Should().Be("***");
    }

    [Fact]
    public void Mask_PatientRecord_OnlyIdentityFieldsMasked()
    {
        var identity = new HashSet<int> { 3, 4, 5, 6, 7, 8, 11, 13, 26 };
        var fields = Enumerable.Range(1, 30).Select(n => n == 1 ? "P" : $"v{n}").ToArray();

        var masked = PatientNameMasker.Mask(string.Join('|', fields)).Split('|');

        for (var n = 1; n <= 30; n++)
        {
            masked[n - 1].Should().Be(identity.Contains(n) ? "***" : fields[n - 1], $"field {n}");
        }
    }

    [Fact]
    public void Mask_CommentText_Masked()
    {
        var text = string.Join("\r", Header, "C|1|I|Patient Ramesh Patel called|G", "L|1|N");

        PatientNameMasker.Mask(text).Split('\r')[1].Should().Be("C|1|I|***|G");
    }

    [Fact]
    public void Mask_DelimitersReadFromHeader()
    {
        var text = "H!\\^&\rP!1!PID!LID!X!^Jim^Brown\rC!1!I!Jim Brown!G\rL!1";

        var lines = PatientNameMasker.Mask(text).Split('\r');

        lines[1].Should().Be("P!1!***!***!***!***");
        lines[2].Should().Be("C!1!I!***!G");
    }

    [Fact]
    public void Mask_EmptyFieldsAndNewlineSeparators_Kept()
    {
        var text = "H|\\^&\nP|1||||||\r\nL|1|N";

        PatientNameMasker.Mask(text).Should().Be(text);
    }

    [Fact]
    public void Mask_TraceLineWithFrameNumber_Masked()
    {
        PatientNameMasker.Mask("2P|1|||100|^Jim^Brown|").Should().Be("2P|1|||***|***|");
    }

    [Fact]
    public void MaskRecord_SingleReassembledRecord()
    {
        PatientNameMasker.MaskRecord("P|1|||100|^Jim^Brown|").Should().Be("P|1|||***|***|");
        PatientNameMasker.MaskRecord("P!1!!!100!^Jim", '!').Should().Be("P!1!!!***!***");
        PatientNameMasker.MaskRecord("R|1|^^^^WBC^1|7.80").Should().Be("R|1|^^^^WBC^1|7.80");
    }

    [Fact]
    public void Mask_Hl7_PersonSegmentsNotesAndRemarks_ResultsKept()
    {
        var text = string.Join("\r", new[]
        {
            "MSH#^~\\&#BC-5380#Mindray#####ORU^R01#1",
            "PID#1##12345^^^^MR##^RAMESH PATEL##19800101#Male",
            "PV1#1#Outpatient#^^^^^^^^Ward 3",
            "OBR#1##2611300042",
            "OBX#1#IS#09001^Remark^99MRC##Ramesh follow-up",
            "OBX#2#TX#99^Comment##Call Mr Patel",
            "OBX#3#NM#6690-2^WBC^LN##9.55#10*9/L",
            "NTE#1##Patient says hello",
        });

        var lines = PatientNameMasker.Mask(text).Split('\r');

        lines[0].Should().Be("MSH#^~\\&#BC-5380#Mindray#####ORU^R01#1");
        lines[1].Should().Be("PID#1##***##***##***#***");
        lines[2].Should().Be("PV1#1#***#***");
        lines[3].Should().Be("OBR#1##2611300042", "the sample number is not patient identity");
        lines[4].Should().Be("OBX#1#IS#09001^Remark^99MRC##***");
        lines[5].Should().Be("OBX#2#TX#99^Comment##***");
        lines[6].Should().Be("OBX#3#NM#6690-2^WBC^LN##9.55#10*9/L");
        lines[7].Should().Be("NTE#1##***");
    }

    [Fact]
    public void MaskRecord_Hl7_OrderProviderClinicalInfoAndAge()
    {
        PatientNameMasker.MaskRecord("OBR|1||S1|CBC|||||||||Fever since 3 days|||1234^SHAH^AMIT")
            .Should().Be("OBR|1||S1|CBC|||||||||***|||***");
        PatientNameMasker.MaskRecord("ORC|RE|||||||||U1^NURSE|U2^TECH|1234^SHAH^AMIT")
            .Should().Be("ORC|RE|||||||||***|***|***");
        PatientNameMasker.MaskRecord("OBX|4|NM|30525-0^Age^LN||44|yr").Should().Be("OBX|4|NM|30525-0^Age^LN||***|yr");
        PatientNameMasker.MaskRecord("OBX|5|NM|^Age||44").Should().Be("OBX|5|NM|^Age||***");
    }

    [Fact]
    public void MaskRecord_Hl7SegmentWithDefaultDelimiter()
    {
        PatientNameMasker.MaskRecord("PID|1||12345||^Jim^Brown").Should().Be("PID|1||***||***");
        PatientNameMasker.MaskRecord("OBX|1|NM|^WBC||7.8").Should().Be("OBX|1|NM|^WBC||7.8");
    }
}
