using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;
using Tapti.LabConnector.Core;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Hosting;
using Tapti.LabConnector.Service.Images;
using Tapti.LabConnector.Service.Sessions;
using Tapti.LabConnector.Service.Transports;
using Tapti.LabConnector.Service.Workers;

// --console: run interactively (development) and also log to the console window.
var runInConsole = args.Contains("--console", StringComparer.OrdinalIgnoreCase);
var hostArgs = args.Where(a => !string.Equals(a, "--console", StringComparison.OrdinalIgnoreCase)).ToArray();

var paths = ConnectorPaths.Default;

var logConfig = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
    .MinimumLevel.Override("System.Net.Http", LogEventLevel.Warning)
    .WriteTo.File(
        Path.Combine(paths.LogsDirectory, "connector-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 14,
        shared: true, // the Settings app tails the current file
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss} [{Level:u3}] {Message:lj}{NewLine}{Exception}");
if (runInConsole)
{
    logConfig = logConfig.WriteTo.Console(outputTemplate: "{Timestamp:HH:mm:ss} [{Level:u3}] {Message:lj}{NewLine}{Exception}");
}
Log.Logger = logConfig.CreateLogger();

try
{
    if (paths.EnsureCreated() is { } folderProblem)
    {
        Log.Error("{Problem}", folderProblem);
    }

    ISecretProtector protector = new DpapiSecretProtector();
    var settingsStore = new ConnectorSettingsStore(paths, protector);
    var settings = settingsStore.Load();
    var key = settingsStore.LoadKey();

    var builder = Host.CreateApplicationBuilder(hostArgs);
    builder.Services.AddWindowsService(options => options.ServiceName = "TaptiLabConnector");
    builder.Services.AddSerilog();
    // A worker that fails stops the host; the exit code below then tells the service manager to restart it.
    builder.Services.Configure<HostOptions>(o => o.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost);

    builder.Services.AddSingleton(paths);
    builder.Services.AddSingleton(protector);
    builder.Services.AddSingleton(settings);
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddSingleton(sp => new ConnectorRuntime(settings, hasKey: !string.IsNullOrWhiteSpace(key), sp.GetRequiredService<TimeProvider>()));
    builder.Services.AddSingleton<OutboxStore>();
    builder.Services.AddSingleton<GraphImageCollector>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<GraphImageCollector>());
    builder.Services.AddSingleton<IMessageSink, OutboxSink>();
    builder.Services.AddSingleton<OrderCacheStore>();
    builder.Services.AddSingleton<IHostQueryResponder, QueryResponder>();
    builder.Services.AddSingleton<ConfigState>();
    builder.Services.AddSingleton<ConfigCache>();
    builder.Services.AddSingleton<MachineRuntimeRegistry>();
    builder.Services.AddSingleton(new MessageTrace(paths, settings.TraceEnabled));
    builder.Services.AddSingleton<ITransportFactory>(new TransportFactory());

    // One HttpClient for the process; the handler recycles connections every 5 minutes.
    builder.Services.AddSingleton(_ => new HttpClient(LabCloudClient.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan });
    builder.Services.AddSingleton<ILabCloudApi>(sp => new LabCloudClient(
        sp.GetRequiredService<HttpClient>(), () => settings, () => key, ConnectorVersion.Current));

    builder.Services.AddSingleton<ConfigSyncWorker>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ConfigSyncWorker>());
    builder.Services.AddHostedService<HeartbeatWorker>();
    builder.Services.AddHostedService<UploadWorker>();
    builder.Services.AddHostedService<PurgeWorker>();
    builder.Services.AddHostedService<OrderSyncWorker>();
    builder.Services.AddHostedService<ImageUploadWorker>();
    builder.Services.AddHostedService<StatusWorker>();
    builder.Services.AddHostedService<MachineHost>();

    using var host = builder.Build();
    var runtime = host.Services.GetRequiredService<ConnectorRuntime>();
    host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Tapti.LabConnector").LogInformation(
        "Tapti Lab Connector {Version} starting: mode {Mode}, server {Server}, hospital code {HospitalCode}, connector {ConnectorId}",
        ConnectorVersion.Current,
        runtime.Mode,
        settings.ServerAddress ?? "(not set)",
        settings.HospitalCode ?? "(not set)",
        settings.LabConnectorID?.ToString("D") ?? "(not paired)");

    // Resolved before RunAsync: RunAsync disposes the host, and the service provider with it.
    var hostedServices = host.Services.GetServices<IHostedService>().ToList();

    await host.RunAsync();

    var exitCode = HostExit.CodeFor(hostedServices);
    if (exitCode != 0)
    {
        Log.Error("Tapti Lab Connector stopped because a background task failed; Windows will restart the service");
    }
    Environment.ExitCode = exitCode;
    return exitCode;
}
catch (Exception ex)
{
    Log.Fatal(ex, "Tapti Lab Connector stopped because of an unexpected error");
    Environment.ExitCode = 1;
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}
