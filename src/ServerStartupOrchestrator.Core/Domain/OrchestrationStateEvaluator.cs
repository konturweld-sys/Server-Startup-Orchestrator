namespace ServerStartupOrchestrator.Core.Domain;

/// <summary>
/// Pure state projection. It does not execute service-control actions or probes.
/// </summary>
public static class OrchestrationStateEvaluator
{
    public static OrchestrationState Evaluate(
        OrchestrationState currentState,
        OrchestrationObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);

        if (observation.MaintenancePaused)
            return OrchestrationState.MaintenancePaused;

        if (observation.StartActionInProgress)
            return currentState == OrchestrationState.StartingService
                ? OrchestrationState.StartingService
                : OrchestrationState.Recovering;

        // Critical suppresses further automatic actions, but never suppresses
        // observation. External restoration moves the component back through
        // readiness evaluation rather than directly declaring it Healthy.
        if ((currentState == OrchestrationState.Critical || observation.CriticalIncidentOpen) && !observation.ExecutionPresent)
            return OrchestrationState.Critical;

        if (!observation.ExecutionPresent)
            return OrchestrationState.Pending;

        if (!observation.RequiredDependenciesReady)
            return OrchestrationState.BlockedByDependency;

        return observation.Readiness switch
        {
            ReadinessStatus.Ready => OrchestrationState.Healthy,
            ReadinessStatus.NotReady => OrchestrationState.Degraded,
            ReadinessStatus.Unknown => OrchestrationState.ReadinessUnknown,
            _ => OrchestrationState.ReadinessUnknown
        };
    }
}
