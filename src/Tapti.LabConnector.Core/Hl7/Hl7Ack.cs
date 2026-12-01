using System.Globalization;

namespace Tapti.LabConnector.Core.Hl7;

/// <summary>
/// Builds the accept ACK for a stored HL7 v2 message (HL7 v2.3.1 §2.13, original mode), in the sender's
/// delimiters:
/// <code>
/// MSH|^~\&amp;|&lt;MSH-5&gt;|&lt;MSH-6&gt;|&lt;MSH-3&gt;|&lt;MSH-4&gt;|yyyyMMddHHmmss||ACK^&lt;trigger&gt;|&lt;id&gt;|&lt;MSH-11&gt;|&lt;MSH-12&gt;
/// MSA|AA|&lt;MSH-10 of the message&gt;|Message accepted|||0
/// </code>
/// MSA-6 carries HL7 table 0357 condition 0 (accepted), as Mindray's published ACK examples show. Only AA is
/// ever sent: a message that is not stored gets no ACK at all, so the analyzer's own timeout makes it resend.
/// Confirm on site that the analyzer accepts this layout.
/// </summary>
public static class Hl7Ack
{
    public const string DefaultApplication = "TaptiLabConnector";
    public const string DefaultVersion = "2.3.1";

    public static string Build(Hl7Header message, string ackControlId, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(ackControlId);

        var f = message.FieldSeparator;
        var component = message.EncodingCharacters[0];
        var msh = string.Join(f, new[]
        {
            "MSH",
            message.EncodingCharacters,
            message.ReceivingApplication.Length > 0 ? message.ReceivingApplication : DefaultApplication,
            message.ReceivingFacility,
            message.SendingApplication,
            message.SendingFacility,
            now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture),
            string.Empty,
            message.TriggerEvent.Length > 0 ? $"ACK{component}{message.TriggerEvent}" : "ACK",
            ackControlId,
            message.ProcessingId.Length > 0 ? message.ProcessingId : "P",
            message.VersionId.Length > 0 ? message.VersionId : DefaultVersion,
        });
        var msa = string.Join(f, new[] { "MSA", "AA", message.ControlId, "Message accepted", string.Empty, string.Empty, "0" });
        return msh + "\r" + msa + "\r";
    }
}
