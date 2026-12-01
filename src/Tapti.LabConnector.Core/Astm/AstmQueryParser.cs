namespace Tapti.LabConnector.Core.Astm;

/// <summary>
/// A host query (ASTM Q record) from the analyzer: "which tests should I run for this tube?".
/// </summary>
/// <param name="SampleId">The tube's sample id, trimmed (Sysmex pads it to 22 characters). Empty when the analyzer sent none.</param>
/// <param name="Attribute">Sysmex id attribute (B barcode, M manual, A automatic, C computer) or null.</param>
/// <param name="Rack">Rack number or null.</param>
/// <param name="Position">Tube position in the rack or null.</param>
public sealed record AstmQuery(string SampleId, string? Attribute, string? Rack, string? Position)
{
    /// <summary>Sysmex reports a barcode it could not read as a sample id starting with "ERR".</summary>
    public bool IsBarcodeReadError => SampleId.StartsWith("ERR", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Finds the Q record of a received message. Only the query is parsed on the lab PC (the reply
/// must be immediate); results are parsed by HMS.
/// </summary>
public static class AstmQueryParser
{
    /// <summary>
    /// The query in <paramref name="rawText"/> (records separated by CR or LF), or null when the
    /// message has no Q record. Delimiters come from the H record when present (default <c>|\^&amp;</c>).
    /// Q field 3 is <c>rack^position^sampleId^attribute</c>.
    /// </summary>
    public static AstmQuery? TryParse(string rawText)
    {
        ArgumentNullException.ThrowIfNull(rawText);
        var records = rawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        var field = '|';
        var component = '^';
        var header = records.FirstOrDefault(r => r.Length >= 5 && r[0] == 'H');
        if (header is not null)
        {
            field = header[1];
            component = header[3];
        }

        var queryRecord = records.FirstOrDefault(r => r.Length >= 2 && r[0] == 'Q' && r[1] == field);
        if (queryRecord is null)
        {
            return null;
        }

        var fields = queryRecord.Split(field);
        var range = fields.Length > 2 ? fields[2] : string.Empty;
        var parts = range.Split(component);

        return new AstmQuery(
            SampleId: (Part(parts, 2) ?? string.Empty).Trim(),
            Attribute: Part(parts, 3),
            Rack: Part(parts, 0),
            Position: Part(parts, 1));
    }

    private static string? Part(string[] parts, int index)
    {
        if (index >= parts.Length)
        {
            return null;
        }
        var value = parts[index].Trim();
        return value.Length == 0 ? null : value;
    }
}
