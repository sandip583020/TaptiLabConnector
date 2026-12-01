namespace Tapti.LabConnector.Core.Cloud;

/// <summary>Structured outcome of an HMS call; callers branch on <see cref="CloudCallKind"/>, never on message text.</summary>
/// <remarks>
/// Upload worker rule: only a per-item <c>Rejected</c> outcome inside an <see cref="Ok"/> Results
/// response marks an item Rejected. A whole-call <see cref="BadRequest"/> or
/// <see cref="Misconfigured"/> must NOT reject the queued items — keep them, surface the message
/// and retry later (the cause is usually settings or an HMS version, not the results).
/// </remarks>
public enum CloudCallKind
{
    /// <summary>200/201; <c>data</c> unwrapped.</summary>
    Ok,

    /// <summary>400, a 200 with <c>success:false</c>, an invalid server address / hospital code, or an unexpected 4xx.</summary>
    BadRequest,

    /// <summary>401: key unknown or revoked — stop uploading, pair again.</summary>
    Unauthorized,

    /// <summary>403: waiting for approval in HMS.</summary>
    Forbidden,

    /// <summary>423: hospital account read-only or suspended.</summary>
    Locked,

    /// <summary>429: slow down.</summary>
    TooManyRequests,

    /// <summary>5xx or an unreadable success body.</summary>
    ServerError,

    /// <summary>No answer: DNS, TCP, TLS, timeout or 408.</summary>
    Network,

    /// <summary>404 from a lookup endpoint (<see cref="ILabCloudApi.GetOrderAsync"/>): HMS has no such record.</summary>
    NotFound,

    /// <summary>
    /// The address does not reach the HMS lab connector API: a redirect (3xx), 404/405, or the
    /// connector is not paired. Retryable; show the message to the lab admin.
    /// </summary>
    Misconfigured,
}

/// <param name="Kind">What happened.</param>
/// <param name="Data">The unwrapped <c>data</c> of the API envelope when <see cref="CloudCallKind.Ok"/>.</param>
/// <param name="Message">Actionable text for the lab admin (server message when it sent one).</param>
public sealed record CloudCallResult<T>(CloudCallKind Kind, T? Data, string? Message)
{
    public bool IsOk => Kind == CloudCallKind.Ok;
}
