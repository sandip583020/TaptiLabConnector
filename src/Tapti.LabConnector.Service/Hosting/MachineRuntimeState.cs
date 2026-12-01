using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Service.Hosting;

/// <summary>
/// Live state of one machine, written by its session and read by the heartbeat and status
/// workers. Thread-safe.
/// </summary>
public sealed class MachineRuntimeState
{
    private readonly object _gate = new();
    private int _connectionId;
    private int _liveConnectionId;
    private bool _analyzerSeen;
    private string? _peerIp;
    private DateTime? _lastMessageAt;
    private DateOnly _countDate;
    private int _countForDate;
    private DateOnly _discardDate;
    private int _discardedForDate;
    private string? _refusedPeerIp;
    private DateTime? _refusedAt;
    private string? _lastProblem;

    public MachineRuntimeState(Guid id, string name, string connectionText)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(connectionText);
        Id = id;
        Name = name;
        ConnectionText = connectionText;
    }

    public Guid Id { get; }

    public string Name { get; }

    public string ConnectionText { get; }

    /// <summary>Records a new connection from the analyzer; returns its id for <see cref="MarkDisconnected"/>.</summary>
    public int MarkConnected(string peer) => MarkLinkOpen(peer, analyzerSeen: true);

    /// <summary>
    /// Records a new open link. A TCP connection is the analyzer itself (<paramref name="analyzerSeen"/>
    /// true); an open COM port is not, until <see cref="MarkAnalyzerSeen"/>.
    /// </summary>
    public int MarkLinkOpen(string peer, bool analyzerSeen)
    {
        lock (_gate)
        {
            _liveConnectionId = ++_connectionId;
            _peerIp = peer;
            _analyzerSeen = analyzerSeen;
            return _liveConnectionId;
        }
    }

    /// <summary>The analyzer sent its first byte on this link.</summary>
    public void MarkAnalyzerSeen(int connectionId)
    {
        lock (_gate)
        {
            if (_liveConnectionId == connectionId)
            {
                _analyzerSeen = true;
            }
        }
    }

    /// <summary>Ends a connection. A late disconnect of an older connection is ignored.</summary>
    public void MarkDisconnected(int connectionId)
    {
        lock (_gate)
        {
            if (_liveConnectionId == connectionId)
            {
                _liveConnectionId = 0;
                _analyzerSeen = false;
            }
        }
    }

    public void RecordMessage(DateTime localNow)
    {
        lock (_gate)
        {
            var today = DateOnly.FromDateTime(localNow);
            if (today != _countDate)
            {
                _countDate = today;
                _countForDate = 0;
            }
            _countForDate++;
            _lastMessageAt = localNow;
            _lastProblem = null; // a stored message proves the link and format work
        }
    }

    /// <summary>A received message could not be kept (counted per day for the status file).</summary>
    public void RecordDiscarded(DateTime localNow)
    {
        lock (_gate)
        {
            var today = DateOnly.FromDateTime(localNow);
            if (today != _discardDate)
            {
                _discardDate = today;
                _discardedForDate = 0;
            }
            _discardedForDate++;
        }
    }

    /// <summary>
    /// The LAN listener refused a connection from <paramref name="peer"/> (not the allowed IP). Kept so
    /// HMS can offer that address as the analyzer's IP; recorded on every refusal, latest wins.
    /// </summary>
    public void RecordRefusedPeer(string peer, DateTime localNow)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(peer);
        lock (_gate)
        {
            _refusedPeerIp = peer;
            _refusedAt = localNow;
        }
    }

    /// <summary>
    /// A setup problem the analyzer's own traffic revealed (e.g. it sends a non-ASTM format), for the
    /// Status tab and HMS. Plain text without patient data; cleared by the next stored message.
    /// </summary>
    public void RecordProblem(string problem)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(problem);
        lock (_gate)
        {
            _lastProblem = problem;
        }
    }

    public MachineStatus Snapshot(DateTime localNow)
    {
        lock (_gate)
        {
            return new MachineStatus
            {
                Id = Id,
                Name = Name,
                ConnectionText = ConnectionText,
                IsConnected = _liveConnectionId != 0 && _analyzerSeen,
                IsLinkOpen = _liveConnectionId != 0,
                PeerIP = _peerIp,
                LastMessageAt = _lastMessageAt,
                MessagesToday = DateOnly.FromDateTime(localNow) == _countDate ? _countForDate : 0,
                DiscardedToday = DateOnly.FromDateTime(localNow) == _discardDate ? _discardedForDate : 0,
                RefusedPeerIP = _refusedPeerIp,
                RefusedAt = _refusedAt,
                LastProblem = _lastProblem,
            };
        }
    }
}
