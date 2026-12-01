namespace Tapti.LabConnector.Core.Hl7;

/// <summary>
/// The MSH fields the connector needs to acknowledge an HL7 v2 message (HL7 numbering: MSH-1 is the
/// field separator, MSH-2 the encoding characters). Field texts are kept as sent (still escaped), so
/// they can be echoed into the ACK unchanged.
/// </summary>
public sealed record Hl7Header(
    char FieldSeparator,
    string EncodingCharacters,
    string SendingApplication,
    string SendingFacility,
    string ReceivingApplication,
    string ReceivingFacility,
    string MessageType,
    string TriggerEvent,
    string ControlId,
    string ProcessingId,
    string VersionId)
{
    /// <summary>Message types that are never results: queries, query replies and acknowledgements.</summary>
    public static readonly IReadOnlySet<string> KnownNonResultTypes =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "QRY", "QCK", "QBP", "RSP", "ACK", "DSR" };

    /// <summary>
    /// A known non-result (e.g. an order query): acknowledged and not uploaded. Everything else — ORU, a
    /// message without a type, or a type nobody expected — is stored and uploaded, so HMS shows it on
    /// Machine Results instead of the connector deciding it away.
    /// </summary>
    public bool IsKnownNonResult => KnownNonResultTypes.Contains(MessageType);

    /// <summary>"ORU^R01"-style text for logs.</summary>
    public string MessageTypeText => TriggerEvent.Length == 0 ? MessageType : $"{MessageType}^{TriggerEvent}";

    /// <summary>Reads the MSH segment at the start of <paramref name="rawText"/>; null when it is not an HL7 message.</summary>
    public static Hl7Header? TryParse(string rawText)
    {
        ArgumentNullException.ThrowIfNull(rawText);
        var end = rawText.IndexOfAny(['\r', '\n']);
        var msh = (end < 0 ? rawText : rawText[..end]).Trim();
        if (msh.Length < 8 || !msh.StartsWith("MSH", StringComparison.Ordinal))
        {
            return null;
        }

        var separator = msh[3];
        var fields = msh.Split(separator);
        // fields[0] = "MSH", fields[1] = encoding characters (MSH-2), so MSH-n = fields[n - 1].
        var encoding = fields[1];
        if (encoding.Length is < 3 or > 4 || char.IsLetterOrDigit(separator) || encoding.Distinct().Count() != encoding.Length || encoding.Contains(separator))
        {
            return null;
        }

        string Field(int n) => n - 1 < fields.Length ? fields[n - 1] : string.Empty;
        var type = Field(9).Split(encoding[0]);
        return new Hl7Header(
            separator,
            encoding,
            Field(3),
            Field(4),
            Field(5),
            Field(6),
            type[0].Trim(),
            type.Length > 1 ? type[1].Trim() : string.Empty,
            Field(10),
            Field(11),
            Field(12));
    }
}
