using System.Security.Cryptography;
using System.Text;
using Tapti.LabConnector.Core.Messages;

namespace Tapti.LabConnector.Tests;

public class MessageHashTests
{
    [Fact]
    public void Hash_MatchesSpecDefinition()
    {
        var machineId = Guid.Parse("5F2C7A1E-0B3D-4E5F-9A8B-1C2D3E4F5A6B");
        var raw = "H|\\^&\rP|1\rL|1|N";

        var expected = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes("5f2c7a1e-0b3d-4e5f-9a8b-1c2d3e4f5a6b" + "\n" + raw))).ToLowerInvariant();

        var hash = MessageHash.Compute(machineId, raw);

        hash.Should().Be(expected);
        hash.Should().MatchRegex("^[0-9a-f]{64}$");
    }
}
