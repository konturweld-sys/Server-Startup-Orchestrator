using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Persistence;

/// <summary>
/// Pure immutable transitions for the durable recovery snapshot. The host must
/// persist each returned snapshot before crossing the corresponding side-effect
/// boundary (SCM start request).
/// </summary>
public static class RecoveryStateTransition
{
    public static RecoveryStateSnapshot PrepareStart(
        RecoveryStateSnapshot snapshot,
        string componentId,
        Guid actionId,
        RecoveryAttemptPolicy policy,
        DateTimeOffset preparedAtUtc)
    {
        EnsureValidSnapshot(snapshot);
        EnsureUtc(preparedAtUtc, nameof(preparedAtUtc));
        EnsureNotBeforeSnapshot(snapshot, preparedAtUtc);

        if (!RecoveryStateSnapshotValidator.IsValidComponentId(componentId))
            throw new ArgumentException("Component ID must use lowercase kebab-case.", nameof(componentId));
        if (actionId == Guid.Empty)
            throw new ArgumentException("Action ID cannot be empty.", nameof(actionId));
        if (snapshot.PendingActions.Values.Any(intent => intent.ActionId == actionId))
            throw new InvalidOperationException($"Action ID '{actionId}' is already pending.");
        if (snapshot.PendingActions.ContainsKey(componentId))
            throw new InvalidOperationException($"Component '{componentId}' already has a pending action.");

        var incidents = Copy(snapshot.Incidents);
        var incident = incidents.TryGetValue(componentId, out var existing) && existing.IsOpen
            ? existing
            : RecoveryIncidentState.StartNewIncident(preparedAtUtc);

        var decision = RecoveryAttemptEvaluator.Evaluate(incident, policy, preparedAtUtc);
        if (decision != RecoveryAttemptDecision.Allowed)
            throw new InvalidOperationException($"A start action cannot be prepared while the recovery decision is '{decision}'.");

        var pending = Copy(snapshot.PendingActions);
        pending.Add(componentId, RecoveryActionIntent.Prepare(actionId, componentId, preparedAtUtc));
        incidents[componentId] = incident;

        return snapshot.Next(preparedAtUtc, incidents, pending);
    }

    public static RecoveryStateSnapshot MarkStartIssued(
        RecoveryStateSnapshot snapshot,
        string componentId,
        Guid actionId,
        RecoveryAttemptPolicy policy,
        DateTimeOffset issuedAtUtc)
    {
        EnsureValidSnapshot(snapshot);
        EnsureUtc(issuedAtUtc, nameof(issuedAtUtc));
        EnsureNotBeforeSnapshot(snapshot, issuedAtUtc);

        if (!snapshot.PendingActions.TryGetValue(componentId, out var intent) ||
            intent.ActionId != actionId ||
            (intent.Phase != RecoveryActionPhase.Prepared &&
             !(intent.Phase == RecoveryActionPhase.ConfirmedRunningAwaitingReadiness && intent.IssuedAtUtc is null)))
        {
            throw new InvalidOperationException("The matching Prepared action intent was not found.");
        }

        if (!snapshot.Incidents.TryGetValue(componentId, out var incident))
            throw new InvalidOperationException($"Recovery incident '{componentId}' was not found.");

        var updatedIncident = RecoveryAttemptEvaluator.RecordStartIssued(
            incident, policy, issuedAtUtc);
        var updatedIntent = intent.MarkIssued(issuedAtUtc);

        var incidents = Copy(snapshot.Incidents);
        incidents[componentId] = updatedIncident;

        var pending = Copy(snapshot.PendingActions);
        pending[componentId] = updatedIntent;

        return snapshot.Next(issuedAtUtc, incidents, pending);
    }

    public static RecoveryStateSnapshot CompleteIssuedAction(
        RecoveryStateSnapshot snapshot,
        string componentId,
        Guid actionId,
        RecoveryAttemptOutcome outcome,
        RecoveryAttemptPolicy policy,
        DateTimeOffset completedAtUtc)
    {
        EnsureValidSnapshot(snapshot);
        EnsureUtc(completedAtUtc, nameof(completedAtUtc));

        if (!snapshot.PendingActions.TryGetValue(componentId, out var intent) ||
            intent.ActionId != actionId ||
            (intent.Phase != RecoveryActionPhase.Issued &&
             !(intent.Phase == RecoveryActionPhase.ConfirmedRunningAwaitingReadiness && intent.IssuedAtUtc is not null)))
        {
            throw new InvalidOperationException("The matching Issued action intent was not found.");
        }

        if (!snapshot.Incidents.TryGetValue(componentId, out var incident))
            throw new InvalidOperationException($"Recovery incident '{componentId}' was not found.");

        if (intent.IssuedAtUtc is not { } issuedAt || completedAtUtc < issuedAt)
            throw new ArgumentOutOfRangeException(nameof(completedAtUtc), "Completion timestamp cannot precede issue time.");

        var updatedIncident = RecoveryAttemptEvaluator.CompleteAttempt(
            incident, outcome, policy) with
        {
            LastReconciledActionId = actionId,
            LastActionResolution = outcome == RecoveryAttemptOutcome.Healthy
                ? RecoveryActionResolution.ConfirmedExecuted
                : RecoveryActionResolution.FailedAfterIssue
        };

        var incidents = Copy(snapshot.Incidents);
        incidents[componentId] = updatedIncident;

        var pending = Copy(snapshot.PendingActions);
        pending.Remove(componentId);

        return snapshot.Next(completedAtUtc, incidents, pending);
    }

