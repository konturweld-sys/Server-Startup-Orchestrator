namespace ServerStartupOrchestrator.Core.Domain;

public enum OrchestrationState
{
    Pending = 0,
    DeferredByLoad = 1,
    StartingService = 2,
    ProbingReadiness = 3,
    Healthy = 4,
    Degraded = 5,
    ReadinessUnknown = 6,
    BlockedByDependency = 7,
    RecoveryPending = 8,
    Recovering = 9,
    Critical = 10,
    MaintenancePaused = 11
}
