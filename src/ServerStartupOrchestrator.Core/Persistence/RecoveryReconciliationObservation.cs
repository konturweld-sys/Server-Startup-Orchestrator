using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Persistence;

/// <summary>
/// Fresh read-only observations collected after startup or controller recovery.
/// </summary>
public sealed record RecoveryReconciliationObservation(
    ServiceStatus ServiceStatus,
    ReadinessStatus Readiness,
    bool RequiredDependenciesReady,
    bool ReadinessDeadlineExpired);
