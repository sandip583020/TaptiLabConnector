using System.Collections.Concurrent;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Service.Hosting;

/// <summary>The machines currently running (singleton shared by MachineHost and the workers).</summary>
public sealed class MachineRuntimeRegistry
{
    private readonly ConcurrentDictionary<Guid, MachineRuntimeState> _machines = new();

    public void Register(MachineRuntimeState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _machines[state.Id] = state;
    }

    /// <summary>Removes the machine only if <paramref name="state"/> is still the registered one.</summary>
    public void Unregister(MachineRuntimeState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _machines.TryRemove(new KeyValuePair<Guid, MachineRuntimeState>(state.Id, state));
    }

    public IReadOnlyList<MachineRuntimeState> All => _machines.Values.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public IReadOnlyList<MachineStatus> Snapshot(DateTime localNow) => All.Select(m => m.Snapshot(localNow)).ToList();
}
