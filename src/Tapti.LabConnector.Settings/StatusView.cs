using System.Globalization;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Settings;

public sealed record MachineRowView(
    string Name,
    string ConnectionText,
    bool IsConnected,
    string ConnectedText,
    string PeerIP,
    string LastMessageText,
    string TodayText,
    string? ProblemText = null);

/// <summary>The Status tab's texts, from <c>status.json</c> (written by the service every 10 s).</summary>
public sealed record StatusView(
    bool IsServiceRunning,
    string ServiceText,
    string ModeText,
    string HmsText,
    string QueueText,
    string? ErrorText,
    string? UnreadableText,
    IReadOnlyList<MachineRowView> Machines)
{
    /// <summary>A status older than this means the service stopped writing it.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(30);

    public const string NotRunningText = "Service is not running";
    public const string UnreadableSupportText = "Some stored results could not be read and were not sent — contact Tapti support";

    private const string Dash = "—";

    public static StatusView From(ConnectorStatus? status, DateTime now)
    {
        if (status is null || now - status.UpdatedAt > StaleAfter)
        {
            return new StatusView(false, NotRunningText, Dash, Dash, Dash, null, null, Array.Empty<MachineRowView>());
        }

        var hms = status.IsHmsReachable
            ? $"Reachable — last contact {Time(status.LastHmsContactAt, now)}"
            : status.LastHmsContactAt is { } last ? $"Not reachable — last contact {Time(last, now)}" : "Not reachable — never contacted";

        return new StatusView(
            true,
            $"Service running (version {status.ServiceVersion})",
            DescribeMode(status),
            status.Mode is ConnectorMode.Paired or ConnectorMode.Revoked ? hms : Dash,
            status.QueueLength == 1 ? "1 result waiting to be sent" : $"{status.QueueLength} results waiting to be sent",
            string.IsNullOrWhiteSpace(status.LastError) ? null : status.LastError,
            status.UnreadableResultCount > 0 ? $"{status.UnreadableResultCount} stored results: {UnreadableSupportText}" : null,
            status.Machines.Select(m => new MachineRowView(
                m.Name,
                m.ConnectionText,
                m.IsConnected,
                m.IsConnected ? "Connected" : m.IsLinkOpen ? "Port open, waiting for analyzer" : "Not connected",
                string.IsNullOrWhiteSpace(m.PeerIP) ? Dash : m.PeerIP,
                m.LastMessageAt is { } at ? Time(at, now) : Dash,
                m.MessagesToday.ToString(CultureInfo.InvariantCulture),
                string.IsNullOrWhiteSpace(m.LastProblem) ? null : m.LastProblem)).ToList());
    }

    private static string DescribeMode(ConnectorStatus status) => status.Mode switch
    {
        ConnectorMode.CaptureOnly => "Capture-only mode: messages are saved to files and not sent to HMS",
        ConnectorMode.NotPaired => "Not paired — pair this connector on the Connection tab",
        ConnectorMode.Revoked => "Revoked in HMS — pair again",
        _ when string.Equals(status.ConnectorStatusFromHms, "Active", StringComparison.OrdinalIgnoreCase) => "Connected to HMS",
        _ when string.Equals(status.ConnectorStatusFromHms, "WaitingForApproval", StringComparison.OrdinalIgnoreCase) => "Waiting for approval in HMS",
        _ => "Paired — waiting for HMS",
    };

    /// <summary>Time of day for today, date and time for an earlier day.</summary>
    private static string Time(DateTime? value, DateTime now) =>
        value is { } v ? v.ToString(v.Date == now.Date ? "HH:mm:ss" : "dd-MM-yyyy HH:mm:ss", CultureInfo.InvariantCulture) : Dash;
}
