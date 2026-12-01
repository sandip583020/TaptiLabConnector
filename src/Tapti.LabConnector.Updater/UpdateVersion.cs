using System.Globalization;
using System.Text.RegularExpressions;

namespace Tapti.LabConnector.Updater;

/// <summary>Numeric version compare (1.10.0 is newer than 1.9.0); anything unreadable is never "newer".</summary>
public static partial class UpdateVersion
{
    /// <summary>True only when both versions read as numbers and <paramref name="offered"/> is higher.</summary>
    public static bool IsNewer(string? offered, string? installed) =>
        TryParse(offered, out var offeredVersion) && TryParse(installed, out var installedVersion) && offeredVersion > installedVersion;

    /// <summary>"1.2" / "1.2.3" / "1.2.3.4" (missing parts are 0). Nothing else.</summary>
    public static bool TryParse(string? text, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(text) || !VersionPattern().IsMatch(text.Trim()))
        {
            return false;
        }

        var parts = text.Trim().Split('.').Select(p => int.Parse(p, NumberStyles.None, CultureInfo.InvariantCulture)).ToList();
        while (parts.Count < 4)
        {
            parts.Add(0);
        }
        version = new Version(parts[0], parts[1], parts[2], parts[3]);
        return true;
    }

    [GeneratedRegex(@"^\d{1,9}(\.\d{1,9}){1,3}$")]
    private static partial Regex VersionPattern();
}
