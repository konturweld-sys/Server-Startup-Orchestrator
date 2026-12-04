using System.Collections.ObjectModel;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Persistence;
using ServerStartupOrchestrator.Core.Scheduling;

namespace ServerStartupOrchestrator.Core.Runtime;

public sealed record RuntimeGateStatus(
    bool CanExecuteScmCommands,
    RestartKind RestartKind,
    string SummaryReason,
    IReadOnlyList<string> UnresolvedComponentIds);

public sealed record ComponentRuntimeStatusItem(
    string Id,
    ManagementPolicy ActionPolicy,
    ServiceStatus ServiceStatus,
    ReadinessStatus ReadinessStatus,
    ScheduledComponentStatus OrchestrationState,
    Guid? ActiveIncidentId,
    int AttemptCount,
    int MaxAttempts,
    string DiagnosticReason);

/// <summary>
/// Immutable projection of the most recently completed watchdog cycle.
/// It contains observations only and is safe to read without invoking probes.
/// </summary>
public sealed class RuntimeStatusSnapshot
{
    public RuntimeStatusSnapshot(
        long tickNumber,
        DateTimeOffset updatedAtUtc,
        DateTimeOffset startedAtUtc,
        ServerLoadSnapshot currentLoad,
        RuntimeGateStatus gateState,
        bool dryRun,
        bool actionsEnabled,
        BootBaselineState? bootBaseline,
        PlannedRebootMarker? activeRebootMarker,
        IReadOnlyList<ComponentRuntimeStatusItem> components)
    {
        ArgumentNullException.ThrowIfNull(currentLoad);
        ArgumentNullException.ThrowIfNull(gateState);
        ArgumentNullException.ThrowIfNull(components);
        if (tickNumber < 1) throw new ArgumentOutOfRangeException(nameof(tickNumber));
        if (updatedAtUtc.Offset != TimeSpan.Zero) throw new ArgumentException("UpdatedAtUtc must be UTC.", nameof(updatedAtUtc));
        if (startedAtUtc.Offset != TimeSpan.Zero) throw new ArgumentException("StartedAtUtc must be UTC.", nameof(startedAtUtc));

        TickNumber = tickNumber;
        UpdatedAtUtc = updatedAtUtc;
        StartedAtUtc = startedAtUtc;
        CurrentLoad = currentLoad;
        GateState = gateState with
        {
            UnresolvedComponentIds = Array.AsReadOnly(gateState.UnresolvedComponentIds.ToArray())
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
    public ServerLoadSnapshot CurrentLoad { get; }
    public RuntimeGateStatus GateState { get; }
    public bool DryRun { get; }
    public bool ActionsEnabled { get; }
    public BootBaselineState? BootBaseline { get; }
    public PlannedRebootMarker? ActiveRebootMarker { get; }
    public IReadOnlyList<ComponentRuntimeStatusItem> Components { get; }
}

public interface IRuntimeStatusProvider
{
    RuntimeStatusSnapshot? GetCurrentSnapshot();
}

/// <summary>Publishes complete snapshots atomically; readers never observe a partial tick.</summary>
public sealed class RuntimeStatusSnapshotProvider : IRuntimeStatusProvider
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
