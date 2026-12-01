using System.Globalization;
using System.Net.Sockets;

namespace Tapti.LabConnector.Simulator;

/// <summary>
/// <c>simulator --host 127.0.0.1 --port 5000 --file samples\xn550-cbc.astm [--frame-size 240] [--repeat 1] [--corrupt-checksum-once]</c>,
/// or host query: <c>simulator --port 5000 --query 2611300042</c> (sends a Sysmex Q message, waits for the
/// host's order transfer, prints the report type and the codes).
/// Exit codes: 0 sent (query: reply received), 1 bad arguments or connection failure, 2 NAK limit, 3 timeout. One-line reason.
/// </summary>
public static class SimulatorCommand
{
    public const string Usage =
        "Usage: Tapti.LabConnector.Simulator --port <port> --file <sample.astm> [--host 127.0.0.1] [--frame-size 240] [--repeat 1] [--corrupt-checksum-once]" +
        "\n       Tapti.LabConnector.Simulator --port <port> --query <sampleId> [--host 127.0.0.1]";

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (!TryParse(args, out var options, out var problem))
        {
            await error.WriteLineAsync(problem).ConfigureAwait(false);
            await error.WriteLineAsync(Usage).ConfigureAwait(false);
            return 1;
        }

        if (options.QuerySampleId is { } sampleId)
        {
            return await RunQueryAsync(options, sampleId, output, error, ct).ConfigureAwait(false);
        }

        IReadOnlyList<string> records;
        try
        {
            records = SampleFile.ReadRecords(options.File);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync($"Cannot read {options.File}: {ex.Message}").ConfigureAwait(false);
            return 1;
        }
        if (records.Count == 0)
        {
            await error.WriteLineAsync($"{options.File} contains no records").ConfigureAwait(false);
            return 1;
        }

