using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace Tapti.LabConnector.Service.Transports;

/// <summary>
/// Listens for one analyzer on a LAN port. A peer other than <c>allowedPeerIp</c> is closed
/// before a single byte is read. Only one connection is live: when the analyzer (IPU)
/// reconnects, the previous connection is closed.
/// </summary>
public sealed class TcpServerTransport : ITransport
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RefusedWarningInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan AcceptWarningInterval = TimeSpan.FromMinutes(1);
    private const int AcceptFailuresBeforeRestart = 5;

    private readonly int _port;
    private readonly IPAddress? _allowedPeer;
    private readonly ILogger _logger;
    private readonly IPAddress _bindAddress;
    private readonly TaskCompletionSource<int> _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TimeProvider _time;
    private readonly Dictionary<IPAddress, DateTimeOffset> _refusedWarnedAt = new();
    private DateTimeOffset? _acceptWarnedAt;

    /// <param name="port">TCP port; 0 picks a free port (tests), see <see cref="Listening"/>.</param>
    /// <param name="allowedPeerIp">The only address allowed to connect; any address when null or empty.</param>
    /// <param name="bindAddress">Local address to listen on; all interfaces when null.</param>
    /// <param name="time">Clock for retry delays and warning rate limits; the system clock when null.</param>
    public TcpServerTransport(int port, string? allowedPeerIp, ILogger logger, IPAddress? bindAddress = null, TimeProvider? time = null)
    {
        if (port is < 0 or > IPEndPoint.MaxPort)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be between 0 and 65535.");
        }
        _port = port;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _bindAddress = bindAddress ?? IPAddress.Any;
        _time = time ?? TimeProvider.System;

        if (!string.IsNullOrWhiteSpace(allowedPeerIp))
        {
            if (!IPAddress.TryParse(allowedPeerIp.Trim(), out var allowed))
            {
                throw new ArgumentException($"'{allowedPeerIp}' is not an IP address.", nameof(allowedPeerIp));
            }
            _allowedPeer = Normalize(allowed);
        }
    }

    /// <summary>Completes with the bound port once the listener is accepting connections.</summary>
    public Task<int> Listening => _listening.Task;

    /// <inheritdoc />
    public event Action<string>? PeerRefused;

    /// <summary>Pause after the n-th accept failure in a row: 1, 2, 4, 8, then 10 seconds.</summary>
    public static TimeSpan AcceptRetryDelay(int consecutiveFailures) =>
        TimeSpan.FromSeconds(Math.Min(10, Math.Pow(2, Math.Max(0, consecutiveFailures - 1))));

    public string Describe() => _allowedPeer is null
        ? $"LAN port {_port} (any computer)"
        : $"LAN port {_port} (only {_allowedPeer})";

    public async Task RunAsync(Func<Stream, string, CancellationToken, Task> onConnection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(onConnection);
        var startFailureLogged = false;

        while (!ct.IsCancellationRequested)
        {
            var listener = new TcpListener(_bindAddress, _port);
            try
            {
                listener.Start();
            }
            catch (SocketException ex)
            {
                listener.Dispose();
                if (!startFailureLogged)
                {
                    var reason = ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                        ? "another program is already using it"
                        : ex.Message;
                    _logger.LogError("Cannot listen on port {Port}: {Reason}. Retrying every 10 seconds", _port, reason);
                    startFailureLogged = true;
                }
                if (!await DelayAsync(RetryDelay, ct).ConfigureAwait(false))
                {
                    return;
                }
                continue;
            }

            var boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            if (_allowedPeer is null)
            {
                _logger.LogInformation("Listening on port {Port}", boundPort);
            }
            else
            {
                _logger.LogInformation("Listening on port {Port} (only {Allowed})", boundPort, _allowedPeer);
            }
            _listening.TrySetResult(boundPort);

            try
            {
                await AcceptLoopAsync(listener, boundPort, onConnection, ct).ConfigureAwait(false);
            }
            finally
            {
                listener.Stop();
                listener.Dispose();
            }
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, int boundPort, Func<Stream, string, CancellationToken, Task> onConnection, CancellationToken ct)
    {
        Connection? current = null;
        var acceptFailures = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (SocketException ex)
                {
                    acceptFailures++;
                    WarnAcceptFailure(boundPort, ex.Message);
                    if (acceptFailures >= AcceptFailuresBeforeRestart)
                    {
                        // The listener itself may be broken (network adapter reset): open a new one.
                        _logger.LogWarning("Port {Port} failed {Count} times in a row; reopening it", boundPort, acceptFailures);
                        return;
                    }
                    if (!await DelayAsync(AcceptRetryDelay(acceptFailures), ct).ConfigureAwait(false))
                    {
                        return;
                    }
                    continue;
                }
                acceptFailures = 0;

                IPAddress remote;
                try
                {
                    remote = Normalize(((IPEndPoint)client.Client.RemoteEndPoint!).Address);
                    if (_allowedPeer is not null && !remote.Equals(_allowedPeer))
                    {
                        WarnRefused(remote, boundPort);
                        // Every refusal (the log warning above is throttled): HMS offers this IP as the analyzer's.
                        PeerRefused?.Invoke(remote.ToString());
                        client.Dispose();
                        continue;
                    }
                    ConfigureSocket(client.Client);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
                {
                    // The peer vanished between accept and set-up.
                    client.Dispose();
                    WarnAcceptFailure(boundPort, ex.Message);
                    continue;
                }

                var previous = current;
                current = new Connection(client, CancellationTokenSource.CreateLinkedTokenSource(ct));
                if (previous is not null)
                {
                    _logger.LogInformation(
                        "New connection from {Ip} on port {Port} replaces the previous one", remote, boundPort);
                    previous.Close();
                }
                current.Run = RunConnectionAsync(current, previous?.Run, remote.ToString(), onConnection);
            }
        }
        finally
        {
            if (current is not null)
            {
                current.Close();
                await current.Run.ConfigureAwait(false);
            }
        }
    }

    private async Task RunConnectionAsync(Connection connection, Task? previous, string peer, Func<Stream, string, CancellationToken, Task> onConnection)
    {
        if (previous is not null)
        {
            // The old connection was closed; let it finish so only one session talks at a time.
            await previous.ConfigureAwait(false);
        }

        try
        {
            if (!connection.Token.IsCancellationRequested)
            {
                await onConnection(connection.Client.GetStream(), peer, connection.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (connection.Token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            _logger.LogInformation("Connection from {Ip} on port {Port} ended: {Reason}", peer, _port, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Connection from {Ip} on port {Port} failed unexpectedly", peer, _port);
        }
        finally
        {
            connection.Close();
            connection.DisposeToken();
        }
    }

    /// <summary>One warning per refused address per 10 minutes, so a scanning PC cannot flood the log.</summary>
    private void WarnRefused(IPAddress remote, int boundPort)
    {
        var now = _time.GetUtcNow();
        if (_refusedWarnedAt.TryGetValue(remote, out var last) && now - last < RefusedWarningInterval)
        {
            _logger.LogDebug("Refused connection from {Ip} on port {Port} again", remote, boundPort);
            return;
        }
        _refusedWarnedAt[remote] = now;
        if (_refusedWarnedAt.Count > 1000)
        {
            foreach (var stale in _refusedWarnedAt.Where(e => now - e.Value >= RefusedWarningInterval).Select(e => e.Key).ToList())
            {
                _refusedWarnedAt.Remove(stale);
            }
        }
        _logger.LogWarning("Refused connection from {Ip} on port {Port}: only {Allowed} is allowed", remote, boundPort, _allowedPeer);
    }

    private void WarnAcceptFailure(int boundPort, string reason)
    {
        var now = _time.GetUtcNow();
        if (_acceptWarnedAt is { } last && now - last < AcceptWarningInterval)
        {
            _logger.LogDebug("A connection attempt on port {Port} failed: {Reason}", boundPort, reason);
            return;
        }
        _acceptWarnedAt = now;
        _logger.LogWarning("A connection attempt on port {Port} failed: {Reason}", boundPort, reason);
    }

    private static void ConfigureSocket(Socket socket)
    {
        socket.NoDelay = true;
        // Notice a pulled cable or a powered-off analyzer instead of waiting forever.
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 60);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, _time, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private sealed class Connection(TcpClient client, CancellationTokenSource cts)
    {
        private readonly object _gate = new();
        private bool _closed;

        public TcpClient Client { get; } = client;

        public CancellationToken Token { get; } = cts.Token;

        public Task Run { get; set; } = Task.CompletedTask;

        public void Close()
        {
            lock (_gate)
            {
                if (_closed)
                {
                    return;
                }
                _closed = true;
                cts.Cancel();
                Client.Dispose();
            }
        }

        /// <summary>Only after <see cref="Close"/>: no later Close touches the token source.</summary>
        public void DisposeToken() => cts.Dispose();
    }
}
