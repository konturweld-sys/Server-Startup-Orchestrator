using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Persistence;

/// <summary>Pure decision matrix for reconciling persisted intents against observed facts.</summary>
public static class IntentReconciliationRule
{
    public static IntentReconciliationDecision Evaluate(
        RecoveryActionIntent? intent,
        ComponentObservedFact fact)
    {
        ArgumentNullException.ThrowIfNull(fact);

        if (!Enum.IsDefined(fact.ServiceStatus) || !Enum.IsDefined(fact.Readiness) ||
            fact.ServiceStatus == ServiceStatus.Unknown ||
            fact.ServiceStatus == ServiceStatus.Running && fact.Readiness == ReadinessStatus.Unknown)
            return IntentReconciliationDecision.ReconciliationIncomplete;

        if (fact.ServiceStatus == ServiceStatus.Running)
        {
            if (fact.Readiness == ReadinessStatus.Ready)
                return intent is null
                    ? IntentReconciliationDecision.HealthyWithoutPendingIntent
                    : IntentReconciliationDecision.ConfirmedExecuted;

            if (fact.Readiness == ReadinessStatus.NotReady)
                return intent is null
                    ? IntentReconciliationDecision.ReconciliationIncomplete
                    : IntentReconciliationDecision.ConfirmedRunningAwaitingReadiness;
        }

        if (fact.ServiceStatus == ServiceStatus.Stopped)
        {
            if (intent is null)
                return IntentReconciliationDecision.KnownStoppedWithoutPendingIntent;

            return intent.Phase == RecoveryActionPhase.Prepared ||
                   intent.Phase == RecoveryActionPhase.ConfirmedRunningAwaitingReadiness && intent.IssuedAtUtc is null
                ? IntentReconciliationDecision.UnconfirmedAborted
                : IntentReconciliationDecision.FailedAfterIssue;
        }

        return IntentReconciliationDecision.ReconciliationIncomplete;
    }
}
