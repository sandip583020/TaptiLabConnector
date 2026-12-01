using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tapti.LabConnector.Core.Storage;

/// <summary>Atomic read/write of <c>status.json</c> (service writes, Settings app reads).</summary>
public static class StatusFile
{
    private static readonly JsonSerializerOptions Json = CreateOptions();

    public static void Write(ConnectorPaths paths, ConnectorStatus status)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(status);
        AtomicFile.WriteAllBytes(paths.StatusPath, JsonSerializer.SerializeToUtf8Bytes(status, Json));
    }

    /// <summary>The last written status, or null when the service has not written one yet.</summary>
    public static ConnectorStatus? Read(ConnectorPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (!File.Exists(paths.StatusPath))
        {
            return null;
        }

        using var stream = new FileStream(paths.StatusPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonSerializer.Deserialize<ConnectorStatus>(stream, Json);
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
