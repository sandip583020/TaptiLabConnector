using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tapti.LabConnector.Core.Storage;

public enum UpdateOutcome
{
    /// <summary>The connector is not paired, so it cannot ask HMS.</summary>
    NotPaired,

    /// <summary>This build has no pinned publisher (developer / unsigned build): auto-update is off.</summary>
    Disabled,

    /// <summary>HMS offers no update (none configured on the server).</summary>
    NoUpdateOffered,

    /// <summary>The offered version is not newer than the installed one.</summary>
    UpToDate,

    /// <summary>The package was verified and installed (msiexec 0 or 3010).</summary>
    Installed,

    /// <summary>The package failed a check (hash, signature, pinned publisher, offer, protected folder) and was not installed.</summary>
    Refused,

    /// <summary>HMS could not be reached, the download failed, or msiexec reported an error.</summary>
    Failed,
}

/// <summary>The updater's last run, for the Settings app (and copied into <c>status.json</c> by the service).</summary>
public sealed record UpdateResult
{
    /// <summary>Local wall-clock time of the run.</summary>
    public DateTime CheckedAt { get; init; }

    public UpdateOutcome Outcome { get; init; }

    public string InstalledVersion { get; init; } = string.Empty;

    public string? OfferedVersion { get; init; }

    /// <summary>What happened, in words the lab admin can act on.</summary>
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// Atomic read/write of <c>update-status.json</c>. Written only by the updater (a scheduled task), so the
/// service's status.json writes every 10 s never overwrite it.
/// </summary>
public static class UpdateStatusFile
{
    private static readonly JsonSerializerOptions Json = CreateOptions();

    public static void Write(ConnectorPaths paths, UpdateResult result)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(result);
        AtomicFile.WriteAllBytes(paths.UpdateStatusPath, JsonSerializer.SerializeToUtf8Bytes(result, Json));
    }

    /// <summary>The last run, or null when the updater has not run yet.</summary>
    public static UpdateResult? Read(ConnectorPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (!File.Exists(paths.UpdateStatusPath))
        {
            return null;
        }

        using var stream = new FileStream(paths.UpdateStatusPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonSerializer.Deserialize<UpdateResult>(stream, Json);
    }

    /// <summary><see cref="Read"/>, or null while the file is being replaced or cannot be read.</summary>
    public static UpdateResult? TryRead(ConnectorPaths paths)
    {
        try
        {
            return Read(paths);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
