using System.Diagnostics;

namespace Tapti.LabConnector.Updater;

/// <summary>Starts a program and waits for its exit code (real: <see cref="ProcessRunner"/>; faked in tests).</summary>
public interface IProcessRunner
{
    /// <returns>The exit code; throws <see cref="TimeoutException"/> when it runs longer than <paramref name="timeout"/>.</returns>
    Task<int> RunAsync(string fileName, string arguments, TimeSpan timeout, CancellationToken ct = default);
}

public sealed class ProcessRunner : IProcessRunner
{
    public async Task<int> RunAsync(string fileName, string arguments, TimeSpan timeout, CancellationToken ct = default)
    {
        using var process = Process.Start(new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException($"{fileName} could not be started.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Not killed: stopping msiexec half-way could leave the connector half-installed.
            throw new TimeoutException($"{Path.GetFileName(fileName)} did not finish within {timeout.TotalMinutes:0} minutes.");
        }
        return process.ExitCode;
    }
}
