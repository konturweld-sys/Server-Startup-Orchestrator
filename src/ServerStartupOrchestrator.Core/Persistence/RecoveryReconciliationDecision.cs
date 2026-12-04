namespace ServerStartupOrchestrator.Core.Persistence;

public enum RecoveryReconciliationDecision
{
    ContinueMonitoring = 0,
    CompleteUnsuccessfulAttempt = 1,
    CloseIncidentHealthy = 2,
    ManualReviewRequired = 3
}