    /// <summary>
    /// Closes the incident after a fresh watchdog observation confirms Healthy.
    /// This also clears a Prepared/Issued intent left by a controller interruption.
    /// </summary>
    public static RecoveryStateSnapshot CloseAfterHealthy(
        RecoveryStateSnapshot snapshot,
        string componentId,
        DateTimeOffset healthyAtUtc)
    {
        EnsureValidSnapshot(snapshot);
        EnsureUtc(healthyAtUtc, nameof(healthyAtUtc));
        EnsureNotBeforeSnapshot(snapshot, healthyAtUtc);

        if (!snapshot.Incidents.TryGetValue(componentId, out var incident) || !incident.IsOpen)
            throw new InvalidOperationException($"No open recovery incident exists for '{componentId}'.");

        var incidents = Copy(snapshot.Incidents);
        var pending = Copy(snapshot.PendingActions);
        var resolution = pending.TryGetValue(componentId, out var intent)
            ? RecoveryActionResolution.ConfirmedExecuted
            : (RecoveryActionResolution?)null;
        incidents[componentId] = RecoveryAttemptEvaluator.CloseAfterHealthy(incident) with
        {
            LastReconciledActionId = intent?.ActionId,
            LastActionResolution = resolution
        };

        pending.Remove(componentId);

        return snapshot.Next(healthyAtUtc, incidents, pending);
    }

    public static RecoveryStateSnapshot AbortPreparedAction(
        RecoveryStateSnapshot snapshot,
        string componentId,
        Guid actionId,
        DateTimeOffset reconciledAtUtc)
    {
        EnsureValidSnapshot(snapshot);
        EnsureUtc(reconciledAtUtc, nameof(reconciledAtUtc));
        EnsureNotBeforeSnapshot(snapshot, reconciledAtUtc);
        if (!snapshot.PendingActions.TryGetValue(componentId, out var intent) ||
            intent.ActionId != actionId ||
            (intent.Phase != RecoveryActionPhase.Prepared &&
             !(intent.Phase == RecoveryActionPhase.ConfirmedRunningAwaitingReadiness && intent.IssuedAtUtc is null)))
            throw new InvalidOperationException("The matching Prepared action intent was not found.");
        if (!snapshot.Incidents.TryGetValue(componentId, out var incident) || !incident.IsOpen)
            throw new InvalidOperationException("The matching open incident was not found.");

        var incidents = Copy(snapshot.Incidents);
        incidents[componentId] = incident with
        {
            LastReconciledActionId = actionId,
            LastActionResolution = RecoveryActionResolution.UnconfirmedAborted
        };
        var pending = Copy(snapshot.PendingActions);
        pending.Remove(componentId);
        return snapshot.Next(reconciledAtUtc, incidents, pending);
    }

    public static RecoveryStateSnapshot MarkRunningAwaitingReadiness(
        RecoveryStateSnapshot snapshot,
        string componentId,
        Guid actionId,
        DateTimeOffset observedAtUtc)
    {
        EnsureValidSnapshot(snapshot);
        EnsureUtc(observedAtUtc, nameof(observedAtUtc));
        EnsureNotBeforeSnapshot(snapshot, observedAtUtc);
        if (!snapshot.PendingActions.TryGetValue(componentId, out var intent) ||
            intent.ActionId != actionId ||
            intent.Phase is not (RecoveryActionPhase.Prepared or RecoveryActionPhase.Issued or RecoveryActionPhase.ConfirmedRunningAwaitingReadiness))
            throw new InvalidOperationException("The matching unresolved action intent was not found.");

        var pending = Copy(snapshot.PendingActions);
        pending[componentId] = intent with { Phase = RecoveryActionPhase.ConfirmedRunningAwaitingReadiness };
        return snapshot.Next(observedAtUtc, Copy(snapshot.Incidents), pending);
    }

    private static void EnsureValidSnapshot(RecoveryStateSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var validation = RecoveryStateSnapshotValidator.Validate(snapshot);
        if (!validation.IsValid)
            throw new InvalidOperationException(
                "Recovery state snapshot is invalid: " + string.Join(" ", validation.Errors));
    }

    private static void EnsureUtc(DateTimeOffset value, string parameterName)
    {
        if (value.Offset != TimeSpan.Zero)
            throw new ArgumentException("Timestamp must be UTC.", parameterName);
    }

    private static void EnsureNotBeforeSnapshot(RecoveryStateSnapshot snapshot, DateTimeOffset value)
    {
        if (value < snapshot.SavedAtUtc)
            throw new ArgumentOutOfRangeException(nameof(value), "Recovery-state transition timestamps must be monotonic.");
    }

    private static Dictionary<string, T> Copy<T>(IReadOnlyDictionary<string, T> source) =>
        new(source, StringComparer.OrdinalIgnoreCase);
}
