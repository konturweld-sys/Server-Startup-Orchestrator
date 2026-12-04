using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Persistence;

namespace ServerStartupOrchestrator.Core.Tests;

internal static class RecoveryStateCoordinatorTests
{
    public static IReadOnlyList<(string Name, Action Run)> All =>
    [
        ("Coordinator persists Issued intent before caller executes side effect", PersistsBeforeSideEffect),
        ("Side-effect exception leaves persisted Issued intent intact", SideEffectFailureKeepsIssuedIntent),
        ("Storage write failure prevents side effect", StorageFailurePreventsSideEffect),
        ("Generation conflict prevents side effect", GenerationConflictPreventsSideEffect),
        ("Restart preserves incident identity and attempt count", RestartPreservesIncident),
        ("Interrupted Issued action resumes observation without replay", RestartResumesIssuedObservation),
        ("Corrupt storage fails closed", CorruptStorageFailsClosed)
    ];

    private static void PersistsBeforeSideEffect()
    {
        var store = new SpyStore();
        var coordinator = new RecoveryStateCoordinator(store);
        var actionId = Guid.NewGuid();

        coordinator.PrepareStartAsync("gitea", actionId, Policy(), Now(), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        var issued = coordinator.MarkStartIssuedAsync(
            "gitea", actionId, Policy(), Now().AddSeconds(1), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        var sideEffectObservedPersistedState = false;
        void SideEffect()
        {
            sideEffectObservedPersistedState =
                store.Snapshot?.PendingActions["gitea"].Phase == RecoveryActionPhase.Issued &&
                store.Snapshot.Incidents["gitea"].AttemptsIssued == 1 &&
                store.Snapshot.Incidents["gitea"].IncidentId == issued.Incidents["gitea"].IncidentId;
        }

        SideEffect();
        Check(sideEffectObservedPersistedState, "Side effect ran before durable Issued intent.");
        Check(store.SaveCount == 2, "Expected Prepared and Issued snapshots to be saved.");
    }

    private static void SideEffectFailureKeepsIssuedIntent()
    {
        var store = new SpyStore();
        var coordinator = new RecoveryStateCoordinator(store);
        var actionId = Guid.NewGuid();
        coordinator.PrepareStartAsync("gitea", actionId, Policy(), Now(), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        coordinator.MarkStartIssuedAsync(
            "gitea", actionId, Policy(), Now().AddSeconds(1), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        try
        {
            throw new IOException("Simulated ambiguous SCM call failure.");
        }
        catch (IOException)
        {
            // The caller must reconcile actual SCM state; it must not roll back the durable intent.
        }

        Check(store.Snapshot!.PendingActions["gitea"].Phase == RecoveryActionPhase.Issued,
            "Issued intent was unexpectedly rolled back.");
        Check(store.Snapshot.Incidents["gitea"].AttemptsIssued == 1,
            "Issued attempt count was lost.");
    }

    private static void StorageFailurePreventsSideEffect()
    {
        var store = new SpyStore();
        var coordinator = new RecoveryStateCoordinator(store);
        var actionId = Guid.NewGuid();
        coordinator.PrepareStartAsync("gitea", actionId, Policy(), Now(), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        store.FailNextSave = true;
        var sideEffectCalled = false;
        try
        {
            coordinator.MarkStartIssuedAsync(
                "gitea", actionId, Policy(), Now().AddSeconds(1), CancellationToken.None)
                .AsTask().GetAwaiter().GetResult();
            sideEffectCalled = true;
        }
        catch (IOException)
        {
            // Expected: no action is permitted without durable Issued state.
        }

        Check(!sideEffectCalled, "Coordinator returned despite storage failure.");
        Check(store.Snapshot!.PendingActions["gitea"].Phase == RecoveryActionPhase.Prepared,
            "Failed write changed the durable snapshot.");
    }

    private static void GenerationConflictPreventsSideEffect()
    {
        var store = new SpyStore();
        var coordinator = new RecoveryStateCoordinator(store);
        var actionId = Guid.NewGuid();
        coordinator.PrepareStartAsync("gitea", actionId, Policy(), Now(), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        store.ForceGenerationConflict = true;
        var sideEffectCalled = false;
        try
        {
            coordinator.MarkStartIssuedAsync(
                "gitea", actionId, Policy(), Now().AddSeconds(1), CancellationToken.None)
                .AsTask().GetAwaiter().GetResult();
            sideEffectCalled = true;
        }
        catch (RecoveryStateConcurrencyException)
        {
            // Expected: fail closed.
        }

        Check(!sideEffectCalled, "Side effect was allowed after generation conflict.");
        Check(store.Snapshot!.PendingActions["gitea"].Phase == RecoveryActionPhase.Prepared,
            "Conflicting write modified the stored snapshot.");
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
