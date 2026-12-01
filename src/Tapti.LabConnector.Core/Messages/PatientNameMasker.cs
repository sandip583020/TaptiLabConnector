using System.Text;

namespace Tapti.LabConnector.Core.Messages;

/// <summary>
/// Hides patient identity in text written to logs and traces (never applied to what is uploaded).
/// ASTM E1394 field numbers ("P" itself is field 1):
/// <list type="bullet">
/// <item>P 3 practice patient ID, 4 laboratory patient ID, 5 patient ID 3, 6 name, 7 mother's maiden
/// name, 8 birthdate, 11 address, 13 telephone, 26 location;</item>
/// <item>C 4 comment text (free text can name the patient).</item>
/// </list>
/// HL7 v2 segments (field n after the segment name):
/// <list type="bullet">
/// <item>PID, PV1, PV2, NK1, GT1, IN1: every field except the set ID (field 1) — names, IDs, birth date,
/// address, phone, ward, doctors;</item>
/// <item>OBR 10, 13, 16, 17, 28, 32–35 (collector, clinical info, ordering provider, phone, copies to,
/// interpreters); ORC 10–14, 17–19, 21 (entered/verified by, ordering provider, locations, phone);</item>
/// <item>NTE 3 comment; OBX 5 when the value is free text (OBX-2 TX / FT) or OBX-3 names a remark or the
/// patient's age (Mindray BC sends "Remark" and "Age" / LOINC 30525-0 as OBX).</item>
/// </list>
/// Non-empty fields become <c>***</c>. The field delimiter is read from the H record
/// (<c>H|\^&amp;</c> → <c>|</c>) or the MSH segment (<c>MSH|^~\&amp;</c> → <c>|</c>) when present, else <c>|</c>.
/// </summary>
public static class PatientNameMasker
{
    public const char DefaultFieldDelimiter = '|';

    private const string MaskText = "***";
    private static readonly int[] PatientFieldNumbers = [3, 4, 5, 6, 7, 8, 11, 13, 26];
    private static readonly int[] CommentFieldNumbers = [4];
    private static readonly HashSet<string> Hl7PersonSegments = new(StringComparer.Ordinal) { "PID", "PV1", "PV2", "NK1", "GT1", "IN1" };

    // OBR 10 collector, 13 relevant clinical info, 16 ordering provider, 17 callback phone, 28 result copies to,
    // 32-35 interpreters / technicians.
    private static readonly int[] ObrPersonFields = [10, 13, 16, 17, 28, 32, 33, 34, 35];

    // ORC 10 entered by, 11 verified by, 12 ordering provider, 13 enterer's location, 14 callback phone,
    // 17 entering organization, 18 entering device, 19 action by, 21 ordering facility.
    private static readonly int[] OrcPersonFields = [10, 11, 12, 13, 14, 17, 18, 19, 21];

    /// <summary>Masks every P and C record in CR/LF-separated text (a message or trace lines).</summary>
    public static string Mask(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var result = new StringBuilder(text.Length);
        var delimiter = DefaultFieldDelimiter;
        var start = 0;
        while (start < text.Length)
        {
            var end = text.IndexOfAny(['\r', '\n'], start);
            if (end < 0)
            {
                end = text.Length;
            }

            var line = text.Substring(start, end - start);
            var (prefix, record) = SplitTracePrefix(line);
            if (record.Length >= 4 && record.StartsWith("MSH", StringComparison.Ordinal))
            {
                delimiter = record[3];
            }
            else if (record.Length >= 2 && record[0] == 'H')
            {
                delimiter = record[1];
            }
            result.Append(prefix).Append(MaskRecord(record, delimiter));

            // Copy the separator run (\r, \n or \r\n) unchanged.
            var sepEnd = end;
            while (sepEnd < text.Length && (text[sepEnd] == '\r' || text[sepEnd] == '\n'))
            {
                sepEnd++;
            }
            result.Append(text, end, sepEnd - end);
            start = sepEnd;
        }
        return result.ToString();
    }

