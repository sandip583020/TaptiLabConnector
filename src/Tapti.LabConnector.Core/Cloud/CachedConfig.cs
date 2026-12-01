namespace Tapti.LabConnector.Core.Cloud;

/// <summary>
/// Contents of <c>config.json</c>: the last configuration received from HMS and when it was saved
/// (local time). Written by the service, read by the service at start and by the Settings app.
/// </summary>
public sealed record CachedConfig(DateTime SavedAt, ConnectorConfig Config);
