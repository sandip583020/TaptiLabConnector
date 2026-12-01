namespace Tapti.LabConnector.Service.Sessions;

/// <summary>
/// Where a complete analyzer message goes. When <see cref="StoreAsync"/> returns, the message
/// must be durable: the analyzer gets the ACK of its last frame only after that.
/// </summary>
public interface IMessageSink
{
    /// <returns>True when stored now; false when the same message was already stored (analyzer resent it).</returns>
    Task<bool> StoreAsync(Guid machineId, string rawText, DateTime labReceivedAt, CancellationToken ct);
}
