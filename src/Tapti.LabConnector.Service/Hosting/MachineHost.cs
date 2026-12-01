using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Sessions;
using Tapti.LabConnector.Service.Transports;

namespace Tapti.LabConnector.Service.Hosting;

/// <summary>
/// Runs one transport + session per machine: machines from HMS (<see cref="ConfigState"/>,
/// messages to the outbox) or, in capture-only mode, the local capture machines (messages to
/// <c>capture\</c>). The session follows the machine's framing from HMS: ASTM E1381
/// (<see cref="AstmSession"/>) or HL7 over MLLP (<see cref="Hl7Session"/>); capture machines are ASTM.
/// On a config change only machines whose definition changed are restarted, so an unchanged analyzer
/// keeps its connection.
/// </summary>
public sealed class MachineHost : BackgroundService
{
    /// <summary>ASTM E1381 framing (the default).</summary>
    public const string SupportedFraming = "Astm1381";

    /// <summary>HL7 v2 over MLLP framing (Mindray BC / BS series).</summary>
    public const string Hl7MllpFraming = "Hl7Mllp";

    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(10);

    private readonly ConfigState _config;
    private readonly ConnectorSettings _settings;
    private readonly IMessageSink _outboxSink;
    private readonly ConnectorPaths _paths;
    private readonly MachineRuntimeRegistry _registry;
    private readonly MessageTrace _trace;
    private readonly ITransportFactory _transports;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly IHostQueryResponder? _queries;
    private readonly Channel<bool> _changed = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Dictionary<Guid, RunningMachine> _running = new();
    private HashSet<string> _reportedProblems = new(StringComparer.Ordinal);

