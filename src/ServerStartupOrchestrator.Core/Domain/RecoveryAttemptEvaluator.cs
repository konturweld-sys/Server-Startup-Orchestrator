namespace ServerStartupOrchestrator.Core.Domain;

/// <summary>
/// Pure recovery-attempt accounting. A start is counted only when the caller
/// confirms that the action was actually issued. The caller persists every
/// returned state before performing any subsequent action.
/// </summary>
public static class RecoveryAttemptEvaluator
{
    public static RecoveryAttemptDecision Evaluate(
        RecoveryIncidentState state,
        RecoveryAttemptPolicy policy,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(policy);
        ValidatePolicy(policy);

        if (!IsConsistent(state, policy, nowUtc))
            return RecoveryAttemptDecision.InvalidState;

        if (!state.IsOpen)
            return RecoveryAttemptDecision.IncidentClosed;

        if (state.IsCritical)
            return RecoveryAttemptDecision.Critical;

        if (state.AttemptInProgress)
            return RecoveryAttemptDecision.AttemptInProgress;

        if (state.AttemptsIssued >= policy.MaxAttempts)
            return RecoveryAttemptDecision.AttemptLimitReached;

        if (state.LastAttemptUtc is null)
            return RecoveryAttemptDecision.Allowed;

        var lastAttempt = state.LastAttemptUtc.Value;
        if (nowUtc < lastAttempt)
            return RecoveryAttemptDecision.InvalidState;

        return nowUtc - lastAttempt < policy.Cooldown
            ? RecoveryAttemptDecision.Cooldown
            : RecoveryAttemptDecision.Allowed;
    }

    /// <summary>
    /// Records an attempt only after the service-control adapter confirms that
    /// the start request was issued. Persist this returned snapshot immediately.
    /// </summary>
    public static RecoveryIncidentState RecordStartIssued(
        RecoveryIncidentState state,
        RecoveryAttemptPolicy policy,
        DateTimeOffset issuedAtUtc)
    {
        var decision = Evaluate(state, policy, issuedAtUtc);
        if (decision != RecoveryAttemptDecision.Allowed)
            throw new InvalidOperationException($"A start attempt cannot be issued while the recovery decision is '{decision}'.");

        return state with
        {
            AttemptsIssued = checked(state.AttemptsIssued + 1),
            AttemptInProgress = true,
            LastAttemptUtc = issuedAtUtc
        };
    }

    /// <summary>
    /// Completes the active attempt after its bounded SCM/readiness outcome.
    /// Only confirmed Healthy closes the incident and resets its attempt count.
    /// </summary>
    public static RecoveryIncidentState CompleteAttempt(
        RecoveryIncidentState state,
        RecoveryAttemptOutcome outcome,
        RecoveryAttemptPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(policy);
        ValidatePolicy(policy);

        if (!IsConsistent(state, policy, state.LastAttemptUtc ?? DateTimeOffset.MinValue) || !state.IsOpen || !state.AttemptInProgress)
            throw new InvalidOperationException("There is no valid in-progress recovery attempt to complete.");

        return outcome switch
        {
            RecoveryAttemptOutcome.Healthy => RecoveryIncidentState.Closed,
            RecoveryAttemptOutcome.Unsuccessful => state with
            {
                AttemptInProgress = false,
                IsCritical = state.AttemptsIssued >= policy.MaxAttempts
            },
            _ => throw new ArgumentOutOfRangeException(nameof(outcome))
        };
    }

    /// <summary>
    /// Closes an open incident after a fresh watchdog observation confirms
    /// Healthy, including recovery performed manually or by another system.
    /// </summary>
    public static RecoveryIncidentState CloseAfterHealthy(RecoveryIncidentState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!state.IsOpen)
            throw new InvalidOperationException("Only an open incident can be closed.");

        return RecoveryIncidentState.Closed;
    }

    private static bool IsConsistent(RecoveryIncidentState state, RecoveryAttemptPolicy policy, DateTimeOffset nowUtc)
    {
        if (state.AttemptsIssued < 0)
            return false;

        if (state.IsOpen &&
            (state.IncidentId == Guid.Empty ||
             state.StartedAtUtc is null ||
             state.StartedAtUtc.Value.Offset != TimeSpan.Zero))
        {
            return false;
        }

        if (state.StartedAtUtc is { } startedAt &&
            (startedAt > nowUtc || state.LastAttemptUtc is { } lastAttempt && lastAttempt < startedAt))
        {
            return false;
        }

        if ((state.AttemptsIssued == 0) != (state.LastAttemptUtc is null))
            return false;

        if (state.AttemptInProgress && state.AttemptsIssued == 0)
            return false;

        if (!state.IsOpen)
        {
            return state.AttemptsIssued == 0 &&
                   !state.IsCritical &&
                   !state.AttemptInProgress &&
                   state.LastAttemptUtc is null &&
                   state.IncidentId == Guid.Empty &&
                   state.StartedAtUtc is null;
        }

        if (state.IsCritical && (state.AttemptInProgress || state.AttemptsIssued < policy.MaxAttempts))
            return false;

        if (state.AttemptInProgress && state.LastAttemptUtc is null)
            return false;

        return true;
    }

    private static void ValidatePolicy(RecoveryAttemptPolicy policy)
    {
        if (policy.MaxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(policy), "MaxAttempts must be at least one.");

        if (policy.Cooldown < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(policy), "Cooldown cannot be negative.");
    }
}