        var name = Path.GetFileName(options.File);
        using var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(options.Host, options.Port, ct).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            await error.WriteLineAsync($"Cannot connect to {options.Host}:{options.Port}: {ex.Message}").ConfigureAwait(false);
            return 1;
        }

        var stream = client.GetStream();
        var analyzerOptions = new AnalyzerOptions(options.FrameSize, options.CorruptChecksumOnce);
        for (var copy = 1; copy <= options.Repeat; copy++)
        {
            // Corrupt only the first copy's first frame.
            var result = await AnalyzerClient.SendAsync(stream, records, analyzerOptions with { CorruptChecksumOnce = options.CorruptChecksumOnce && copy == 1 }, ct).ConfigureAwait(false);
            if (result.Outcome != SendOutcome.Sent)
            {
                await error.WriteLineAsync($"{name} copy {copy} of {options.Repeat} failed: {result.Message}").ConfigureAwait(false);
                return result.Outcome switch
                {
                    SendOutcome.NakLimit => 2,
                    SendOutcome.Timeout => 3,
                    _ => 1,
                };
            }
            await output.WriteLineAsync($"{name} copy {copy} of {options.Repeat}: {result.Message}").ConfigureAwait(false);
        }
        return 0;
    }

    /// <summary>Host query: ask for <paramref name="sampleId"/>'s order and print the host's answer.</summary>
    private static async Task<int> RunQueryAsync(Options options, string sampleId, TextWriter output, TextWriter error, CancellationToken ct)
    {
        using var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(options.Host, options.Port, ct).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            await error.WriteLineAsync($"Cannot connect to {options.Host}:{options.Port}: {ex.Message}").ConfigureAwait(false);
            return 1;
        }

        var stream = client.GetStream();
        var sent = await AnalyzerClient.SendAsync(stream, QueryClient.BuildQuery(sampleId, DateTime.Now), new AnalyzerOptions(), ct).ConfigureAwait(false);
        if (sent.Outcome != SendOutcome.Sent)
        {
            await error.WriteLineAsync($"Query for {sampleId} failed: {sent.Message}").ConfigureAwait(false);
            return sent.Outcome switch
            {
                SendOutcome.NakLimit => 2,
                SendOutcome.Timeout => 3,
                _ => 1,
            };
        }

        var reply = await QueryClient.ReceiveOrderAsync(stream, QueryClient.DefaultReplyTimeout, ct).ConfigureAwait(false);
        if (reply is null)
        {
            await error.WriteLineAsync($"No order reply from the host for {sampleId} within {QueryClient.DefaultReplyTimeout.TotalSeconds:0} s").ConfigureAwait(false);
            return 3;
        }

        var meaning = reply.ReportType switch
        {
            "Q" => "order",
            "Y" => "no order, the analyzer runs its default tests",
            "X" => "no order, do not run the tube",
            _ => "unknown report type",
        };
        var codes = reply.Codes.Count > 0 ? " - " + string.Join(", ", reply.Codes) : string.Empty;
        await output.WriteLineAsync($"Sample {reply.SampleId}: report type {reply.ReportType} ({meaning}){codes}").ConfigureAwait(false);
        return 0;
    }

    private sealed record Options(string Host, int Port, string File, int FrameSize, int Repeat, bool CorruptChecksumOnce, string? QuerySampleId = null);

    private static bool TryParse(string[] args, out Options options, out string problem)
    {
        options = new Options("127.0.0.1", 0, string.Empty, 240, 1, false);
        problem = string.Empty;
        string? host = null, port = null, file = null, frameSize = null, repeat = null, query = null;
        var corrupt = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--corrupt-checksum-once", StringComparison.OrdinalIgnoreCase))
            {
                corrupt = true;
                continue;
            }
            if (i + 1 >= args.Length)
            {
                problem = $"Missing value after {arg}";
                return false;
            }
            var value = args[++i];
            switch (arg.ToLowerInvariant())
            {
                case "--host": host = value; break;
                case "--port": port = value; break;
                case "--file": file = value; break;
                case "--frame-size": frameSize = value; break;
                case "--repeat": repeat = value; break;
                case "--query": query = value; break;
                default:
                    problem = $"Unknown option {arg}";
                    return false;
            }
        }

        if (query is not null)
        {
            if (file is not null)
            {
                problem = "Use either --file or --query, not both";
                return false;
            }
            var sampleId = query.Trim();
            if (sampleId.Length is 0 or > 22 || sampleId.IndexOfAny(['|', '\\', '^', '&']) >= 0)
            {
                problem = $"--query must be a sample id of 1 to 22 characters without | \\ ^ & (got '{query}')";
                return false;
            }
            query = sampleId;
        }
        if (port is null || (file is null && query is null))
        {
            problem = "--port and --file (or --query) are required";
            return false;
        }
        if (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var portNumber) || portNumber is < 1 or > 65535)
        {
            problem = $"--port must be a number from 1 to 65535 (got '{port}')";
            return false;
        }
        var frameChars = 240;
        if (frameSize is not null && (!int.TryParse(frameSize, NumberStyles.None, CultureInfo.InvariantCulture, out frameChars) || frameChars is < 1 or > 240))
        {
            problem = $"--frame-size must be from 1 to 240 (got '{frameSize}')";
            return false;
        }
        var copies = 1;
        if (repeat is not null && (!int.TryParse(repeat, NumberStyles.None, CultureInfo.InvariantCulture, out copies) || copies < 1))
        {
            problem = $"--repeat must be 1 or more (got '{repeat}')";
            return false;
        }
        if (query is not null)
        {
            options = new Options(host ?? "127.0.0.1", portNumber, string.Empty, frameChars, copies, corrupt, query);
            return true;
        }
        if (!File.Exists(file))
        {
            problem = $"File not found: {file}";
            return false;
        }

        options = new Options(host ?? "127.0.0.1", portNumber, file!, frameChars, copies, corrupt);
        return true;
    }
}
