using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Service.Hosting;

/// <summary>
/// What the service knows about its link to HMS right now (singleton shared by the workers and
/// written to <c>status.json</c>). Thread-safe. Settings do not change while the service runs —
/// the Settings app restarts the service after pairing — so "revoked" lasts until that restart.
/// </summary>
public sealed class ConnectorRuntime
{
    public const string RevokedMessage = "Disconnected from the hospital: this connector was revoked in HMS — pair again in Tapti Lab Connector Settings";
    public const string WaitingForApprovalMessage = "Waiting for approval in HMS: ask the HMS admin to approve this connector (results are kept and sent after approval)";

    private readonly object _gate = new();
    private readonly ConnectorSettings _settings;
    private readonly bool _hasKey;
    private readonly TimeProvider _time;

    private bool _revoked;
    private bool _waitingForApproval;
    private bool _isHmsReachable;
    private DateTime? _lastHmsContactAt;
    private string? _lastError;
    private bool _lastErrorIsNoAnswer;
    private string? _hmsStatus;
    private int _unreadableResultCount;
    private int _heartbeatSequence;
    private TaskCompletionSource _heartbeat = NewSignal();

    public ConnectorRuntime(ConnectorSettings settings, bool hasKey, TimeProvider time)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _hasKey = hasKey;
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    public Guid? LabConnectorID => _settings.LabConnectorID;

    /// <summary>Paired with a key and not in capture-only mode: the only mode that talks to HMS.</summary>
    public bool IsPaired => !_settings.CaptureOnly && _settings.LabConnectorID is not null && _hasKey;

    /// <summary>True when the workers may call HMS.</summary>
    public bool CanCallHms => IsPaired && !IsRevoked;

    public ConnectorMode Mode
    {
        get
        {
            if (_settings.CaptureOnly)
            {
                return ConnectorMode.CaptureOnly;
            }
            if (!IsPaired)
            {
                return ConnectorMode.NotPaired;
            }
            return IsRevoked ? ConnectorMode.Revoked : ConnectorMode.Paired;
        }
    }

    public bool IsRevoked
    {
        get
        {
            lock (_gate)
            {
                return _revoked;
            }
        }
    }

    public bool IsWaitingForApproval
    {
        get
        {
            lock (_gate)
            {
                return _waitingForApproval;
            }
        }
    }

    public bool IsHmsReachable
    {
        get
        {
            lock (_gate)
            {
                return _isHmsReachable;
            }
        }
    }

    public DateTime? LastHmsContactAt
    {
        get
        {
            lock (_gate)
            {
                return _lastHmsContactAt;
            }
        }
    }

    /// <summary>The most important current problem for the lab admin, or null when all is well.</summary>
    public string? LastError
    {
        get
        {
            lock (_gate)
            {
                if (_revoked)
                {
                    return RevokedMessage;
                }
                return _lastError ?? (_waitingForApproval ? WaitingForApprovalMessage : null);
            }
        }
    }

    /// <summary>Status last reported by HMS (<c>WaitingForApproval</c>, <c>Active</c>, <c>Revoked</c>).</summary>
    public string? HmsStatus
    {
        get
        {
            lock (_gate)
            {
                return _hmsStatus;
            }
        }
    }

    public int UnreadableResultCount
    {
        get
        {
            lock (_gate)
            {
                return _unreadableResultCount;
            }
        }
    }

    /// <summary>Increments on every successful heartbeat; uploads waiting for approval retry once per step.</summary>
    public int HeartbeatSequence
    {
        get
        {
            lock (_gate)
            {
                return _heartbeatSequence;
            }
        }
    }

    /// <summary>HMS answered (any HTTP status): it is reachable, and a "cannot reach" error is over.</summary>
    public void RecordHmsAnswer()
    {
        lock (_gate)
        {
            MarkAnswered();
        }
    }

    /// <summary>No answer from HMS (DNS, TCP, TLS, timeout).</summary>
    public void RecordNoAnswer(string? message)
    {
        lock (_gate)
        {
            _isHmsReachable = false;
            _lastError = message;
            _lastErrorIsNoAnswer = true;
        }
    }

    public void SetLastError(string? message)
    {
        lock (_gate)
        {
            _lastError = message;
            _lastErrorIsNoAnswer = false;
        }
    }

    /// <summary>Raised once, when the connector first learns it was revoked. Handlers must not throw.</summary>
    public event Action? Revoked;

    public void MarkRevoked()
    {
        bool raise;
        lock (_gate)
        {
            raise = !_revoked;
            _revoked = true;
            _hmsStatus = "Revoked";
        }
        if (raise)
        {
            Revoked?.Invoke();
        }
    }

    public void MarkWaitingForApproval()
    {
        lock (_gate)
        {
            _waitingForApproval = true;
            _hmsStatus = "WaitingForApproval";
        }
    }

    /// <summary>The connector status HMS reported in Config or Heartbeat.</summary>
    public void SetHmsStatus(string? status)
    {
        bool raise;
        lock (_gate)
        {
            raise = ApplyHmsStatus(status);
        }
        if (raise)
        {
            Revoked?.Invoke();
        }
    }

    /// <summary>A heartbeat was answered with <paramref name="status"/>; wakes uploads waiting for approval.</summary>
    public void RecordHeartbeat(string? status)
    {
        TaskCompletionSource signal;
        bool raise;
        lock (_gate)
        {
            MarkAnswered();
            raise = ApplyHmsStatus(status);
            _heartbeatSequence++;
            signal = _heartbeat;
            _heartbeat = NewSignal();
        }
        signal.TrySetResult();
        if (raise)
        {
            Revoked?.Invoke();
        }
    }

    /// <summary>Completes after the next heartbeat following <paramref name="afterSequence"/>.</summary>
    public Task WaitForHeartbeatAsync(int afterSequence, CancellationToken ct)
    {
        lock (_gate)
        {
            return _heartbeatSequence > afterSequence ? Task.CompletedTask : _heartbeat.Task.WaitAsync(ct);
        }
    }

    public void SetUnreadableResultCount(int count)
    {
        lock (_gate)
        {
            _unreadableResultCount = count;
        }
    }

    private void MarkAnswered()
    {
        _isHmsReachable = true;
        _lastHmsContactAt = _time.GetLocalNow().DateTime;
        if (_lastErrorIsNoAnswer)
        {
            _lastError = null;
            _lastErrorIsNoAnswer = false;
        }
    }

    /// <summary>Returns true when this status newly revoked the connector.</summary>
    private bool ApplyHmsStatus(string? status)
    {
        _hmsStatus = status;
        _waitingForApproval = string.Equals(status, "WaitingForApproval", StringComparison.OrdinalIgnoreCase);
        if (!_revoked && string.Equals(status, "Revoked", StringComparison.OrdinalIgnoreCase))
        {
            _revoked = true;
            return true;
        }
        return false;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
