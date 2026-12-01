using System.Text.Json;
using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Service.Hosting;

/// <summary>
/// <c>config.json</c>: the last good HMS configuration (machines and their ports — no key, no
/// patient data), so analyzers can connect after a restart while HMS is unreachable.
/// </summary>
public sealed class ConfigCache
{
    private readonly ConnectorPaths _paths;
    private readonly ILogger _logger;

    public ConfigCache(ConnectorPaths paths, ILoggerFactory loggers)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _logger = (loggers ?? throw new ArgumentNullException(nameof(loggers))).CreateLogger<ConfigCache>();
    }

    public void Save(ConnectorConfig config, DateTime savedAtLocal)
    {
        ArgumentNullException.ThrowIfNull(config);
        var json = JsonSerializer.SerializeToUtf8Bytes(new CachedConfig(savedAtLocal, config), CloudContracts.CloudJson);
        AtomicFile.WriteAllBytes(_paths.ConfigPath, json);
    }

    /// <summary>
    /// The saved configuration when it exists, can be read and belongs to <paramref name="connectorId"/>
    /// (a file left from an earlier pairing is ignored); otherwise null.
    /// </summary>
    public CachedConfig? TryLoad(Guid? connectorId)
    {
        if (connectorId is null || !File.Exists(_paths.ConfigPath))
        {
            return null;
        }

        CachedConfig? cached;
        try
        {
            cached = JsonSerializer.Deserialize<CachedConfig>(File.ReadAllBytes(_paths.ConfigPath), CloudContracts.CloudJson);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _logger.LogWarning("The saved configuration {File} could not be read ({Reason}); waiting for HMS instead", _paths.ConfigPath, ex.Message);
            return null;
        }

        if (cached?.Config?.Machines is null || cached.Config.LabConnectorID != connectorId)
        {
            return null;
        }
        return cached;
    }

    public void Clear()
    {
        try
        {
            File.Delete(_paths.ConfigPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not delete the saved configuration {File}: {Reason}", _paths.ConfigPath, ex.Message);
        }
    }
}
