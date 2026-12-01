using System.Security.Cryptography;
using System.Text;

namespace Tapti.LabConnector.Core.Messages;

/// <summary>Message identity shared with HMS (spec §5).</summary>
public static class MessageHash
{
    /// <summary>Lowercase hex SHA-256 of UTF-8 <c>labReportMachineID + "\n" + rawText</c> (Guid as "D", lowercase).</summary>
    public static string Compute(Guid machineId, string rawText)
    {
        ArgumentNullException.ThrowIfNull(rawText);
        var bytes = Encoding.UTF8.GetBytes(machineId.ToString("D").ToLowerInvariant() + "\n" + rawText);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }
}
