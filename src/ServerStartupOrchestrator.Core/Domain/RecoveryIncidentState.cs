namespace ServerStartupOrchestrator.Core.Domain;

/// <summary>
/// Persistable recovery accounting for one uniquely identified incident.
/// The incident ID and start timestamp remain stable across retries.
/// </summary>
public sealed record RecoveryIncidentState(
    int AttemptsIssued,
    bool IsOpen,
    bool IsCritical,
    bool AttemptInProgress,
    DateTimeOffset? LastAttemptUtc)
{
    public Guid IncidentId { get; init; }

    public DateTimeOffset? StartedAtUtc { get; init; }

    public Guid? LastReconciledActionId { get; init; }

    public RecoveryActionResolution? LastActionResolution { get; init; }

    public static RecoveryIncidentState StartNewIncident(DateTimeOffset startedAtUtc)
    {
        if (startedAtUtc.Offset != TimeSpan.Zero)
            throw new ArgumentException("Incident start timestamp must be UTC.", nameof(startedAtUtc));

        return new RecoveryIncidentState(
            0, IsOpen: true, IsCritical: false, AttemptInProgress: false, LastAttemptUtc: null)
        {
            IncidentId = Guid.NewGuid(),
            StartedAtUtc = startedAtUtc
        };
    }

    public static RecoveryIncidentState Closed =>
        new(0, IsOpen: false, IsCritical: false, AttemptInProgress: false, LastAttemptUtc: null);
}
