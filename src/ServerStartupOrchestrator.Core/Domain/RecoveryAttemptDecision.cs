namespace ServerStartupOrchestrator.Core.Domain;

public enum RecoveryAttemptDecision
{
    Allowed = 0,
    IncidentClosed = 1,
    Critical = 2,
    AttemptInProgress = 3,
    AttemptLimitReached = 4,
    Cooldown = 5,
    InvalidState = 6
}

public enum RecoveryAttemptOutcome
{
    Unsuccessful = 0,
    Healthy = 1
}