    public MachineHost(
        ConfigState config,
        ConnectorSettings settings,
        IMessageSink outboxSink,
        ConnectorPaths paths,
        MachineRuntimeRegistry registry,
        MessageTrace trace,
        ITransportFactory transports,
        ILoggerFactory loggers,
        TimeProvider time,
        IHostQueryResponder? queries = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _outboxSink = outboxSink ?? throw new ArgumentNullException(nameof(outboxSink));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _trace = trace ?? throw new ArgumentNullException(nameof(trace));
        _transports = transports ?? throw new ArgumentNullException(nameof(transports));
        _loggers = loggers ?? throw new ArgumentNullException(nameof(loggers));
        _logger = loggers.CreateLogger<MachineHost>();
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _queries = queries;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _config.Changed += OnConfigChanged;
        try
        {
            await ApplyAsync(stoppingToken).ConfigureAwait(false);
            while (await _changed.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
            {
                _changed.Reader.TryRead(out _);
                await ApplyAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            _config.Changed -= OnConfigChanged;
            await Task.WhenAll(_running.Values.Select(StopAsync).ToList()).ConfigureAwait(false);
            _running.Clear();
        }
    }

    private void OnConfigChanged() => _changed.Writer.TryWrite(true);

    private async Task ApplyAsync(CancellationToken stoppingToken)
    {
        var desired = BuildDesired().ToDictionary(m => m.Id);

        var toStop = _running.Values
            .Where(r => !desired.TryGetValue(r.Definition.Id, out var wanted) || wanted != r.Definition)
            .ToList();
        await Task.WhenAll(toStop.Select(StopAsync)).ConfigureAwait(false);
        foreach (var stopped in toStop)
        {
            _running.Remove(stopped.Definition.Id);
        }

        foreach (var definition in desired.Values.Where(d => !_running.ContainsKey(d.Id)))
        {
            _running[definition.Id] = Start(definition, stoppingToken);
        }
    }

    private RunningMachine Start(MachineDefinition definition, CancellationToken stoppingToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var machineLogger = _loggers.CreateLogger("Tapti.LabConnector.Machine");
        var transport = _transports.Create(definition.Transport, machineLogger);
        var state = new MachineRuntimeState(definition.Id, definition.Name, transport.Describe());
        transport.PeerRefused += peer => state.RecordRefusedPeer(peer, _time.GetLocalNow().DateTime);
        IMessageSink sink = definition.IsCapture ? new CaptureSink(_paths, definition.Name) : _outboxSink;
        Func<Stream, string, CancellationToken, Task> session;
        if (definition.Framing == Hl7MllpFraming)
        {
            session = new Hl7Session(definition.Id, definition.Name, sink, state, _trace, machineLogger, _time,
                connectedOnFirstByte: definition.Transport.IsSerial).RunAsync;
        }
        else
        {
            // Capture-only machines store queries like any message; HMS machines answer them (when set in HMS).
            session = new AstmSession(definition.Id, definition.Name, sink, state, _trace, machineLogger, _time,
                connectedOnFirstByte: definition.Transport.IsSerial, queries: definition.IsCapture ? null : _queries).RunAsync;
        }

        _registry.Register(state);
        _logger.LogInformation("Starting {Machine} on {Connection}", definition.Name, state.ConnectionText);
        var run = RunMachineAsync(definition, transport, session, state, cts.Token);
        return new RunningMachine(definition, cts, run);
    }

    private async Task RunMachineAsync(MachineDefinition definition, ITransport transport, Func<Stream, string, CancellationToken, Task> session, MachineRuntimeState state, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await transport.RunAsync(session, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // Transports retry their own link failures; this is unexpected — restart the machine.
                    _logger.LogError(ex, "{Machine} stopped unexpectedly; restarting in 10 seconds", definition.Name);
                }

                try
                {
                    await Task.Delay(RestartDelay, _time, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
        finally
        {
            _registry.Unregister(state);
        }
    }

    private static async Task StopAsync(RunningMachine machine)
    {
        await machine.Cts.CancelAsync().ConfigureAwait(false);
        await machine.Run.ConfigureAwait(false);
        machine.Cts.Dispose();
    }

    private List<MachineDefinition> BuildDesired()
    {
        var problems = new List<string>();
        var result = new List<MachineDefinition>();
        var usedPorts = new Dictionary<int, string>();
        var usedComPorts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var usedIds = new Dictionary<Guid, string>();

        foreach (var candidate in Candidates())
        {
            if (usedIds.TryGetValue(candidate.Definition.Id, out var first))
            {
                problems.Add($"{candidate.Definition.Name} is not started: the same machine appears more than once in the configuration (already started as {first})");
                continue;
            }
            var problem = Validate(candidate, usedPorts, usedComPorts);
            if (problem is not null)
            {
                problems.Add(problem);
                continue;
            }
            usedIds[candidate.Definition.Id] = candidate.Definition.Name;
            result.Add(candidate.Definition);
        }

        var current = new HashSet<string>(problems, StringComparer.Ordinal);
        foreach (var problem in problems.Where(p => !_reportedProblems.Contains(p)))
        {
            _logger.LogError("{Problem}", problem);
        }
        _reportedProblems = current;
        return result;
    }

    private IEnumerable<Candidate> Candidates()
    {
        if (_settings.CaptureOnly)
        {
            foreach (var machine in _settings.CaptureMachines)
            {
                var name = string.IsNullOrWhiteSpace(machine.Name) ? "Unnamed machine" : machine.Name.Trim();
                var transport = new TransportSettings(
                    machine.ConnectionType, machine.ListenPort, machine.AllowedPeerIP, machine.ComPort,
                    machine.BaudRate, machine.DataBits, machine.Parity, machine.StopBits);
                yield return new Candidate(new MachineDefinition(CaptureMachineId(name), name, transport, IsCapture: true, SupportedFraming), SupportedFraming);
            }
            yield break;
        }

        foreach (var machine in _config.Current?.Machines ?? new List<MachineConfig>())
        {
            var name = string.IsNullOrWhiteSpace(machine.MachineName) ? machine.LabReportMachineID.ToString("D") : machine.MachineName.Trim();
            var transport = new TransportSettings(
                machine.ConnectionType ?? string.Empty, machine.ListenPort, machine.AllowedPeerIP, machine.ComPort,
                machine.BaudRate, machine.DataBits, machine.Parity, machine.StopBits);
            var framing = CanonicalFraming(machine.Framing);
            yield return new Candidate(new MachineDefinition(machine.LabReportMachineID, name, transport, IsCapture: false, framing ?? SupportedFraming), framing is null ? machine.Framing : framing);
        }
    }

    private static string? Validate(Candidate candidate, Dictionary<int, string> usedPorts, Dictionary<string, string> usedComPorts)
    {
        var (definition, framing) = candidate;
        var name = definition.Name;
        var t = definition.Transport;

        if (CanonicalFraming(framing) is null)
        {
            return $"{name} is not started: framing '{framing}' is not supported by this connector version (only {SupportedFraming} and {Hl7MllpFraming})";
        }

        if (t.IsLan)
        {
            if (t.ListenPort is not { } port || port is < 1 or > 65535)
            {
                return $"{name} is not started: set a LAN port between 1 and 65535 in HMS";
            }
            if (string.IsNullOrWhiteSpace(t.AllowedPeerIP))
            {
                return definition.IsCapture
                    ? $"{name} is not started: enter the analyzer's IP address on the Connection tab — without it any computer on the network could send results"
                    : $"{name} is not started: Enter the analyzer's IP address for {name} in HMS — without it any computer on the network could send results";
            }
            if (!System.Net.IPAddress.TryParse(t.AllowedPeerIP.Trim(), out _))
            {
                return $"{name} is not started: allowed analyzer IP '{t.AllowedPeerIP}' is not a valid IP address";
            }
            if (usedPorts.TryGetValue(port, out var other))
            {
                return $"{name} is not started: port {port} is already used by {other}";
            }
            usedPorts[port] = name;
            return null;
        }

        if (t.IsSerial)
        {
            if (string.IsNullOrWhiteSpace(t.ComPort))
            {
                return $"{name} is not started: set the COM port in HMS";
            }
            if (!SerialTransport.TryParseParity(t.Parity, out _))
            {
                return $"{name} is not started: parity '{t.Parity}' is not one of None, Even, Odd, Mark, Space";
            }
            if (!SerialTransport.TryParseStopBits(t.StopBits, out _))
            {
                return $"{name} is not started: stop bits must be 1 or 2";
            }
            if (t.DataBits is { } bits && bits is < 5 or > 8)
            {
                return $"{name} is not started: data bits must be 5 to 8";
            }
            if (t.BaudRate is { } baud && baud <= 0)
            {
                return $"{name} is not started: baud rate must be positive";
            }
            var comPort = t.ComPort.Trim();
            if (usedComPorts.TryGetValue(comPort, out var other))
            {
                return $"{name} is not started: {comPort} is already used by {other}";
            }
            usedComPorts[comPort] = name;
            return null;
        }

        return $"{name} is not started: connection type '{t.ConnectionType}' is not Lan or Serial";
    }

    /// <summary>The framing in this connector's spelling; null when this version does not support it.</summary>
    internal static string? CanonicalFraming(string? framing) =>
        string.Equals(framing?.Trim(), SupportedFraming, StringComparison.OrdinalIgnoreCase) ? SupportedFraming
        : string.Equals(framing?.Trim(), Hl7MllpFraming, StringComparison.OrdinalIgnoreCase) ? Hl7MllpFraming
        : null;

    /// <summary>Capture machines have no HMS id; derive a stable one from the name for status.</summary>
    internal static Guid CaptureMachineId(string name)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("capture:" + name.ToUpperInvariant()));
        return new Guid(hash.AsSpan(0, 16));
    }

    private sealed record Candidate(MachineDefinition Definition, string? Framing);

    private sealed record RunningMachine(MachineDefinition Definition, CancellationTokenSource Cts, Task Run);
}

/// <summary>What a machine needs to run. Any change (framing included) restarts the machine's link.</summary>
public sealed record MachineDefinition(Guid Id, string Name, TransportSettings Transport, bool IsCapture, string Framing = MachineHost.SupportedFraming);
