namespace ServerStartupOrchestrator.Core.Domain;

/// <summary>
/// Persistable recovery accounting snapshot for one component incident.
/// The host is responsible for durable, atomic storage of this value.
/// </summary>
public sealed record RecoveryIncidentState(
    int AttemptsIssued,
    bool IsOpen,
    bool IsCritical,
    bool AttemptInProgress,
    DateTimeOffset? LastAttemptUtc)
{
    public static RecoveryIncidentState StartNewIncident() =>
        new(0, IsOpen: true, IsCritical: false, AttemptInProgress: false, LastAttemptUtc: null);

    public static RecoveryIncidentState Closed =>
        new(0, IsOpen: false, IsCritical: false, AttemptInProgress: false, LastAttemptUtc: null);
}
