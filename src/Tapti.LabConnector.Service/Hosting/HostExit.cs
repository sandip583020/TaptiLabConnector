using Microsoft.Extensions.Hosting;

namespace Tapti.LabConnector.Service.Hosting;

/// <summary>
/// The process exit code after the host stops: 1 when a background service ended with an error,
/// so the Windows service manager sees a failure and its recovery settings restart the service.
/// </summary>
public static class HostExit
{
    public static int CodeFor(IEnumerable<IHostedService> services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.OfType<BackgroundService>().Any(s => s.ExecuteTask is { IsFaulted: true }) ? 1 : 0;
    }
}