    /// <summary>
    /// Masks one complete record (as reassembled by the receiver, or before it is framed by the
    /// simulator) using the given field delimiter. Records other than P and C (ASTM) and the HL7
    /// segments listed on the class are returned as is.
    /// </summary>
    public static string MaskRecord(string record, char fieldDelimiter = DefaultFieldDelimiter)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (IsHl7Segment(record, fieldDelimiter))
        {
            return MaskHl7Segment(record, fieldDelimiter);
        }
        if (record.Length < 2 || record[1] != fieldDelimiter)
        {
            return record;
        }

        var fieldNumbers = record[0] switch
        {
            'P' => PatientFieldNumbers,
            'C' => CommentFieldNumbers,
            _ => null,
        };
        if (fieldNumbers is null)
        {
            return record;
        }

        var fields = record.Split(fieldDelimiter);
        foreach (var number in fieldNumbers)
        {
            var index = number - 1;
            if (index < fields.Length && fields[index].Length > 0)
            {
                fields[index] = MaskText;
            }
        }
        return string.Join(fieldDelimiter, fields);
    }

    /// <summary>"PID|…": a three-character segment name (upper-case letter, then letters/digits) and the field delimiter.</summary>
    private static bool IsHl7Segment(string record, char fieldDelimiter) =>
        record.Length >= 4
        && record[3] == fieldDelimiter
        && char.IsAsciiLetterUpper(record[0])
        && char.IsAsciiLetterOrDigit(record[1])
        && char.IsAsciiLetterOrDigit(record[2]);

    private static string MaskHl7Segment(string record, char fieldDelimiter)
    {
        var name = record[..3];
        var fields = record.Split(fieldDelimiter); // fields[n] = field n
        if (Hl7PersonSegments.Contains(name))
        {
            for (var i = 2; i < fields.Length; i++)
            {
                MaskField(fields, i);
            }
        }
        else if (name == "NTE")
        {
            MaskField(fields, 3);
        }
        else if (name == "OBR")
        {
            foreach (var index in ObrPersonFields)
            {
                MaskField(fields, index);
            }
        }
        else if (name == "ORC")
        {
            foreach (var index in OrcPersonFields)
            {
                MaskField(fields, index);
            }
        }
        else if (name == "OBX")
        {
            var type = fields.Length > 2 ? fields[2].Trim() : string.Empty;
            var identifier = fields.Length > 3 ? fields[3] : string.Empty;
            if (type is "TX" or "FT" || IsPersonObservation(identifier))
            {
                MaskField(fields, 5);
            }
        }
        else
        {
            return record;
        }
        return string.Join(fieldDelimiter, fields);
    }

    /// <summary>Mindray BC sends the patient's age (LOINC 30525-0) and a free-text Remark as OBX.</summary>
    private static bool IsPersonObservation(string identifier) =>
        identifier.Contains("Remark", StringComparison.OrdinalIgnoreCase)
        || identifier.Contains("30525-0", StringComparison.Ordinal)
        || identifier.Split('^').Any(c => c.Trim().Equals("Age", StringComparison.OrdinalIgnoreCase));

    private static void MaskField(string[] fields, int index)
    {
        if (index < fields.Length && fields[index].Length > 0)
        {
            fields[index] = MaskText;
        }
    }

    /// <summary>A raw trace line may start with STX and the frame-number digit before the record type.</summary>
    private static (string Prefix, string Record) SplitTracePrefix(string line)
    {
        var length = 0;
        if (length < line.Length && line[length] == '\u0002')
        {
            length++;
        }
        if (length < line.Length - 1 && line[length] >= '0' && line[length] <= '7' && char.IsAsciiLetterUpper(line[length + 1]))
        {
            length++;
        }
        return (line[..length], line[length..]);
    }
}
