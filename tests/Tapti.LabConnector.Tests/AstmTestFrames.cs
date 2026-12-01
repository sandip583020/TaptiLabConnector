using System.Text;
using Tapti.LabConnector.Core.Astm;

namespace Tapti.LabConnector.Tests;

/// <summary>Hand-built frames for receiver tests, independent of AstmFrameBuilder.</summary>
internal static class AstmTestFrames
{
    public static byte[] Frame(int fn, string text, bool last = true, string? checksumOverride = null)
    {
        var body = new List<byte> { (byte)('0' + fn) };
        body.AddRange(Encoding.Latin1.GetBytes(text));
        body.Add(last ? AstmControl.ETX : AstmControl.ETB);
        var checksum = checksumOverride ?? (body.Sum(b => b) % 256).ToString("X2");
        var frame = new List<byte> { AstmControl.STX };
        frame.AddRange(body);
        frame.AddRange(Encoding.ASCII.GetBytes(checksum));
        frame.Add(AstmControl.CR);
        frame.Add(AstmControl.LF);
        return frame.ToArray();
    }

    public static readonly string[] CbcRecords =
    {
        "H|\\^&|||XN-550^00-23^11001^^^^12345678||||||||E1394-97",
        "P|1|||100|^Jim^Brown||20010820|M|||||^Dr.1||||||||||||^^^WEST",
        "O|1||^^                 2611300042^B|^^^^WBC\\^^^^RBC|||||||N||||||||||||||F",
        "R|1|^^^^WBC^1|7.80|10*3/uL||N||||||20261130101500",
        "R|2|^^^^RBC^1|4.50|10*6/uL||N||||||20261130101500",
        "L|1|N",
    };

    public static byte[] Bytes(params byte[] b) => b;
}
