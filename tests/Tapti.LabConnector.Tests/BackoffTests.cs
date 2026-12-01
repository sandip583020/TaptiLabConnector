using Tapti.LabConnector.Core.Cloud;

namespace Tapti.LabConnector.Tests;

public class BackoffTests
{
    [Fact]
    public void Backoff_Sequence()
    {
        Backoff.Delay(1).Should().Be(TimeSpan.FromSeconds(5));
        Backoff.Delay(2).Should().Be(TimeSpan.FromSeconds(30));
        Backoff.Delay(3).Should().Be(TimeSpan.FromMinutes(2));
        Backoff.Delay(4).Should().Be(TimeSpan.FromMinutes(10));
        Backoff.Delay(50).Should().Be(TimeSpan.FromMinutes(10));
        Backoff.Delay(0).Should().Be(TimeSpan.FromSeconds(5));
    }
}
