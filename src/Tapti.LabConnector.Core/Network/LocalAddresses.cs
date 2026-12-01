using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Tapti.LabConnector.Core.Network;

/// <summary>One IPv4 address of this PC with its subnet mask.</summary>
public sealed record LocalAddress(IPAddress Address, IPAddress Mask);

/// <summary>
/// This PC's LAN IPv4 addresses, reported to HMS so the user knows what to type as the analyzer's
/// Host IP. Up interfaces only, no loopback / link-local (169.254.x.x); an address on the same subnet
/// as one of the analyzers comes first.
/// </summary>
public static class LocalAddresses
{
    /// <summary>At most this many addresses are reported (a PC with VPNs and virtual switches has many).</summary>
    public const int MaxReported = 8;

    /// <summary>The PC's addresses ordered by <see cref="Order"/>; empty when the interfaces cannot be read.</summary>
    public static List<string> Current(IEnumerable<IPAddress> analyzerAddresses)
    {
        List<LocalAddress> candidates;
        try
        {
            candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(u => new LocalAddress(u.Address, u.IPv4Mask))
                .ToList();
        }
        catch (NetworkInformationException)
        {
            return new List<string>(); // optional heartbeat field: nothing to report this time
        }
        return Order(candidates, analyzerAddresses);
    }

    /// <summary>
    /// Keeps usable IPv4 addresses (not loopback, not link-local, not 0.0.0.0), puts those on the same
    /// subnet as any of <paramref name="analyzerAddresses"/> first (stable order otherwise), removes
    /// duplicates and caps the list at <see cref="MaxReported"/>.
    /// </summary>
    public static List<string> Order(IEnumerable<LocalAddress> candidates, IEnumerable<IPAddress> analyzerAddresses)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(analyzerAddresses);
        var analyzers = analyzerAddresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToList();

        return candidates
            .Where(c => c.Address.AddressFamily == AddressFamily.InterNetwork && IsUsable(c.Address))
            .Select((c, index) => (c, index, sameSubnet: analyzers.Any(a => SameSubnet(c, a))))
            .OrderByDescending(x => x.sameSubnet)
            .ThenBy(x => x.index)
            .Select(x => x.c.Address.ToString())
            .Distinct(StringComparer.Ordinal)
            .Take(MaxReported)
            .ToList();
    }

    private static bool IsUsable(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return !IPAddress.IsLoopback(address)
            && !(b[0] == 169 && b[1] == 254)
            && !address.Equals(IPAddress.Any);
    }

    private static bool SameSubnet(LocalAddress local, IPAddress other)
    {
        var a = local.Address.GetAddressBytes();
        var m = local.Mask.GetAddressBytes();
        var o = other.GetAddressBytes();
        if (m.Length != 4 || o.Length != 4 || m.All(x => x == 0))
        {
            return false;
        }
        for (var i = 0; i < 4; i++)
        {
            if ((a[i] & m[i]) != (o[i] & m[i]))
            {
                return false;
            }
        }
        return true;
    }
}
