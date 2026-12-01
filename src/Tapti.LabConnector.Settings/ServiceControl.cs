using System.ServiceProcess;

namespace Tapti.LabConnector.Settings;

/// <summary>Starts / restarts the Windows service (the app runs elevated). Returns null on success, else the reason.</summary>
internal static class ServiceControl
{
    public const string ServiceName = "TaptiLabConnector";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    public static Task<string?> RestartAsync() => Task.Run(() => Run(restart: true));

    public static Task<string?> StartAsync() => Task.Run(() => Run(restart: false));

    private static string? Run(bool restart)
    {
        try
        {
            using var service = new ServiceController(ServiceName);
            service.Refresh();
            if (restart && service.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending or ServiceControllerStatus.Paused)
            {
                service.Stop();
                service.WaitForStatus(ServiceControllerStatus.Stopped, Wait);
            }
            service.Refresh();
            if (service.Status != ServiceControllerStatus.Running)
            {
                service.Start();
                service.WaitForStatus(ServiceControllerStatus.Running, Wait);
            }
            return null;
        }
        catch (InvalidOperationException ex) when (ex.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 1060 })
        {
            return "The Tapti Lab Connector service is not installed on this PC. Run the connector installer again.";
        }
        catch (InvalidOperationException ex)
        {
            return $"The Tapti Lab Connector service could not be started: {ex.InnerException?.Message ?? ex.Message}";
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            return "The Tapti Lab Connector service did not start within 30 seconds. See the Live log tab (Connector log) for the reason.";
        }
    }
}
