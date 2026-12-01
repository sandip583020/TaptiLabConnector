using System.Text;
using Tapti.LabConnector.Core.Astm;

namespace Tapti.LabConnector.Tests;

public class AstmChecksumTests
{
    [Fact]
    public void Checksum_KnownFrame_Matches()
    {
        // Bytes after STX up to and including ETX: "1" + H record + CR + ETX.
        // Sum of those 57 bytes mod 256 = 0x16 (worked out once by hand from the E1381 rule).
        var text = "1H|\\^&|||XN-550^00-23^11001^^^^12345678||||||||E1394-97\r";
        var bytes = Encoding.ASCII.GetBytes(text).Append(AstmControl.ETX).ToArray();

        var checksum = AstmChecksum.Compute(bytes);

        checksum.Should().Be("16");
        checksum.Should().MatchRegex("^[0-9A-F]{2}$");
        var expected = (bytes.Sum(b => b) % 256).ToString("X2");
        checksum.Should().Be(expected);
    }

    [Fact]
    public void Checksum_PadsSingleHexDigit()
    {
        AstmChecksum.Compute(new byte[] { 0x01, 0x02 }).Should().Be("03");
    }
}
