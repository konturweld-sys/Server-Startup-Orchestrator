namespace ServerStartupOrchestrator.Core.Persistence;

/// <summary>
/// Durable state-store contract. Implementations must validate snapshots, use
/// atomic replacement, flush committed bytes, and enforce expected-generation
/// compare-and-swap. A missing state file is represented by null.
/// </summary>
public interface IRecoveryStateStore
{
    ValueTask<RecoveryStateSnapshot?> LoadAsync(CancellationToken cancellationToken);

    async ValueTask<StateLoadResult> LoadStateAsync(CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
            return snapshot is null ? StateLoadResult.NotFound() : StateLoadResult.Found(snapshot);
        }
        catch (RecoveryStateCorruptException exception)
        {
            return StateLoadResult.Corrupted(exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return StateLoadResult.StorageError(exception.Message);
        }
    }

    /// <summary>
    /// Atomically saves the snapshot only if the currently stored generation
    /// equals expectedGeneration. The initial empty store has generation zero.
    /// </summary>
    ValueTask SaveAsync(
        RecoveryStateSnapshot snapshot,
        long expectedGeneration,
        CancellationToken cancellationToken);
}
