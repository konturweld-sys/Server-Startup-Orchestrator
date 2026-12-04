using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Persistence;

namespace ServerStartupOrchestrator.Core.Tests;

internal static class BootReconciliationCoordinatorTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-04T12:00:00Z");
    private static readonly DateTimeOffset OldBoot = Now.AddHours(-4);

    public static IReadOnlyList<(string Name, Action Run)> All =>
    [
        ("NotFound establishes generation-one baseline and blocks immediate SCM", Bootstrap),
        ("Planned reboot consumes marker and updates baseline in one write", PlannedRebootIsAtomic),
        ("Storage failure blocks boot commit and SCM gate", StorageFailureBlocks),
        ("Indeterminate evidence does not overwrite baseline", IndeterminateDoesNotWrite),
        ("Pending intents and incidents require reconciliation before SCM", PendingIntentClosesGate),
        ("Orchestrator-only restart preserves marker and baseline", SameBootPreservesMarker),
        ("Schema v1 migrates to v2 without changing generation", V1MigrationPreservesGeneration),
        ("Missing and corrupt state have distinct load statuses", LoadStatusDistinguishesMissingAndCorrupt),
        ("Generation conflict aborts boot-state commit", GenerationConflictAborts)
    ];

    private static void Bootstrap()
    {
        var store = new SpyStore();
        var outcome = new BootReconciliationCoordinator(store).ReconcileAsync(Current("boot-A", OldBoot), default)
            .AsTask().GetAwaiter().GetResult();
        Check(outcome.IsBootStateCommitted, "Bootstrap was not committed.");
        Check(outcome.RestartKind == RestartKind.InitialBaselineEstablished, "Wrong bootstrap classification.");
        Check(outcome.CommittedSnapshot!.Generation == 1, "Bootstrap generation is not one.");
        Check(!outcome.AllowScmCommandsAfterReconcile, "Bootstrap allowed immediate SCM commands.");
        Check(store.SaveCount == 1, "Bootstrap did not perform exactly one write.");
    }

    private static void PlannedRebootIsAtomic()
    {
        var marker = new PlannedRebootMarker(Guid.NewGuid(), "boot-A", Now.AddSeconds(-90),
            Now.AddHours(1), "maintenance");
        var baseline = new BootBaselineState("boot-A", OldBoot, Now.AddMinutes(-2), 4);
        var incident = RecoveryIncidentState.StartNewIncident(Now.AddMinutes(-5));
        var incidents = new Dictionary<string, RecoveryIncidentState> { ["gitea"] = incident };
        var pending = new Dictionary<string, RecoveryActionIntent>
        {
            ["gitea"] = RecoveryActionIntent.Prepare(Guid.NewGuid(), "gitea", Now.AddMinutes(-4))
        };
        var store = new SpyStore
        {
            Snapshot = new RecoveryStateSnapshot(2, 4, Now.AddMinutes(-1),
                incidents, pending, baseline, marker)
        };
        var outcome = new BootReconciliationCoordinator(store).ReconcileAsync(
            Current("boot-B", OldBoot.AddHours(4)), default).AsTask().GetAwaiter().GetResult();

        Check(outcome.IsBootStateCommitted, "Planned reboot was not committed.");
        Check(store.SaveCount == 1, "Boot state was not committed in one write.");
        Check(store.Snapshot!.Generation == 5, "Generation did not advance once.");
        Check(store.Snapshot.ActiveRebootMarker is null, "Marker was not consumed.");
        Check(store.Snapshot.BootBaseline!.LastKnownBootId == "boot-B", "New boot baseline was not stored.");
        Check(store.Snapshot.Incidents["gitea"].IncidentId == incident.IncidentId, "Component incident was lost during boot commit.");
        Check(store.Snapshot.PendingActions["gitea"].Phase == RecoveryActionPhase.Prepared, "Prepared intent was changed during boot commit.");
    }

    private static void StorageFailureBlocks()
    {
        var store = new SpyStore { FailNextSave = true };
        var outcome = new BootReconciliationCoordinator(store).ReconcileAsync(Current("boot-A", OldBoot), default)
            .AsTask().GetAwaiter().GetResult();
        Check(!outcome.IsBootStateCommitted, "Failed write was reported as committed.");
        Check(!outcome.AllowScmCommandsAfterReconcile, "Failed write allowed SCM actions.");
        Check(store.Snapshot is null, "Failed write modified durable state.");
    }

    private static void IndeterminateDoesNotWrite()
    {
        var baseline = new BootBaselineState("boot-A", OldBoot, Now.AddMinutes(-1), 2);
        var original = new RecoveryStateSnapshot(2, 2, Now.AddMinutes(-1),
            new Dictionary<string, RecoveryIncidentState>(), new Dictionary<string, RecoveryActionIntent>(), baseline);
        var store = new SpyStore { Snapshot = original };
        var outcome = new BootReconciliationCoordinator(store).ReconcileAsync(
            Current("boot-A", Now.AddMinutes(1)) with { IsReliable = false }, default).AsTask().GetAwaiter().GetResult();
        Check(!outcome.IsBootStateCommitted, "Unreliable boot evidence was committed.");
        Check(store.SaveCount == 0, "Indeterminate classification wrote to storage.");
        Check(ReferenceEquals(original, store.Snapshot), "Prior baseline was overwritten.");
    }

    private static void PendingIntentClosesGate()
    {
        var incident = RecoveryIncidentState.StartNewIncident(Now.AddMinutes(-5));
        var incidents = new Dictionary<string, RecoveryIncidentState> { ["gitea"] = incident };
        var pending = new Dictionary<string, RecoveryActionIntent>
        {
            ["gitea"] = RecoveryActionIntent.Prepare(Guid.NewGuid(), "gitea", Now.AddMinutes(-4))
        };
        var baseline = new BootBaselineState("boot-A", OldBoot, Now.AddMinutes(-3), 3);
        var store = new SpyStore
        {
            Snapshot = new RecoveryStateSnapshot(2, 3, Now.AddMinutes(-2), incidents, pending, baseline)
        };
        var outcome = new BootReconciliationCoordinator(store).ReconcileAsync(Current("boot-A", OldBoot), default)
            .AsTask().GetAwaiter().GetResult();
        Check(outcome.IsBootStateCommitted, "Same-boot state was not committed.");
        Check(outcome.RequiresIntentReconciliation, "Pending intent did not request reconciliation.");
        Check(outcome.AllowScmCommandsAfterReconcile, "SCM gate after reconciliation was not exposed.");
        Check(store.Snapshot!.PendingActions["gitea"].Phase == RecoveryActionPhase.Prepared,
            "Prepared intent was replayed or modified during boot reconciliation.");
    }

    private static void SameBootPreservesMarker()
    {
        var marker = new PlannedRebootMarker(Guid.NewGuid(), "boot-A", Now.AddMinutes(-30),
            Now.AddHours(1), "maintenance");
        var baseline = new BootBaselineState("boot-A", OldBoot, Now.AddMinutes(-31), 4);
        var store = new SpyStore
        {
            Snapshot = new RecoveryStateSnapshot(2, 4, Now.AddMinutes(-1),
                new Dictionary<string, RecoveryIncidentState>(), new Dictionary<string, RecoveryActionIntent>(),
                baseline, marker)
        };
        var outcome = new BootReconciliationCoordinator(store).ReconcileAsync(Current("boot-A", OldBoot), default)
            .AsTask().GetAwaiter().GetResult();
        Check(outcome.RestartKind == RestartKind.OrchestratorRestartOnly, "Same boot was misclassified.");
        Check(store.Snapshot!.ActiveRebootMarker?.MarkerId == marker.MarkerId, "Future reboot marker was consumed.");
        Check(store.Snapshot.BootBaseline == baseline, "Baseline changed during orchestrator-only restart.");
    }


    private static void V1MigrationPreservesGeneration()
    {
        var directory = Path.Combine(Path.GetTempPath(), "sso-migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "state.json");
        try
        {
            File.WriteAllText(file,
                """{"SchemaVersion":1,"Generation":5,"SavedAtUtc":"2026-12-04T11:00:00+00:00","Incidents":{},"PendingActions":{}}""");
            var store = new JsonFileRecoveryStateStore(file);
            var loaded = store.LoadStateAsync(default).AsTask().GetAwaiter().GetResult();
            Check(loaded.Status == StateLoadStatus.Found, "Valid v1 snapshot was not loaded.");
            Check(loaded.Snapshot!.SchemaVersion == 2, "v1 snapshot was not migrated to v2.");
            Check(loaded.Snapshot.Generation == 5, "Migration changed snapshot generation.");
            Check(loaded.Snapshot.BootBaseline is null, "Migration fabricated an OS boot baseline.");
            var outcome = new BootReconciliationCoordinator(store).ReconcileAsync(Current("boot-A", OldBoot), default)
                .AsTask().GetAwaiter().GetResult();
            Check(outcome.RestartKind == RestartKind.BaselineEstablishedAfterMigration,
                "Migrated state did not receive migration-specific classification.");
            Check(outcome.AllowScmCommandsAfterReconcile,
                "Migrated state did not expose SCM gate after required reconciliation.");
            Check(outcome.CommittedSnapshot!.Generation == 6, "Migration boot baseline was not committed as next generation.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }


    private static void LoadStatusDistinguishesMissingAndCorrupt()
    {
        var directory = Path.Combine(Path.GetTempPath(), "sso-load-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "state.json");
        try
        {
            var store = new JsonFileRecoveryStateStore(file);
            var missing = store.LoadStateAsync(default).AsTask().GetAwaiter().GetResult();
            Check(missing.Status == StateLoadStatus.NotFound, "Missing file was not reported as NotFound.");
            File.WriteAllText(file, """{"SchemaVersion":9}""");
            var corrupt = store.LoadStateAsync(default).AsTask().GetAwaiter().GetResult();
            Check(corrupt.Status == StateLoadStatus.Corrupted, "Unsupported schema was not reported as Corrupted.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void GenerationConflictAborts()
    {
        var baseline = new BootBaselineState("boot-A", OldBoot, Now.AddMinutes(-1), 2);
        var original = new RecoveryStateSnapshot(2, 2, Now.AddMinutes(-1),
            new Dictionary<string, RecoveryIncidentState>(), new Dictionary<string, RecoveryActionIntent>(), baseline);
        var store = new SpyStore { Snapshot = original, ForceGenerationConflict = true };
        var outcome = new BootReconciliationCoordinator(store).ReconcileAsync(Current("boot-A", OldBoot), default)
            .AsTask().GetAwaiter().GetResult();
        Check(!outcome.IsBootStateCommitted, "Generation conflict was reported as committed.");
        Check(!outcome.AllowScmCommandsAfterReconcile, "Generation conflict allowed SCM actions.");
        Check(ReferenceEquals(original, store.Snapshot), "Generation conflict overwrote stored state.");
    }

    private static SystemBootSnapshot Current(string id, DateTimeOffset bootTime) =>
        new(true, id, bootTime, Now);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class SpyStore : IRecoveryStateStore
    {
        public RecoveryStateSnapshot? Snapshot { get; set; }
        public int SaveCount { get; private set; }
        public bool FailNextSave { get; set; }
        public bool ForceGenerationConflict { get; set; }

        public ValueTask<RecoveryStateSnapshot?> LoadAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(Snapshot);

        public ValueTask SaveAsync(RecoveryStateSnapshot snapshot, long expectedGeneration,
            CancellationToken cancellationToken)
        {
            if (FailNextSave)
            {
                FailNextSave = false;
                throw new IOException("Simulated storage failure.");
            }
            var actual = Snapshot?.Generation ?? 0;
            if (ForceGenerationConflict || actual != expectedGeneration)
                throw new RecoveryStateConcurrencyException(expectedGeneration, actual);
            Snapshot = snapshot;
            SaveCount++;
            return ValueTask.CompletedTask;
        }
    }
}
