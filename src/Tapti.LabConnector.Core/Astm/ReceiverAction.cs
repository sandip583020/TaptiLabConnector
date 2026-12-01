namespace Tapti.LabConnector.Core.Astm;

/// <summary>
/// What the session must do in response to bytes received by <see cref="AstmReceiver"/>.
/// Actions are returned in the order they must be executed.
/// </summary>
public abstract record ReceiverAction
{
    private ReceiverAction()
    {
    }

    /// <summary>Write one control byte (ACK / NAK) to the analyzer.</summary>
    public sealed record SendByte(byte Value) : ReceiverAction;

    /// <summary>
    /// A complete message (H … L) arrived. Emitted before the ACK of the frame that carried the
    /// L record, so the session stores it before acknowledging.
    /// </summary>
    public sealed record MessageReady(string RawText) : ReceiverAction;

    /// <summary>EOT arrived without an L record; the records received so far.</summary>
    public sealed record MessageCompleted(string RawText) : ReceiverAction;

    /// <summary>The transfer was abandoned; any partial message is discarded.</summary>
    public sealed record Aborted(string Reason) : ReceiverAction;
}
