using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Persistence;

/// <summary>
/// Coordinates immutable recovery transitions with durable storage. Every
/// transition is saved before the caller may cross its next side-effect boundary.
/// Generation conflicts are surfaced; the coordinator never retries an action.
/// </summary>
public sealed class RecoveryStateCoordinator(IRecoveryStateStore store)
{
    private readonly IRecoveryStateStore _store =
        store ?? throw new ArgumentNullException(nameof(store));

    public async ValueTask<RecoveryStateSnapshot?> LoadValidatedAsync(
        CancellationToken cancellationToken)
    {
        var snapshot = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
            return null;

        var validation = RecoveryStateSnapshotValidator.Validate(snapshot);
        if (!validation.IsValid)
        {
            throw new RecoveryStateCorruptException(
                "Loaded recovery state failed validation: " + string.Join(" ", validation.Errors));
        }

        return snapshot;
    }

    public async ValueTask<RecoveryStateSnapshot> PrepareStartAsync(
        string componentId,
        Guid actionId,
        RecoveryAttemptPolicy policy,
        DateTimeOffset preparedAtUtc,
        CancellationToken cancellationToken,
        long? expectedGeneration = null)
    {
        var current = await LoadValidatedAsync(cancellationToken).ConfigureAwait(false)
            ?? RecoveryStateSnapshot.Empty(preparedAtUtc);
        if (expectedGeneration is { } expected && current.Generation != expected)
            throw new RecoveryStateConcurrencyException(expected, current.Generation);

        var next = RecoveryStateTransition.PrepareStart(
            current, componentId, actionId, policy, preparedAtUtc);

        await _store.SaveAsync(next, current.Generation, cancellationToken).ConfigureAwait(false);
        return next;
    }

    public async ValueTask<RecoveryStateSnapshot> MarkStartIssuedAsync(
        string componentId,
        Guid actionId,
        RecoveryAttemptPolicy policy,
        DateTimeOffset issuedAtUtc,
        CancellationToken cancellationToken,
        long? expectedGeneration = null)
    {
        var current = await RequireCurrentAsync(cancellationToken, expectedGeneration).ConfigureAwait(false);
        var next = RecoveryStateTransition.MarkStartIssued(
            current, componentId, actionId, policy, issuedAtUtc);

        await _store.SaveAsync(next, current.Generation, cancellationToken).ConfigureAwait(false);
        return next;
    }

    public async ValueTask<RecoveryStateSnapshot> CompleteIssuedActionAsync(
        string componentId,
        Guid actionId,
        RecoveryAttemptOutcome outcome,
        RecoveryAttemptPolicy policy,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken,
        long? expectedGeneration = null)
    {
        var current = await RequireCurrentAsync(cancellationToken, expectedGeneration).ConfigureAwait(false);
        var next = RecoveryStateTransition.CompleteIssuedAction(
            current, componentId, actionId, outcome, policy, completedAtUtc);

        await _store.SaveAsync(next, current.Generation, cancellationToken).ConfigureAwait(false);
        return next;
    }

    public async ValueTask<RecoveryStateSnapshot> CloseAfterHealthyAsync(
        string componentId,
        DateTimeOffset healthyAtUtc,
        CancellationToken cancellationToken,
        long? expectedGeneration = null)
    {
        var current = await RequireCurrentAsync(cancellationToken, expectedGeneration).ConfigureAwait(false);
        var next = RecoveryStateTransition.CloseAfterHealthy(
            current, componentId, healthyAtUtc);

        await _store.SaveAsync(next, current.Generation, cancellationToken).ConfigureAwait(false);
        return next;
    }

    public async ValueTask<RecoveryStateSnapshot> AbortPreparedActionAsync(
        string componentId, Guid actionId, DateTimeOffset reconciledAtUtc,
        CancellationToken cancellationToken,
        long? expectedGeneration = null)
    {
        var current = await RequireCurrentAsync(cancellationToken, expectedGeneration).ConfigureAwait(false);
        var next = RecoveryStateTransition.AbortPreparedAction(current, componentId, actionId, reconciledAtUtc);
        await _store.SaveAsync(next, current.Generation, cancellationToken).ConfigureAwait(false);
        return next;
    }

    public async ValueTask<RecoveryStateSnapshot> MarkRunningAwaitingReadinessAsync(
        string componentId, Guid actionId, DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken,
        long? expectedGeneration = null)
    {
        var current = await RequireCurrentAsync(cancellationToken, expectedGeneration).ConfigureAwait(false);
        var next = RecoveryStateTransition.MarkRunningAwaitingReadiness(current, componentId, actionId, observedAtUtc);
        await _store.SaveAsync(next, current.Generation, cancellationToken).ConfigureAwait(false);
        return next;
    }

    private async ValueTask<RecoveryStateSnapshot> RequireCurrentAsync(
        CancellationToken cancellationToken,
        long? expectedGeneration = null)
    {
        var current = await LoadValidatedAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Recovery state has not been initialized.");
        if (expectedGeneration is { } expected && current.Generation != expected)
            throw new RecoveryStateConcurrencyException(expected, current.Generation);
        return current;
    }
}
