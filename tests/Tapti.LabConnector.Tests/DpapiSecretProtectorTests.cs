using System.Text;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Tests;

public class DpapiSecretProtectorTests
{
    [Fact]
    public void Dpapi_RoundTrip_CiphertextNotPlain()
    {
        var protector = new DpapiSecretProtector();
        var plain = Encoding.UTF8.GetBytes("P|1|||100|^SECRETNAME^PATIENT");

        var cipher = protector.Protect(plain);

        Encoding.UTF8.GetString(cipher).Should().NotContain("SECRETNAME");
        protector.Unprotect(cipher).Should().Equal(plain);
    }
}
