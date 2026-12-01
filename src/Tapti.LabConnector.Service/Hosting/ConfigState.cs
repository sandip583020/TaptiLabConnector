using Tapti.LabConnector.Core.Cloud;

namespace Tapti.LabConnector.Service.Hosting;

/// <summary>The latest configuration received from HMS (singleton). Null until the first fetch.</summary>
public sealed class ConfigState
{
    private ConnectorConfig? _current;

    public ConnectorConfig? Current => Volatile.Read(ref _current);

    /// <summary>Raised after every <see cref="Update"/>; handlers must be quick and must not throw.</summary>
    public event Action? Changed;

    public void Update(ConnectorConfig? config)
    {
        Volatile.Write(ref _current, config);
        Changed?.Invoke();
    }
}
