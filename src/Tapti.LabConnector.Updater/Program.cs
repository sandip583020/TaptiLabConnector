using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Extensions.Logging;
using Tapti.LabConnector.Core;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Updater;

// Tapti Lab Connector Updater. Run by the "Tapti Lab Connector Updater" scheduled task as SYSTEM (daily at
// 03:00 and 10 minutes after boot). Exit code 0 = nothing to do or installed; 1 = the check failed or a
// package was refused (details in logs\updater-.log and update-status.json).

var paths = ConnectorPaths.Default;
Directory.CreateDirectory(paths.LogsDirectory);
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.File(
        Path.Combine(paths.LogsDirectory, "updater-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 30,
        shared: true,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
    .CreateLogger();

// The boot and daily triggers can overlap: only one update at a time on this PC.
using var mutex = new Mutex(initiallyOwned: false, @"Global\TaptiLabConnectorUpdater");
var owned = false;
try
{
    try
    {
        owned = mutex.WaitOne(TimeSpan.Zero);
    }
    catch (AbandonedMutexException)
    {
        owned = true; // the previous run died; this one continues
    }
    if (!owned)
    {
        Log.Information("Another update check is already running; this one stops.");
        return 0;
    }

    var installed = InstalledVersion();
    var pinned = PinnedPublishers.FromAssembly();
    var settingsStore = new ConnectorSettingsStore(paths, new DpapiSecretProtector());
    var settings = settingsStore.Load();
    var key = settingsStore.LoadKey();
    if (string.IsNullOrWhiteSpace(key))
    {
        UpdateStatusFile.Write(paths, new UpdateResult
        {
            CheckedAt = DateTime.Now,
            Outcome = UpdateOutcome.NotPaired,
            InstalledVersion = installed,
            Message = "The connector is not paired with HMS, so updates are not checked.",
        });
        Log.Information("Not paired with HMS; no update check.");
        return 0;
    }

    using var http = new HttpClient(LabCloudClient.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };
    var client = new LabCloudClient(http, () => settings, () => key, installed);
    using var loggerFactory = new SerilogLoggerFactory(Log.Logger);
    var runner = new UpdateRunner(client, new AuthenticodeSignatureVerifier(), new ProcessRunner(), new UpdatesFolderAcl(), paths,
        () => installed, pinned, TimeProvider.System, loggerFactory.CreateLogger<UpdateRunner>());

    var result = await runner.RunAsync();
    return result.Outcome is UpdateOutcome.Failed or UpdateOutcome.Refused ? 1 : 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "The update check failed unexpectedly: {Reason}", ex.Message);
    return 1;
}
finally
{
    if (owned)
    {
        mutex.ReleaseMutex();
    }
    await Log.CloseAndFlushAsync();
}

// The version of the installed connector service (replaced at once by an upgrade, unlike this running
// updater, whose own file may be replaced only after a restart); this program's version when not found.
static string InstalledVersion()
{
    var serviceExe = Path.Combine(AppContext.BaseDirectory, "Tapti.LabConnector.Service.exe");
    if (File.Exists(serviceExe))
    {
        var info = FileVersionInfo.GetVersionInfo(serviceExe);
        if ((info.FileMajorPart | info.FileMinorPart | info.FileBuildPart) != 0)
        {
            return $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}";
        }
    }
    return ConnectorVersion.Current;
}
