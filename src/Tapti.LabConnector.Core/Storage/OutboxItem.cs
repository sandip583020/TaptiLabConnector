namespace Tapti.LabConnector.Core.Storage;

/// <summary>
/// One received message waiting for, or done with, upload. <see cref="LabReceivedAt"/> is the lab's
/// local wall clock (sent to HMS as is); <see cref="NextAttemptAt"/>, <see cref="CreatedAt"/> and
/// <see cref="CompletedAt"/> are UTC (internal scheduling only, immune to clock-zone changes).
/// </summary>
public sealed record OutboxItem(
    long Id,
    string MessageHash,
    Guid MachineId,
    DateTime LabReceivedAt,
    string RawText,
    string Status,
    int Attempts,
    DateTime NextAttemptAt,
    string? LastError,
    DateTime CreatedAt,
    DateTime? CompletedAt)
{
    public const string Pending = "Pending";
    public const string Accepted = "Accepted";
    public const string Duplicate = "Duplicate";
    public const string Rejected = "Rejected";
}

/// <summary>
/// A queued graph PNG (spec P5); <see cref="Png"/> is already unprotected. <see cref="Attempts"/> drives
/// the backoff; <see cref="Refusals"/> counts only answers about the graph itself (HMS does not know its
/// message), which alone can make the connector give a graph up.
/// </summary>
public sealed record ImageOutboxItem(long Id, string MessageHash, string MachineCode, byte[] Png, int Attempts, int Refusals = 0);
