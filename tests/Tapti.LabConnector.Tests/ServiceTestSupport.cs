using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Service.Sessions;

namespace Tapti.LabConnector.Tests;

/// <summary>
/// In-memory analyzer link: the test feeds bytes the session reads, and every byte the session
/// writes is recorded synchronously (so "was the ACK written yet?" has a deterministic answer).
/// </summary>
internal sealed class DuplexTestStream : Stream
{
    private readonly Channel<byte[]> _input = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<byte> _output = Channel.CreateUnbounded<byte>();
    private readonly List<byte> _written = new();
    private byte[] _leftover = [];
    private int _leftoverOffset;

    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(10);

    public void Feed(byte[] data) => _input.Writer.TryWrite(data.ToArray());

    public void Feed(byte data) => Feed(new[] { data });

    public void CompleteInput() => _input.Writer.TryComplete();

    public int WrittenCount
    {
        get
        {
            lock (_written)
            {
                return _written.Count;
            }
        }
    }

    public async Task<byte> NextWrittenAsync()
    {
        using var timeout = new CancellationTokenSource(DefaultWait);
        return await _output.Reader.ReadAsync(timeout.Token);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_leftoverOffset >= _leftover.Length)
        {
            if (!await _input.Reader.WaitToReadAsync(cancellationToken) || !_input.Reader.TryRead(out var next))
            {
                return 0;
            }
            _leftover = next;
            _leftoverOffset = 0;
        }

        var count = Math.Min(buffer.Length, _leftover.Length - _leftoverOffset);
        _leftover.AsMemory(_leftoverOffset, count).CopyTo(buffer);
        _leftoverOffset += count;
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Record(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Record(buffer.AsSpan(offset, count));
        return Task.CompletedTask;
    }

    public override void Write(byte[] buffer, int offset, int count) => Record(buffer.AsSpan(offset, count));

    private void Record(ReadOnlySpan<byte> data)
    {
        lock (_written)
        {
            foreach (var b in data)
            {
                _written.Add(b);
                _output.Writer.TryWrite(b);
            }
        }
    }

    public override void Flush()
    {
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>Captures log lines so tests can assert what a lab admin would read.</summary>
internal sealed class ListLogger : ILogger, ILoggerFactory, ILoggerProvider
{
    public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

    public IEnumerable<string> Messages(LogLevel level) => Entries.Where(e => e.Level == level).Select(e => e.Message);

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Enqueue((logLevel, formatter(state, exception)));

    public ILogger CreateLogger(string categoryName) => this;

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }
}

internal sealed class RecordingSink : IMessageSink
{
    public ConcurrentQueue<(Guid MachineId, string RawText, DateTime LabReceivedAt)> Stored { get; } = new();

    public TaskCompletionSource FirstStored { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>When true, every store reports "already stored" (duplicate).</summary>
    public bool ReportDuplicate { get; set; }

    public Task<bool> StoreAsync(Guid machineId, string rawText, DateTime labReceivedAt, CancellationToken ct)
    {
        Stored.Enqueue((machineId, rawText, labReceivedAt));
        FirstStored.TrySetResult();
        return Task.FromResult(!ReportDuplicate);
    }
}

/// <summary>Blocks inside StoreAsync until the test releases it.</summary>
internal sealed class BlockingSink : IMessageSink
{
    /// <summary>Simulates a store that ignores cancellation (e.g. stuck disk I/O).</summary>
    public bool IgnoreCancellation { get; init; }

    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<string> Stored { get; } = new();

    public async Task<bool> StoreAsync(Guid machineId, string rawText, DateTime labReceivedAt, CancellationToken ct)
    {
        Entered.TrySetResult();
        await (IgnoreCancellation ? Release.Task : Release.Task.WaitAsync(ct));
        lock (Stored)
        {
            Stored.Add(rawText);
        }
        return true;
    }
}

/// <summary>Throws for the first <c>failures</c> calls, then stores.</summary>
internal sealed class FlakySink(int failures) : IMessageSink
{
    private int _calls;

    public int Calls => _calls;

    public ConcurrentQueue<string> Stored { get; } = new();

    public Task<bool> StoreAsync(Guid machineId, string rawText, DateTime labReceivedAt, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _calls) <= failures)
        {
            throw new IOException("disk full");
        }
        Stored.Enqueue(rawText);
        return Task.FromResult(true);
    }
}

internal static class NetTestHelpers
{
    public static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);

    /// <summary>Reads one byte; -1 when the peer closed or reset the connection.</summary>
    public static async Task<int> ReadByteOrClosedAsync(Stream stream)
    {
        var buffer = new byte[1];
        using var timeout = new CancellationTokenSource(Generous);
        try
        {
            var n = await stream.ReadAsync(buffer, timeout.Token);
            return n == 0 ? -1 : buffer[0];
        }
        catch (IOException)
        {
            return -1;
        }
        catch (SocketException)
        {
            return -1;
        }
    }

    public static async Task<byte> ReadByteAsync(Stream stream)
    {
        var b = await ReadByteOrClosedAsync(stream);
        if (b < 0)
        {
            throw new InvalidOperationException("Connection closed while waiting for a byte.");
        }
        return (byte)b;
    }

    public static int FreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>Connects, retrying while the listener is still starting.</summary>
    public static async Task<TcpClient> ConnectWithRetryAsync(int port)
    {
        var deadline = DateTime.UtcNow + Generous;
        while (true)
        {
            var client = new TcpClient();
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                return client;
            }
            catch (SocketException) when (DateTime.UtcNow < deadline)
            {
                client.Dispose();
                await Task.Delay(50);
            }
        }
    }

    public static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Generous;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until {what}.");
            }
            await Task.Delay(20);
        }
    }
}
