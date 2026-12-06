using ServerStartupOrchestrator.Core.Commands;
using ServerStartupOrchestrator.Core.Configuration;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Persistence;

namespace ServerStartupOrchestrator.Core.Scheduling;

public sealed record SchedulingCycleContext(
    StartupGateState StartupGate,
    IReadOnlyList<ComponentConfiguration> Components,
    IReadOnlyDictionary<string, ComponentObservedFact> Observations,
    RecoveryStateSnapshot RecoveryState,
    DateTimeOffset NowUtc,
    int DefaultServiceStartTimeoutSeconds = 120,
    IReadOnlySet<string>? MaintenanceComponentIds = null,
    MaintenanceManager? MaintenanceManager = null);

public enum ScheduledComponentStatus
{
    Healthy = 0,
    ObserveOnly = 1,
    Pending = 2,
    AwaitingReadiness = 3,
    BlockedByDependency = 4,
    Critical = 5,
    WaitingForRetry = 6,
    DeferredByLoad = 7,
    StartIssued = 8,
    Unknown = 9,
    MaintenancePaused = 10
}

public sealed record ScheduledComponentResult(
    string ComponentId,
    ScheduledComponentStatus Status,
    string Reason,
    string? BlockingDependencyId = null);

public sealed record SchedulingDiagnosticEvent(
    string ComponentId,
    string EventCode,
    string Reason);

public sealed record SchedulingCycleResult(
    IReadOnlyDictionary<string, ScheduledComponentResult> Components,
    string? StartedComponentId,
    LoadGateDecision? LoadDecision,
    bool ScmCommandsAllowed)
{
    /// <summary>Host-consumable diagnostics for notification and structured logging pipelines.</summary>
    public IReadOnlyList<SchedulingDiagnosticEvent> Diagnostics { get; init; } = [];
}
