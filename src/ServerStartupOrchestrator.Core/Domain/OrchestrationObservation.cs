namespace ServerStartupOrchestrator.Core.Domain;

/// <summary>
/// Immutable facts collected during one watchdog cycle. ExecutionPresent must be
/// derived from a fresh SCM Running observation or a configured process-existence probe.
/// </summary>
public sealed record OrchestrationObservation(
    bool ExecutionPresent,
    ReadinessStatus Readiness,
    bool RequiredDependenciesReady,
    bool MaintenancePaused,
    bool StartActionInProgress,
    bool CriticalIncidentOpen);
