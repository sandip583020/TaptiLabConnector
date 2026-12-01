using System.Globalization;
using Tapti.LabConnector.Core.Astm;

namespace Tapti.LabConnector.Simulator;

/// <param name="ReportType">Sysmex O field 26: <c>Q</c> order follows, <c>Y</c> no order (run default), <c>X</c> do not run.</param>
/// <param name="SampleId">O field 3 sample id, trimmed.</param>
/// <param name="Codes">Ordered test codes (O field 5), empty for Y / X.</param>
public sealed record OrderReplyInfo(string ReportType, string SampleId, IReadOnlyList<string> Codes);

/// <summary>Plays a Sysmex XN-L asking the host for a tube's order (host query) and reading the host's reply.</summary>
public static class QueryClient
{
    public static readonly TimeSpan DefaultReplyTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Sysmex query message: H, Q (<c>rack^position^sampleId(22)^B</c>), L.</summary>
    public static IReadOnlyList<string> BuildQuery(string sampleId, DateTime now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sampleId);
        return new[]
        {
            "H|\\^&|||XN-550^00-23^11001^^^^12345678||||||||E1394-97",
            $"Q|1|1^1^{sampleId.PadLeft(AstmOrderBuilder.SampleIdWidth)}^B||||{now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}",
            "L|1|N",
        };
    }

    /// <summary>
    /// Receives the host's transfer (ENQ, frames, EOT) with the connector's own receiver and returns
    /// the order, or null when nothing complete arrived within <paramref name="timeout"/> or the host
    /// closed the connection.
    /// </summary>
    public static async Task<OrderReplyInfo?> ReceiveOrderAsync(Stream stream, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var receiver = new AstmReceiver(TimeSpan.FromSeconds(30));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var buffer = new byte[1024];
        string? raw = null;
        try
        {
            while (true)
            {
                var count = await stream.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false);
                if (count == 0)
                {
                    return null;
                }
                for (var i = 0; i < count; i++)
                {
                    var actions = new Queue<ReceiverAction>(receiver.OnBytes(buffer.AsSpan(i, 1), DateTime.UtcNow));
                    while (actions.TryDequeue(out var action))
                    {
                        switch (action)
                        {
                            case ReceiverAction.SendByte send:
                                await stream.WriteAsync(new[] { send.Value }, ct).ConfigureAwait(false);
                                await stream.FlushAsync(ct).ConfigureAwait(false);
                                break;
                            case ReceiverAction.MessageReady ready:
                                raw = ready.RawText;
                                foreach (var next in receiver.ConfirmStored())
                                {
                                    actions.Enqueue(next);
                                }
                                break;
                            case ReceiverAction.MessageCompleted completed:
                                raw = completed.RawText;
                                receiver.ConfirmStored();
                                break;
                        }
                    }
                    if (buffer[i] == AstmControl.EOT && raw is not null)
                    {
                        return ParseOrder(raw);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>The O record of a host reply, or null when there is none.</summary>
    public static OrderReplyInfo? ParseOrder(string rawText)
    {
        ArgumentNullException.ThrowIfNull(rawText);
        var order = rawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(r => r.StartsWith("O|", StringComparison.Ordinal));
        if (order is null)
        {
            return null;
        }
        var fields = order.Split('|');
        var id = fields.Length > 2 ? fields[2].Split('^') : [];
        var codes = fields.Length > 4 && fields[4].Length > 0
            ? fields[4].Split('\\').Select(t => t.Split('^')).Where(c => c.Length > 4 && c[4].Length > 0).Select(c => c[4]).ToList()
            : new List<string>();
        return new OrderReplyInfo(
            ReportType: fields.Length > 25 ? fields[25] : string.Empty,
            SampleId: id.Length > 2 ? id[2].Trim() : string.Empty,
            Codes: codes);
    }
}
