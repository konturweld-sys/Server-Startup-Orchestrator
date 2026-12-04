using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Persistence;

/// <summary>
/// Determines the safe next step for a persisted action after controller restart.
/// It never replays an ambiguous start request.
/// </summary>
public static class RecoveryActionReconciler
{
    public static RecoveryReconciliationDecision Evaluate(
        RecoveryActionIntent intent,
        RecoveryReconciliationObservation observation)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(observation);

        if (observation.ServiceStatus == ServiceStatus.Running &&
            observation.Readiness == ReadinessStatus.Ready &&
            observation.RequiredDependenciesReady)
        {
            return RecoveryReconciliationDecision.CloseIncidentHealthy;
        }

        if (intent.Phase == RecoveryActionPhase.Prepared ||\n            intent.Phase == RecoveryActionPhase.ConfirmedRunningAwaitingReadiness && intent.IssuedAtUtc is null)
        {
            if (observation.ServiceStatus is ServiceStatus.Running or ServiceStatus.StartPending)
            {
                return observation.ReadinessDeadlineExpired
                    ? RecoveryReconciliationDecision.ManualReviewRequired
                    : RecoveryReconciliationDecision.ContinueMonitoring;
            }

            // The process may have stopped after SCM accepted the request but
            // before the Issued state was committed. Never issue a duplicate.
            return RecoveryReconciliationDecision.ManualReviewRequired;
        }

        if (intent.Phase == RecoveryActionPhase.Issued ||\n            intent.Phase == RecoveryActionPhase.ConfirmedRunningAwaitingReadiness && intent.IssuedAtUtc is not null)
        {
            if (observation.ServiceStatus == ServiceStatus.Stopped)
                return RecoveryReconciliationDecision.CompleteUnsuccessfulAttempt;

            if (observation.ServiceStatus is ServiceStatus.Running or ServiceStatus.StartPending)
            {
                return observation.ReadinessDeadlineExpired
                    ? RecoveryReconciliationDecision.CompleteUnsuccessfulAttempt
                    : RecoveryReconciliationDecision.ContinueMonitoring;
            }
        }

        return RecoveryReconciliationDecision.ManualReviewRequired;
    }
}
