using System.Net;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Settings;

/// <summary>A LAN machine the Test message tab can send a sample to (on this PC, 127.0.0.1).</summary>
/// <param name="Note">Why a test from this PC may be refused, or null.</param>
public sealed record TestTarget(string Name, int Port, string? Note)
{
    public string Display => $"{Name} (port {Port})";
}

public static class TestTargets
{
    /// <summary>Capture machines in capture-only mode, otherwise the LAN machines of the saved HMS configuration.</summary>
    public static IReadOnlyList<TestTarget> From(ConnectorSettings settings, CachedConfig? savedConfig)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.CaptureOnly)
        {
            return settings.CaptureMachines
                .Where(m => string.Equals(m.ConnectionType, "Lan", StringComparison.OrdinalIgnoreCase) && m.ListenPort is not null)
                .Select(m => new TestTarget(m.Name, m.ListenPort!.Value, NoteFor(m.AllowedPeerIP)))
                .ToList();
        }

        return (savedConfig?.Config.Machines ?? new List<MachineConfig>())
            .Where(m => string.Equals(m.ConnectionType, "Lan", StringComparison.OrdinalIgnoreCase) && m.ListenPort is not null)
            .Select(m => new TestTarget(m.MachineName, m.ListenPort!.Value, NoteFor(m.AllowedPeerIP)))
            .ToList();
    }

    private static string? NoteFor(string? allowedPeerIp)
    {
        if (string.IsNullOrWhiteSpace(allowedPeerIp)
            || (IPAddress.TryParse(allowedPeerIp.Trim(), out var ip) && IPAddress.IsLoopback(ip)))
        {
            return null;
        }
        return $"This machine accepts only {allowedPeerIp.Trim()}, so a test from this PC will be refused. " +
               "To test here, set the allowed analyzer IP to 127.0.0.1, then put it back.";
    }
}
