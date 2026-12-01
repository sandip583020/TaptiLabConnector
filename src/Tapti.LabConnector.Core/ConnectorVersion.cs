namespace Tapti.LabConnector.Core;

/// <summary>The connector version sent to HMS (<c>X-Lab-Connector-Version</c>) and shown in status (service and Settings app).</summary>
public static class ConnectorVersion
{
    /// <summary>Major.Minor.Build of this assembly (Directory.Build.props <c>Version</c>), e.g. <c>1.0.0</c>.</summary>
    public static string Current { get; } = typeof(ConnectorVersion).Assembly.GetName().Version is { } v
        ? $"{v.Major}.{v.Minor}.{v.Build}"
        : "0.0.0";
}
