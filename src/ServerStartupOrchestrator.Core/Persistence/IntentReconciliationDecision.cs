namespace ServerStartupOrchestrator.Core.Persistence;

public enum IntentReconciliationDecision
{
    ConfirmedExecuted = 0,
    ConfirmedRunningAwaitingReadiness = 1,
    UnconfirmedAborted = 2,
    FailedAfterIssue = 3,
    HealthyWithoutPendingIntent = 4,
    KnownStoppedWithoutPendingIntent = 5,
    ReconciliationIncomplete = 6
}
