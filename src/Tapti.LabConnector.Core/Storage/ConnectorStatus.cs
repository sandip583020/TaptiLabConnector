namespace Tapti.LabConnector.Core.Storage;

public enum ConnectorMode
{
    NotPaired,
    Paired,
    CaptureOnly,
    Revoked,
}

/// <summary>Snapshot the service writes to <c>status.json</c> for the Settings app. Times are local.</summary>
public sealed record ConnectorStatus
{
    public DateTime UpdatedAt { get; init; }

    public string ServiceVersion { get; init; } = string.Empty;

    public ConnectorMode Mode { get; init; }

    /// <summary>Status reported by HMS (<c>WaitingForApproval</c>, <c>Active</c>, <c>Revoked</c>).</summary>
    public string? ConnectorStatusFromHms { get; init; }

    public bool IsHmsReachable { get; init; }

    public DateTime? LastHmsContactAt { get; init; }

    public int QueueLength { get; init; }

    public string? LastError { get; init; }

    /// <summary>
    /// Stored results this PC can no longer decrypt (marked Rejected with
    /// <see cref="OutboxStore.UnreadableRowError"/>, kept 30 days); they were never sent to HMS.
    /// </summary>
    public int UnreadableResultCount { get; init; }

    public List<MachineStatus> Machines { get; init; } = new();

    /// <summary>The auto-updater's last run (copied from update-status.json); null before its first run.</summary>
    public UpdateResult? LastUpdateResult { get; init; }
}

public sealed record MachineStatus
{
    public Guid Id { get; init; }

    public string Name { get; init; } = string.Empty;

    /// <summary>Human description, e.g. "LAN port 5000 (only 192.168.1.20)" or "COM3 9600 8N1".</summary>
    public string ConnectionText { get; init; } = string.Empty;

    /// <summary>The analyzer is talking to us (TCP connected, or a serial byte received).</summary>
    public bool IsConnected { get; init; }

    /// <summary>The link is open (TCP connection or COM port) even if the analyzer has not sent anything yet.</summary>
    public bool IsLinkOpen { get; init; }

    public string? PeerIP { get; init; }

    public DateTime? LastMessageAt { get; init; }

    public int MessagesToday { get; init; }

    /// <summary>Messages received today that could not be kept (e.g. larger than the HMS limit); see the connector log.</summary>
    public int DiscardedToday { get; init; }
}
