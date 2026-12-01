using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Astm;
using Tapti.LabConnector.Core.Messages;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Hosting;

namespace Tapti.LabConnector.Service.Images;

/// <summary>
/// Graphs (spec P5). After a result message is stored, finds its graph R records (PNG paths), copies
/// each file from the machine's image share (<c>ImageSharePath</c> from HMS) and queues it in
/// <c>image_outbox</c>; <see cref="Workers.ImageUploadWorker"/> sends it after the result. Runs off the
/// analyzer's path: the ACK never waits for a file. A file still being written is retried
/// <see cref="MaxAttempts"/> times over about 10 seconds; a missing or bad file is logged once and
/// skipped — the result itself is never held back.
/// </summary>
public sealed class GraphImageCollector : BackgroundService
{
    public const int MaxAttempts = 3;
    public const long MaxImageBytes = 2 * 1024 * 1024;
    public const int QueueCapacity = 1000;

    /// <summary>Wait between attempts: 3 attempts span about 10 seconds.</summary>
    public static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(5);

    private readonly ConfigState _config;
    private readonly OutboxStore _outbox;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly TimeSpan _retryDelay;
    private readonly Channel<(Guid MachineId, string RawText)> _queue =
        Channel.CreateBounded<(Guid, string)>(new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly HashSet<Guid> _reportedNoShare = new();

    public GraphImageCollector(ConfigState config, OutboxStore outbox, ILoggerFactory loggers, TimeProvider time)
        : this(config, outbox, loggers, time, DefaultRetryDelay)
    {
    }

    internal GraphImageCollector(ConfigState config, OutboxStore outbox, ILoggerFactory loggers, TimeProvider time, TimeSpan retryDelay)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _outbox = outbox ?? throw new ArgumentNullException(nameof(outbox));
        _logger = (loggers ?? throw new ArgumentNullException(nameof(loggers))).CreateLogger<GraphImageCollector>();
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _retryDelay = retryDelay;
    }

    /// <summary>Called after a new message was stored; never blocks.</summary>
    public void Enqueue(Guid machineId, string rawText)
    {
        ArgumentNullException.ThrowIfNull(rawText);
        if (!_queue.Writer.TryWrite((machineId, rawText)))
        {
            _logger.LogWarning("Too many results are waiting for their graphs; the graphs of one result are skipped (the result itself is sent)");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var (machineId, rawText) in _queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await CollectAsync(machineId, rawText, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // One bad message must not stop graphs for the rest.
                    _logger.LogWarning("The graphs of a result could not be collected: {Reason}. The result itself is sent", ex.Message);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Copies and queues every graph of one message. Returns the number queued.</summary>
    internal async Task<int> CollectAsync(Guid machineId, string rawText, CancellationToken ct)
    {
        var references = AstmImageReferences.Find(rawText);
        if (references.Count == 0)
        {
            return 0;
        }

        var machine = _config.Current?.Machines?.FirstOrDefault(m => m.LabReportMachineID == machineId);
        var machineName = machine?.MachineName ?? machineId.ToString("D");
        var share = machine?.ImageSharePath?.Trim();
        if (string.IsNullOrEmpty(share))
        {
            if (_reportedNoShare.Add(machineId))
            {
                _logger.LogInformation("{Machine} sends graphs, but no image share path is set for it in HMS; graphs are not collected", machineName);
            }
            return 0;
        }

        var hash = MessageHash.Compute(machineId, rawText);
        var queued = 0;
        foreach (var reference in references)
        {
            var path = ResolveUnder(share, reference.RelativePath);
            if (path is null)
            {
                _logger.LogWarning("Graph {Code} of {Machine} names a file outside the image share; skipped", reference.MachineCode, machineName);
                continue;
            }

            var (png, problem) = await ReadWithRetryAsync(path, ct).ConfigureAwait(false);
            if (png is null)
            {
                _logger.LogWarning("Graph {Code} of {Machine} was not copied from {Path}: {Problem}. The result is sent without it",
                    reference.MachineCode, machineName, path, problem);
                continue;
            }

            if (await _outbox.EnqueueImageAsync(hash, reference.MachineCode, png, ct).ConfigureAwait(false))
            {
                queued++;
            }
        }
        return queued;
    }

    /// <summary>The full path of <paramref name="relative"/> under <paramref name="share"/>, or null if it would leave the share.</summary>
    internal static string? ResolveUnder(string share, string relative)
    {
        var root = Path.GetFullPath(share);
        // A drive root ("C:\") already ends with the separator; any other folder gets one.
        if (!Path.EndsInDirectorySeparator(root))
        {
            root += Path.DirectorySeparatorChar;
        }
        var full = Path.GetFullPath(Path.Combine(root, relative));
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && full.Length > root.Length ? full : null;
    }

    private async Task<(byte[]? Png, string Problem)> ReadWithRetryAsync(string path, CancellationToken ct)
    {
        var problem = "the file does not exist";
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                if (File.Exists(path))
                {
                    // ReadWrite sharing: the IPU may still hold the file open while writing it.
                    await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (stream.Length > MaxImageBytes)
                    {
                        return (null, "the file is larger than 2 MB");
                    }
                    var bytes = new byte[stream.Length];
                    await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
                    // Signature first and IEND last: a file the IPU is still writing is retried.
                    if (PngFile.IsComplete(bytes))
                    {
                        return (bytes, string.Empty);
                    }
                    problem = "the file is not a complete PNG image";
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problem = ex.Message;
            }

            if (attempt < MaxAttempts)
            {
                await Task.Delay(_retryDelay, _time, ct).ConfigureAwait(false);
            }
        }
        return (null, $"{problem} (tried {MaxAttempts} times)");
    }
}
