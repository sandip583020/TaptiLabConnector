namespace Tapti.LabConnector.Core.Storage;

/// <summary>Where the connector keeps its files (default <c>%ProgramData%\Tapti\LabConnector</c>).</summary>
public sealed class ConnectorPaths
{
    public ConnectorPaths(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.GetFullPath(root);
    }

    public static ConnectorPaths Default => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Tapti", "LabConnector"));

    public string Root { get; }

    public string SettingsPath => Path.Combine(Root, "settings.json");

    /// <summary>The connector key, DPAPI-protected.</summary>
    public string KeyPath => Path.Combine(Root, "key.dat");

    /// <summary>Last configuration received from HMS (no secrets), used when HMS is unreachable at start.</summary>
    public string ConfigPath => Path.Combine(Root, "config.json");

    public string OutboxPath => Path.Combine(Root, "outbox.db");

    /// <summary>Orders from HMS for host query (sample number + test codes only, no patient data).</summary>
    public string OrderCachePath => Path.Combine(Root, "orders.db");

    public string StatusPath => Path.Combine(Root, "status.json");

    /// <summary>The auto-updater's last run (written by the updater only).</summary>
    public string UpdateStatusPath => Path.Combine(Root, "update-status.json");

    /// <summary>
    /// Downloaded update packages and msiexec logs. Created and protected (SYSTEM + Administrators only) by the
    /// updater itself, never by <see cref="EnsureCreated"/>: the service account must not be able to write here.
    /// </summary>
    public string UpdatesDirectory => Path.Combine(Root, "updates");

    public string LogsDirectory => Path.Combine(Root, "logs");

    public string TraceDirectory => Path.Combine(Root, "trace");

    public string CaptureDirectory => Path.Combine(Root, "capture");

    /// <summary>
    /// Creates the folders and protects the root (see <see cref="ConnectorFolderAcl"/>) when this
    /// process may. Returns null when the root is protected, otherwise the problem to log as an error.
    /// </summary>
    public string? EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(TraceDirectory);
        Directory.CreateDirectory(CaptureDirectory);
        return ConnectorFolderAcl.MayManageFolder() ? ConnectorFolderAcl.Apply(Root) : null;
    }
}
