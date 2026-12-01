namespace Tapti.LabConnector.Core.Astm;

/// <summary>A graph the analyzer saved as a PNG file: the R record's code and the file's path relative to the image share.</summary>
public sealed record AstmImageReference(string MachineCode, string RelativePath);

/// <summary>
/// Finds the graph images in a result message (spec P5). Sysmex sends a scattergram / histogram as an
/// R record whose value is a file path, e.g. <c>PNG&amp;R&amp;20011228&amp;R&amp;20011228_093059_WDF.PNG</c>
/// (unescaped <c>PNG\20011228\20011228_093059_WDF.PNG</c>): the part after <c>PNG\</c> is the path under
/// the IPU's image folder. Only safe relative paths are returned — never rooted, never "..".
/// </summary>
public static class AstmImageReferences
{
    public const int MaxRelativePathLength = 200;
    public const int MaxCodeLength = 40;

    public static IReadOnlyList<AstmImageReference> Find(string rawText)
    {
        ArgumentNullException.ThrowIfNull(rawText);
        var records = rawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        char field = '|', repeat = '\\', component = '^', escape = '&';
        var header = records.FirstOrDefault(r => r.Length >= 5 && r[0] == 'H');
        if (header is not null)
        {
            (field, repeat, component, escape) = (header[1], header[2], header[3], header[4]);
        }

        var found = new List<AstmImageReference>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records.Where(r => r.Length >= 2 && r[0] == 'R' && r[1] == field))
        {
            var fields = record.Split(field);
            if (fields.Length < 4)
            {
                continue;
            }
            var components = fields[2].Split(component);
            var code = components.Length > 4 ? components[4].Trim() : string.Empty;
            var value = Unescape(fields[3], field, repeat, component, escape).Trim();
            if (code.Length is 0 or > MaxCodeLength || !IsImageValue(value, repeat))
            {
                continue;
            }

            var relative = value;
            if (relative.StartsWith("PNG" + repeat, StringComparison.OrdinalIgnoreCase))
            {
                relative = relative[4..];
            }
            // No trimming: a leading separator (a UNC or rooted path) must be refused, not made relative.
            relative = relative.Replace(repeat, '\\').Replace('/', '\\');
            if (IsSafeRelativePath(relative) && seen.Add(code))
            {
                found.Add(new AstmImageReference(code, relative));
            }
        }
        return found;
    }

    /// <summary>A relative PNG path that cannot leave the share: no root, drive, "..", or control characters.</summary>
    public static bool IsSafeRelativePath(string path) =>
        path.Length is > 0 and <= MaxRelativePathLength
        && path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
        && !path.StartsWith('\\')
        && !path.Contains(':')
        && !path.Split('\\').Any(segment => segment is "" or "." or "..")
        && path.IndexOfAny(Path.GetInvalidPathChars()) < 0
        && !path.Any(char.IsControl)
        && path.IndexOfAny(['*', '?', '"', '<', '>', '|']) < 0;

    private static bool IsImageValue(string value, char repeat) =>
        value.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("PNG" + repeat, StringComparison.OrdinalIgnoreCase);

    /// <summary>ASTM escapes: &amp;F&amp; field, &amp;R&amp; repeat, &amp;S&amp; component, &amp;E&amp; escape.</summary>
    private static string Unescape(string value, char field, char repeat, char component, char escape)
    {
        if (value.IndexOf(escape) < 0)
        {
            return value;
        }
        var e = escape.ToString();
        return value
            .Replace(e + "F" + e, field.ToString(), StringComparison.Ordinal)
            .Replace(e + "R" + e, repeat.ToString(), StringComparison.Ordinal)
            .Replace(e + "S" + e, component.ToString(), StringComparison.Ordinal)
            .Replace(e + "E" + e, e, StringComparison.Ordinal);
    }
}
