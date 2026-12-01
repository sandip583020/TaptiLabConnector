using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tapti.LabConnector.Core.Cloud;

// Connector <-> HMS contract v1 (spec §5). Property names serialize camelCase and must match
// the API DTOs exactly: e.g. LabConnectorID -> "labConnectorID", AllowedPeerIP -> "allowedPeerIP".

public sealed record PairRequest(string PairingCode, string HostName, string OsVersion, string ConnectorVersion);

public sealed record PairResult(Guid LabConnectorID, string ConnectorName, string ConnectorKey, string Status);

public sealed record ConnectorConfig(
    Guid LabConnectorID,
    string ConnectorName,
    string Status,
    string ConfigVersion,
    string? MinimumConnectorVersion,
    List<MachineConfig> Machines);

public sealed record MachineConfig(
    Guid LabReportMachineID,
    string MachineName,
    string? AnalyzerDriver,
    string? Framing,
    string? ConnectionType,
    int? ListenPort,
    string? AllowedPeerIP,
    string? ComPort,
    int? BaudRate,
    int? DataBits,
    string? Parity,
    int? StopBits,
    bool IsOrderQuery = false,
    string? NoOrderAction = null,
    string? ImageSharePath = null)
{
    /// <summary><c>DoNotRun</c>: a tube without an order is not aspirated (Sysmex <c>X</c>).</summary>
    public const string DoNotRunAction = "DoNotRun";

    /// <summary><c>RunDefault</c> (also when missing): the analyzer runs its default tests (Sysmex <c>Y</c>).</summary>
    public const string RunDefaultAction = "RunDefault";

    /// <summary>True only for an explicit <see cref="DoNotRunAction"/>; anything else runs the default tests.</summary>
    public bool DoNotRunWithoutOrder => string.Equals(NoOrderAction, DoNotRunAction, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// <see cref="LocalIPs"/>: this PC's LAN IPv4 addresses (up, non-loopback), the one on an analyzer's
/// subnet first, so HMS can tell the user what to type as the analyzer's Host IP. Optional — an older
/// HMS ignores it.
/// </summary>
public sealed record HeartbeatRequest(string ConnectorVersion, int QueueLength, string? LastError, List<MachineHeartbeat> Machines, List<string>? LocalIPs = null);

/// <summary>
/// One machine's link state. <see cref="RefusedPeerIP"/>/<see cref="RefusedAt"/> (local time, like
/// <see cref="LastMessageAt"/>): the last address the LAN listener refused, so HMS can offer it as the
/// analyzer's IP. <see cref="LastProblem"/>: a setup problem seen on the link (e.g. the analyzer sends
/// a non-ASTM format), no patient data. Optional — an older HMS ignores them.
/// </summary>
public sealed record MachineHeartbeat(
    Guid LabReportMachineID,
    bool IsConnected,
    DateTime? LastMessageAt,
    string? RefusedPeerIP = null,
    DateTime? RefusedAt = null,
    string? LastProblem = null);

public sealed record HeartbeatResult(string Status, string ConfigVersion, string? MinimumConnectorVersion);

public sealed record ResultsRequest(List<ResultItem> Items);

public sealed record ResultItem(string MessageHash, Guid LabReportMachineID, DateTime LabReceivedAt, string RawText);

public sealed record ResultsResponse(List<ResultItemOutcome> Items);

public sealed record ResultItemOutcome(string MessageHash, string Outcome, string? Message);

/// <summary>
/// <c>GET LabConnector/Orders?since=</c>: orders changed after <c>since</c> (ticks) for this connector's
/// order-query machines. At most <see cref="LabConnectorOrdersPage.PageCap"/> orders per page; a full
/// page means more follow. <see cref="ServerTicks"/> is the next <c>since</c>. No patient identifiers.
/// </summary>
public sealed record LabConnectorOrdersPage(long ServerTicks, List<LabConnectorOrder> Orders)
{
    public const int PageCap = 2000;
}

/// <summary>
/// One tube's order for one machine; <see cref="Cancelled"/> tells the cache to drop it.
/// <see cref="ExpiresAt"/> (HMS local time): the order is no longer valid after it; null when HMS does
/// not send one (the cache then keeps it 48 hours from first receipt).
/// </summary>
public sealed record LabConnectorOrder(string SampleNo, Guid LabReportMachineID, List<string> Codes, bool Cancelled, DateTime? ExpiresAt = null);

/// <summary><c>POST LabConnector/Images</c> answer: <c>Accepted</c> or <c>Duplicate</c>.</summary>
public sealed record ImageUploadResult(string Outcome);

/// <summary>The API's standard <c>ApiResponse&lt;T&gt; { success, message, data }</c>.</summary>
public sealed record ApiEnvelope<T>(bool Success, string? Message, T? Data);

public static class CloudContracts
{
    /// <summary>camelCase out, case-insensitive in, times as local wall clock without offset.</summary>
    public static JsonSerializerOptions CloudJson { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
        };
        options.Converters.Add(new LocalDateTimeConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}

/// <summary>
/// Writes <c>yyyy-MM-ddTHH:mm:ss</c> in local wall-clock time (HMS stores IST wall clock in
/// <c>timestamp without time zone</c>; a UTC value would be filed 5h30m off). UTC inputs are
/// converted to local first. Reads any ISO-8601 value; offsets are converted to local time.
/// </summary>
internal sealed class LocalDateTimeConverter : JsonConverter<DateTime>
{
    private const string Format = "yyyy-MM-ddTHH:mm:ss";

    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.GetDateTime();
        return value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value;
    }

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
    {
        var local = value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value;
        writer.WriteStringValue(local.ToString(Format, CultureInfo.InvariantCulture));
    }
}
