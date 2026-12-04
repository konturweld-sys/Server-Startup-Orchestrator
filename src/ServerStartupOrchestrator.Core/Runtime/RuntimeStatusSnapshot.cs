using System.Collections.Frozen;
using System.Collections.ObjectModel;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Persistence;

namespace ServerStartupOrchestrator.Core.Runtime;

/// <summary>A deeply copied, immutable projection of one completed watchdog tick.</summary>
public sealed class RuntimeStatusSnapshot
{
    public RuntimeStatusSnapshot(
        long tickNumber,
        DateTimeOffset updatedAtUtc,
        DateTimeOffset startedAtUtc,
        ServerLoadSnapshot? currentLoad,
        StartupGateState gateState,
        bool dryRun,
        bool actionsEnabled,
        BootBaselineState? bootBaseline,
        PlannedRebootMarker? activeRebootMarker,
        IReadOnlyList<ComponentRuntimeStatusItem> components)
    {
        if (tickNumber < 1)
            throw new ArgumentOutOfRangeException(nameof(tickNumber));
        if (updatedAtUtc.Offset != TimeSpan.Zero || startedAtUtc.Offset != TimeSpan.Zero)
            throw new ArgumentException("Runtime snapshot timestamps must be UTC.");
        ArgumentNullException.ThrowIfNull(gateState);
        ArgumentNullException.ThrowIfNull(components);

        TickNumber = tickNumber;
        UpdatedAtUtc = updatedAtUtc;
        StartedAtUtc = startedAtUtc;
        CurrentLoad = currentLoad;
        GateState = gateState with
        {
            UnresolvedComponentIds = gateState.UnresolvedComponentIds.ToFrozenSet(StringComparer.OrdinalIgnoreCase)
        };
        DryRun = dryRun;
        ActionsEnabled = actionsEnabled;
        BootBaseline = bootBaseline;
        ActiveRebootMarker = activeRebootMarker;
        Components = new ReadOnlyCollection<ComponentRuntimeStatusItem>(components.ToArray());
    }

    public long TickNumber { get; }
    public DateTimeOffset UpdatedAtUtc { get; }
    public DateTimeOffset StartedAtUtc { get; }
    public ServerLoadSnapshot? CurrentLoad { get; }
    public StartupGateState GateState { get; }
    public bool DryRun { get; }
    public bool ActionsEnabled { get; }
    public BootBaselineState? BootBaseline { get; }
    public PlannedRebootMarker? ActiveRebootMarker { get; }
    public IReadOnlyList<ComponentRuntimeStatusItem> Components { get; }
}

public sealed record ComponentRuntimeStatusItem(
    string ComponentId,
    ManagementPolicy ManagementPolicy,
    ServiceStatus ServiceStatus,
    ReadinessStatus ReadinessStatus,
    OrchestrationState OrchestrationState,
    Guid? ActiveIncidentId,
    int AttemptCount,
    int MaxAttempts,
    string DiagnosticReason);

public interface IRuntimeStatusProvider
{
    RuntimeStatusSnapshot? GetCurrentSnapshot();
}

/// <summary>
/// Lock-free publication: readers observe either the complete previous snapshot
/// or the complete next snapshot, never a partially updated object.
/// </summary>
public interface IRuntimeStatusPublisher : IRuntimeStatusProvider
{
    void Publish(RuntimeStatusSnapshot snapshot);
}

public sealed class AtomicRuntimeStatusProvider : IRuntimeStatusPublisher
{
    private RuntimeStatusSnapshot? _currentSnapshot;

    public RuntimeStatusSnapshot? GetCurrentSnapshot() =>
        Volatile.Read(ref _currentSnapshot);

    public void Publish(RuntimeStatusSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Interlocked.Exchange(ref _currentSnapshot, snapshot);
    }
}
