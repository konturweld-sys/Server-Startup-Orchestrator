using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Persistence;

namespace ServerStartupOrchestrator.Core.Tests;

internal static class RecoveryStateCoordinatorTests
{
    public static IReadOnlyList<(string Name, Action Run)> All =>
    [
        ("Coordinator persists Prepared intent before caller executes side effect", PreparedIntentPersistsBeforeSideEffect),
        ("Side-effect exception leaves persisted Prepared intent for reconciliation", SideEffectFailureKeepsPreparedIntent),
        ("Storage write failure prevents side effect", StorageFailurePreventsSideEffect),
        ("Generation conflict prevents side effect", GenerationConflictPreventsSideEffect),
        ("Restart preserves incident identity and attempt count", RestartPreservesIncident),
        ("Interrupted Issued action resumes observation without replay", RestartResumesIssuedObservation),
        ("Corrupt storage fails closed", CorruptStorageFailsClosed)
    ];

    private static void PreparedIntentPersistsBeforeSideEffect()
    {
        var store = new SpyStore();
        var coordinator = new RecoveryStateCoordinator(store);
        var actionId = Guid.NewGuid();
        var prepared = coordinator.PrepareStartAsync(
            "gitea", actionId, Policy(), Now(), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        var sideEffectObservedPersistedIntent = false;
        void SideEffect()
        {
            sideEffectObservedPersistedIntent =
                store.Snapshot?.PendingActions["gitea"].Phase == RecoveryActionPhase.Prepared &&
                store.Snapshot.Incidents["gitea"].AttemptsIssued == 0 &&
                store.Snapshot.Incidents["gitea"].IncidentId == prepared.Incidents["gitea"].IncidentId;
        }

        SideEffect();
        Check(sideEffectObservedPersistedIntent, "SCM side effect ran before durable Prepared intent.");
        Check(store.SaveCount == 1, "Prepared intent was not durably saved exactly once.");

        // The host marks the action Issued only after SCM confirms acceptance.
        var issued = coordinator.MarkStartIssuedAsync(
            "gitea", actionId, Policy(), Now().AddSeconds(1), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        Check(issued.PendingActions["gitea"].Phase == RecoveryActionPhase.Issued,
            "Accepted SCM action was not committed as Issued.");
        Check(issued.Incidents["gitea"].AttemptsIssued == 1,
            "Issued attempt was not counted exactly once.");
    }

    private static void SideEffectFailureKeepsPreparedIntent()
    {
        var store = new SpyStore();
        var coordinator = new RecoveryStateCoordinator(store);
        var actionId = Guid.NewGuid();
        coordinator.PrepareStartAsync("gitea", actionId, Policy(), Now(), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        try
        {
            throw new IOException("Simulated ambiguous SCM call failure.");
        }
        catch (IOException)
        {
            // Do not roll back Prepared. The host must reconcile actual SCM state after restart.
        }

        Check(store.Snapshot!.PendingActions["gitea"].Phase == RecoveryActionPhase.Prepared,
            "Prepared intent was unexpectedly rolled back or advanced without SCM confirmation.");
        Check(store.Snapshot.Incidents["gitea"].AttemptsIssued == 0,
            "Unconfirmed SCM request was incorrectly counted as an issued attempt.");
    }

    private static void StorageFailurePreventsSideEffect()
    {
        var store = new SpyStore { FailNextSave = true };
        var coordinator = new RecoveryStateCoordinator(store);
        var sideEffectCalled = false;
        try
        {
            coordinator.PrepareStartAsync("gitea", Guid.NewGuid(), Policy(), Now(), CancellationToken.None)
                .AsTask().GetAwaiter().GetResult();
            sideEffectCalled = true;
        }
        catch (IOException)
        {
            // Expected: no SCM action is permitted without durable Prepared intent.
        }

        Check(!sideEffectCalled, "SCM side effect was allowed after persistence failure.");
        Check(store.Snapshot is null, "Failed write unexpectedly changed the durable snapshot.");
    }

    private static void GenerationConflictPreventsSideEffect()
    {
        var store = new SpyStore { ForceGenerationConflict = true };
        var coordinator = new RecoveryStateCoordinator(store);
        var sideEffectCalled = false;
        try
        {
            coordinator.PrepareStartAsync("gitea", Guid.NewGuid(), Policy(), Now(), CancellationToken.None)
                .AsTask().GetAwaiter().GetResult();
            sideEffectCalled = true;
        }
        catch (RecoveryStateConcurrencyException)
        {
            // Expected: fail closed.
        }

        Check(!sideEffectCalled, "SCM side effect was allowed after generation conflict.");
        Check(store.Snapshot is null, "Conflicting write modified the stored snapshot.");
    }

    private static void RestartPreservesIncident()
    {
        var store = new SpyStore();
        var first = new RecoveryStateCoordinator(store);
        var incidentStarted = Now();
        var firstAction = Guid.NewGuid();
        first.PrepareStartAsync("gitea", firstAction, Policy(), incidentStarted, CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        first.MarkStartIssuedAsync("gitea", firstAction, Policy(), incidentStarted.AddSeconds(1), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        first.CompleteIssuedActionAsync("gitea", firstAction, RecoveryAttemptOutcome.Unsuccessful,
            Policy(), incidentStarted.AddSeconds(2), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        var secondAction = Guid.NewGuid();
        first.PrepareStartAsync("gitea", secondAction, Policy(), incidentStarted.AddMinutes(1), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        first.MarkStartIssuedAsync("gitea", secondAction, Policy(), incidentStarted.AddMinutes(1).AddSeconds(1), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        first.CompleteIssuedActionAsync("gitea", secondAction, RecoveryAttemptOutcome.Unsuccessful,
            Policy(), incidentStarted.AddMinutes(1).AddSeconds(2), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        var beforeRestart = store.Snapshot!;
        var restarted = new RecoveryStateCoordinator(store);
        var restored = restarted.LoadValidatedAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult()!;

        Check(restored.Incidents["gitea"].IncidentId == beforeRestart.Incidents["gitea"].IncidentId,
            "IncidentId changed across restart.");
        Check(restored.Incidents["gitea"].StartedAtUtc == incidentStarted,
            "Incident start timestamp changed across restart.");
        Check(restored.Incidents["gitea"].AttemptsIssued == 2,
            "Attempt count was reset across restart.");
        Check(restored.Generation == beforeRestart.Generation,
            "Generation changed during read-only restore.");
    }

    private static void RestartResumesIssuedObservation()
    {
        var store = new SpyStore();
        var coordinator = new RecoveryStateCoordinator(store);
        var actionId = Guid.NewGuid();
        coordinator.PrepareStartAsync("gitea", actionId, Policy(), Now(), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        coordinator.MarkStartIssuedAsync(
            "gitea", actionId, Policy(), Now().AddSeconds(1), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        var restarted = new RecoveryStateCoordinator(store);
        var restored = restarted.LoadValidatedAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult()!;
        var decision = RecoveryActionReconciler.Evaluate(
            restored.PendingActions["gitea"],
            new RecoveryReconciliationObservation(ServiceStatus.Running, ReadinessStatus.Unknown, true, false));

        Check(decision == RecoveryReconciliationDecision.ContinueMonitoring,
            "An issued action with a running service was not reconciled to monitoring.");
        Check(store.Snapshot!.PendingActions["gitea"].Phase == RecoveryActionPhase.Issued,
            "Reconciliation replayed or cleared the issued action.");
    }

    private static void CorruptStorageFailsClosed()
    {
        var store = new SpyStore { FailLoad = true };
        var coordinator = new RecoveryStateCoordinator(store);
        try
        {
            coordinator.LoadValidatedAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }
        catch (RecoveryStateCorruptException)
        {
            return;
        }

        throw new InvalidOperationException("Corrupt state was silently accepted.");
    }

    private static RecoveryAttemptPolicy Policy() =>
        new(MaxAttempts: 3, Cooldown: TimeSpan.FromSeconds(30));

    private static DateTimeOffset Now() =>
        DateTimeOffset.Parse("2026-12-04T12:00:00Z");

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class SpyStore : IRecoveryStateStore
    {
        public RecoveryStateSnapshot? Snapshot { get; private set; }
        public int SaveCount { get; private set; }
        public bool FailNextSave { get; set; }
        public bool ForceGenerationConflict { get; set; }
        public bool FailLoad { get; set; }

        public ValueTask<RecoveryStateSnapshot?> LoadAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FailLoad)
                throw new RecoveryStateCorruptException("Simulated corrupt storage.");
            return ValueTask.FromResult(Snapshot);
        }

        public ValueTask SaveAsync(
            RecoveryStateSnapshot snapshot,
            long expectedGeneration,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FailNextSave)
            {
                FailNextSave = false;
                throw new IOException("Simulated durable write failure.");
            }

            var actualGeneration = Snapshot?.Generation ?? 0;
            if (ForceGenerationConflict || actualGeneration != expectedGeneration)
                throw new RecoveryStateConcurrencyException(expectedGeneration, actualGeneration);

            var validation = RecoveryStateSnapshotValidator.Validate(snapshot);
            if (!validation.IsValid)
                throw new RecoveryStateCorruptException(string.Join(" ", validation.Errors));

            Snapshot = snapshot;
            SaveCount++;
            return ValueTask.CompletedTask;
        }
    }
}
