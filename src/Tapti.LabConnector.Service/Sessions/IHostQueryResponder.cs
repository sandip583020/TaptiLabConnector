using Tapti.LabConnector.Core.Astm;

namespace Tapti.LabConnector.Service.Sessions;

/// <summary>
/// Answers an analyzer's host query (Q record). Implemented by <see cref="QueryResponder"/>.
/// </summary>
public interface IHostQueryResponder
{
    /// <summary>
    /// The records of the host's reply (H, O, L) to send in the host's own session, or null when
    /// no reply is sent (the machine is not set to ask for orders). Completes within the Sysmex
    /// reply deadline and never throws for HMS or storage problems.
    /// </summary>
    Task<IReadOnlyList<string>?> RespondAsync(Guid machineId, string machineName, AstmQuery query, CancellationToken ct);
}
