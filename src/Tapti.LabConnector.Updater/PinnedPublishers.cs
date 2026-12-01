using System.Reflection;
using System.Text.RegularExpressions;

namespace Tapti.LabConnector.Updater;

/// <summary>
/// The code-signing certificate thumbprints this updater accepts, compiled in at build time
/// (MSBuild property <c>PinnedPublisherThumbprints</c> → assembly metadata, set by <c>build.ps1 -PublisherThumbprint</c>
/// from the same certificate that signs the MSI). The hospital server's thumbprint is only a hint: a package is
/// installed only when its signer is in this set, so a compromised server cannot push a package signed by
/// anyone else. An empty set (developer / unsigned build) disables auto-update.
/// </summary>
public static partial class PinnedPublishers
{
    public const string MetadataKey = "PinnedPublisherThumbprints";

    /// <summary>The set compiled into this updater.</summary>
    public static IReadOnlySet<string> FromAssembly() =>
        Parse(typeof(PinnedPublishers).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == MetadataKey)?.Value);

    /// <summary>
    /// Thumbprints separated by ';' or ','; spaces inside a thumbprint are ignored; upper-cased.
    /// An entry that is not 40 hex characters throws (a typo must fail the build's tests, not silently disable updates).
    /// </summary>
    public static IReadOnlySet<string> Parse(string? value)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(value))
        {
            return set;
        }

        foreach (var entry in value.Split([';', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            var thumbprint = entry.Replace(" ", string.Empty, StringComparison.Ordinal).Trim().ToUpperInvariant();
            if (thumbprint.Length == 0)
            {
                continue;
            }
            if (!ThumbprintPattern().IsMatch(thumbprint))
            {
                throw new FormatException($"Pinned publisher thumbprint '{entry.Trim()}' is not 40 hex characters.");
            }
            set.Add(thumbprint);
        }
        return set;
    }

    [GeneratedRegex("^[0-9A-F]{40}$")]
    private static partial Regex ThumbprintPattern();
}
