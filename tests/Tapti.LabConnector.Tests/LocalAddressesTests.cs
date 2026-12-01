using System.Net;
using Tapti.LabConnector.Core.Network;

namespace Tapti.LabConnector.Tests;

public sealed class LocalAddressesTests
{
    private static readonly IPAddress Mask24 = IPAddress.Parse("255.255.255.0");

    private static LocalAddress At(string ip, string mask = "255.255.255.0") => new(IPAddress.Parse(ip), IPAddress.Parse(mask));

    [Fact]
    public void Order_AnalyzerSubnetFirst_OthersKeepTheirOrder()
    {
        var candidates = new[] { At("10.8.0.2"), At("172.20.1.4", "255.255.0.0"), At("192.168.0.5") };

        LocalAddresses.Order(candidates, [IPAddress.Parse("192.168.0.128")])
            .Should().Equal("192.168.0.5", "10.8.0.2", "172.20.1.4");
    }

    [Fact]
    public void Order_DropsLoopbackLinkLocalAnyAndIPv6()
    {
        var candidates = new[]
        {
            At("127.0.0.1", "255.0.0.0"),
            At("169.254.10.20", "255.255.0.0"),
            At("0.0.0.0", "0.0.0.0"),
            new LocalAddress(IPAddress.IPv6Loopback, Mask24),
            At("192.168.1.7"),
        };

        LocalAddresses.Order(candidates, []).Should().Equal("192.168.1.7");
    }

    [Fact]
    public void Order_NoAnalyzerKnown_DuplicatesRemoved_Capped()
    {
        var candidates = Enumerable.Range(1, 12).Select(i => At($"10.0.{i}.1")).Prepend(At("10.0.1.1")).ToList();

        var ordered = LocalAddresses.Order(candidates, []);

        ordered.Should().HaveCount(LocalAddresses.MaxReported);
        ordered.Should().OnlyHaveUniqueItems();
        ordered[0].Should().Be("10.0.1.1");
    }

    [Fact]
    public void Current_ReadsThisPc_WithoutThrowing()
    {
        var current = LocalAddresses.Current([]);

        current.Should().NotContain(ip => ip.StartsWith("127.", StringComparison.Ordinal));
    }
}
