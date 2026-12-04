namespace ServerStartupOrchestrator.Core.Persistence;

/// <summary>
/// Durable state-store contract. Implementations must validate snapshots, use
/// atomic replacement, flush committed bytes, and enforce expected-generation
/// compare-and-swap. A missing state file is represented by null.
/// </summary>
public interface IRecoveryStateStore
{
    ValueTask<RecoveryStateSnapshot?> LoadAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Atomically saves the snapshot only if the currently stored generation
    /// equals expectedGeneration. The initial empty store has generation zero.
    /// </summary>
    ValueTask SaveAsync(
        RecoveryStateSnapshot snapshot,
        long expectedGeneration,
        CancellationToken cancellationToken);
}
