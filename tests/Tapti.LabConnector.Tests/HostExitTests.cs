using Microsoft.Extensions.Hosting;
using Tapti.LabConnector.Service.Hosting;

namespace Tapti.LabConnector.Tests;

public sealed class HostExitTests
{
    [Fact]
    public async Task ExitCode_FaultedBackgroundService_One()
    {
        using var healthy = new IdleService();
        using var broken = new FailingService();
        await healthy.StartAsync(CancellationToken.None);
        await broken.StartAsync(CancellationToken.None);
        broken.Fail.SetResult();
        await NetTestHelpers.WaitUntilAsync(() => broken.ExecuteTask!.IsCompleted, "the failing service stops");

        HostExit.CodeFor([healthy]).Should().Be(0);
        HostExit.CodeFor([healthy, broken]).Should().Be(1, "the service manager must see a failure and restart the service");

        await healthy.StopAsync(CancellationToken.None);
    }

    private sealed class IdleService : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.Delay(Timeout.Infinite, stoppingToken);
    }

    /// <summary>Fails only when told to, after StartAsync returned (as a real worker bug would).</summary>
    private sealed class FailingService : BackgroundService
    {
        public TaskCompletionSource Fail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Fail.Task;
            throw new InvalidOperationException("worker bug");
        }
    }
}
