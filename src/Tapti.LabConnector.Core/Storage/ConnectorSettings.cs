namespace Tapti.LabConnector.Core.Storage;

/// <summary>Local connector settings (<c>settings.json</c>). The key is stored separately (<c>key.dat</c>).</summary>
public sealed record ConnectorSettings
{
    /// <summary>HMS API host, e.g. <c>https://api.taptitechnology.com</c> (no trailing slash).</summary>
    public string? ServerAddress { get; init; }

    /// <summary>Tenant subdomain, sent as <c>x-tapti-tenant-subdomain</c>.</summary>
    public string? HospitalCode { get; init; }

    public Guid? LabConnectorID { get; init; }

    public string? ConnectorName { get; init; }

    /// <summary>Phase 0: write received messages to <c>capture\</c> and never upload.</summary>
    public bool CaptureOnly { get; init; }

    public List<CaptureMachine> CaptureMachines { get; init; } = new();

    /// <summary>Write a masked copy of every received message to <c>trace\</c> (Live log). On unless turned off.</summary>
    public bool TraceEnabled { get; init; } = true;
}

/// <summary>A machine listened to in capture-only mode (no HMS configuration).</summary>
public sealed record CaptureMachine
{
    public string Name { get; init; } = string.Empty;

    /// <summary><c>Lan</c> or <c>Serial</c> (same values as HMS).</summary>
    public string ConnectionType { get; init; } = "Lan";

    public int? ListenPort { get; init; }

    public string? AllowedPeerIP { get; init; }

    public string? ComPort { get; init; }

    public int? BaudRate { get; init; }

    public int? DataBits { get; init; }

    public string? Parity { get; init; }

    public int? StopBits { get; init; }
}
