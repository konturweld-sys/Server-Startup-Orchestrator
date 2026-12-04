using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Persistence;

namespace ServerStartupOrchestrator.Core.Tests;

internal static class StartupReconciliationPipelineTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-04T12:00:00Z");
    private static readonly DateTimeOffset BootTime = Now.AddHours(-4);
    private static readonly DateTime ObservedAt = Now.AddSeconds(2).UtcDateTime;
    private static readonly RecoveryAttemptPolicy Policy = new(3, TimeSpan.FromSeconds(30));

    public static IReadOnlyList<(string Name, Action Run)> All =>
    [
        ("Prepared running and ready closes intent and incident without SCM execution", PreparedRunningReady),
        ("Prepared stopped is durably aborted without blind retry", PreparedStopped),
        ("Issued stopped at attempt limit latches Critical and remains monitored", IssuedStoppedCritical),
        ("Unknown component fact keeps startup gate closed", UnknownFactKeepsGateClosed),
        ("Persistence failure during reconciliation keeps SCM blocked", PersistenceFailureKeepsGateClosed),
        ("Initial baseline completes observation-only first pass", InitialBaselineObservationOnly),
        ("Running but not ready remains persisted and gated without another start", RunningNotReadyRemainsGated),
        ("Unresolved prerequisite keeps its dependent component gated", UnresolvedPrerequisiteBlocksDependent)
    ];

    private static void PreparedRunningReady()
    {
        var (store, actionId) = StoreWithPrepared();
        var gate = Run(store, new StaticObserver(Fact(ServiceStatus.Running, ReadinessStatus.Ready)));
        Check(gate.IsBootReconciled && gate.IsIntentReconciliationCompleted && gate.CanExecuteScmCommands,
            "Gate did not open after durable healthy reconciliation.");
        var incident = store.Snapshot!.Incidents["gitea"];
        Check(!incident.IsOpen, "Healthy incident was not closed.");
        Check(incident.LastActionId == actionId &&
              incident.LastActionResolution == RecoveryActionResolution.ConfirmedExecuted,
            "ConfirmedExecuted outcome was not persisted.");
        Check(store.Snapshot.PendingActions.Count == 0, "Prepared intent was not removed.");
        Check(store.Snapshot.Generation >= 3, "Boot and reconciliation writes were not both committed.");
    }

    private static void PreparedStopped()
    {
        var (store, actionId) = StoreWithPrepared();
        var gate = Run(store, new StaticObserver(Fact(ServiceStatus.Stopped, ReadinessStatus.Unknown)));
        Check(gate.CanExecuteScmCommands && gate.IsIntentReconciliationCompleted,
            "Gate did not open after Prepared abort was committed.");
        var incident = store.Snapshot!.Incidents["gitea"];
        Check(incident.IsOpen && incident.AttemptsIssued == 0 && !incident.AttemptInProgress,
            "Prepared abort changed attempt accounting or closed the incident.");
        Check(incident.LastActionId == actionId &&
              incident.LastActionResolution == RecoveryActionResolution.UnconfirmedAborted,
            "UnconfirmedAborted outcome was not persisted.");
        Check(store.Snapshot.PendingActions.Count == 0, "Aborted Prepared intent remains pending.");
    }

    private static void IssuedStoppedCritical()
    {
        var (store, actionId) = StoreWithIssuedAtLimit();
        var gate = Run(store, new StaticObserver(Fact(ServiceStatus.Stopped, ReadinessStatus.Unknown)));
        Check(gate.CanExecuteScmCommands, "Known stopped state did not complete reconciliation.");
        var incident = store.Snapshot!.Incidents["gitea"];
        Check(incident.IsOpen && incident.IsCritical && incident.AttemptsIssued == 3,
            "Exhausted Issued attempt did not latch Critical.");
        Check(incident.LastActionId == actionId &&
              incident.LastActionResolution == RecoveryActionResolution.FailedAfterIssue,
            "FailedAfterIssue outcome was not persisted.");
        Check(store.Snapshot.PendingActions.Count == 0, "Failed Issued intent remains pending.");
    }

    private static void UnknownFactKeepsGateClosed()
    {
        var (store, _) = StoreWithPrepared();
        var gate = Run(store, new StaticObserver(Fact(ServiceStatus.Unknown, ReadinessStatus.Unknown)));
        Check(!gate.IsIntentReconciliationCompleted && !gate.CanExecuteScmCommands,
            "Unknown service fact opened the startup gate.");
        Check(gate.UnresolvedComponentIds.Contains("gitea"), "Unknown component was not reported unresolved.");
        Check(store.Snapshot!.PendingActions.Count == 1, "Unknown observation mutated the pending intent.");
    }

    private static void PersistenceFailureKeepsGateClosed()
    {
        var (store, _) = StoreWithPrepared();
        store.FailOnSaveNumber = 2; // Boot commit succeeds; component reconciliation write fails.
        var gate = Run(store, new StaticObserver(Fact(ServiceStatus.Running, ReadinessStatus.Ready)));
        Check(!gate.CanExecuteScmCommands && !gate.IsIntentReconciliationCompleted,
            "Persistence failure opened the startup gate.");
        Check(store.Snapshot!.PendingActions.Count == 1,
            "Failed reconciliation write changed the durable pending intent.");
    }

    private static void InitialBaselineObservationOnly()
    {
        var store = new TestStore();
        var observer = new StaticObserver(Fact(ServiceStatus.Stopped, ReadinessStatus.Unknown));
        var gate = Run(store, observer);
        Check(gate.IsBootReconciled && gate.IsIntentReconciliationCompleted,
            "Initial baseline was not committed as a completed observation-only pass.");
        Check(!gate.CanExecuteScmCommands, "Initial baseline enabled SCM commands on first pass.");
        Check(observer.CallCount == 0, "Empty bootstrap unexpectedly queried component facts.");
        Check(store.Snapshot!.Generation == 1, "Initial baseline generation is not one.");
    }


    private static void RunningNotReadyRemainsGated()
    {
        var (store, actionId) = StoreWithPrepared();
        var gate = Run(store, new StaticObserver(Fact(ServiceStatus.Running, ReadinessStatus.NotReady)));
        Check(!gate.CanExecuteScmCommands && !gate.IsIntentReconciliationCompleted,
            "Running-but-NotReady service unexpectedly opened the gate.");
        var intent = store.Snapshot!.PendingActions["gitea"];
        Check(intent.ActionId == actionId &&
              intent.Phase == RecoveryActionPhase.ConfirmedRunningAwaitingReadiness &&
              intent.IssuedAtUtc is null,
            "Prepared intent was not preserved as confirmed-running-awaiting-readiness.");
        Check(store.Snapshot.Incidents["gitea"].AttemptsIssued == 0,
            "Prepared observation incorrectly incremented attempt count.");
    }


    private static void UnresolvedPrerequisiteBlocksDependent()
    {
        var sqlIncident = RecoveryIncidentState.StartNewIncident(Now.AddMinutes(-3));
        var appIncident = RecoveryIncidentState.StartNewIncident(Now.AddMinutes(-2));
        var baseline = new BootBaselineState("boot-A", BootTime, Now.AddMinutes(-30), 4);
        var store = new TestStore
        {
            Snapshot = new RecoveryStateSnapshot(2, 5, Now.AddSeconds(-1),
                new Dictionary<string, RecoveryIncidentState>
                {
                    ["sql-default"] = sqlIncident,
                    ["gitea"] = appIncident
                },
                new Dictionary<string, RecoveryActionIntent>(), baseline)
        };
        var observer = new MapObserver(new Dictionary<string, ComponentObservedFact>
        {
            ["sql-default"] = new("sql-default", ServiceStatus.Unknown, ReadinessStatus.Unknown, ObservedAt),
            ["gitea"] = Fact(ServiceStatus.Running, ReadinessStatus.Ready)
        });
        var dependencies = new Dictionary<string, IReadOnlyCollection<string>>
        {
            ["gitea"] = new[] { "sql-default" }
        };
        var pipeline = new StartupReconciliationPipeline(
            new BootReconciliationCoordinator(store),
            new RecoveryStateCoordinator(store),
            observer,
            Policy,
            dependencies);
        var gate = pipeline.RunAsync(
            new SystemBootSnapshot(true, "boot-A", BootTime, Now),
            CancellationToken.None).GetAwaiter().GetResult();

        Check(!gate.CanExecuteScmCommands, "Dependent component was allowed through an unresolved prerequisite.");
        Check(gate.UnresolvedComponentIds.Contains("sql-default") &&
              gate.UnresolvedComponentIds.Contains("gitea"),
            "Unresolved prerequisite and its dependent were not both gated.");
    }

    private static StartupGateState Run(TestStore store, IComponentFactObserver observer)
    {
        var boot = new BootReconciliationCoordinator(store);
        var recovery = new RecoveryStateCoordinator(store);
        var pipeline = new StartupReconciliationPipeline(boot, recovery, observer, Policy);
        return pipeline.RunAsync(
            new SystemBootSnapshot(true, "boot-A", BootTime, Now),
            CancellationToken.None).GetAwaiter().GetResult();
    }

    private static (TestStore Store, Guid ActionId) StoreWithPrepared()
    {
        var incident = RecoveryIncidentState.StartNewIncident(Now.AddMinutes(-2));
        var actionId = Guid.NewGuid();
        var intent = RecoveryActionIntent.Prepare(actionId, "gitea", Now.AddMinutes(-1));
        return (Store(incident, intent), actionId);
    }

    private static (TestStore Store, Guid ActionId) StoreWithIssuedAtLimit()
    {
        var issuedAt = Now.AddMinutes(-1);
        var incident = RecoveryIncidentState.StartNewIncident(Now.AddMinutes(-2)) with
        {
            AttemptsIssued = 3,
            AttemptInProgress = true,
            LastAttemptUtc = issuedAt
        };
        var actionId = Guid.NewGuid();
        var intent = new RecoveryActionIntent(actionId, "gitea", RecoveryActionPhase.Issued,
            Now.AddMinutes(-2), issuedAt);
        return (Store(incident, intent), actionId);
    }

    private static TestStore Store(RecoveryIncidentState incident, RecoveryActionIntent intent)
    {
        var baseline = new BootBaselineState("boot-A", BootTime, Now.AddMinutes(-30), 4);
        var snapshot = new RecoveryStateSnapshot(2, 5, Now.AddSeconds(-1),
            new Dictionary<string, RecoveryIncidentState> { ["gitea"] = incident },
            new Dictionary<string, RecoveryActionIntent> { ["gitea"] = intent },
            baseline);
        return new TestStore { Snapshot = snapshot };
    }

    private static ComponentObservedFact Fact(ServiceStatus status, ReadinessStatus readiness) =>
        new("gitea", status, readiness, ObservedAt, "test observation");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class StaticObserver(ComponentObservedFact fact) : IComponentFactObserver
    {
        public int CallCount { get; private set; }
        public Task<ComponentObservedFact> ObserveAsync(string componentId, CancellationToken ct)
        {
            CallCount++;
            return Task.FromResult(fact);
        }
    }

    private sealed class MapObserver(IReadOnlyDictionary<string, ComponentObservedFact> facts) : IComponentFactObserver
    {
        public Task<ComponentObservedFact> ObserveAsync(string componentId, CancellationToken ct) =>
            Task.FromResult(facts[componentId]);
    }

    private sealed class TestStore : IRecoveryStateStore
    {
        public RecoveryStateSnapshot? Snapshot { get; set; }
        public int SaveCount { get; private set; }
        public int? FailOnSaveNumber { get; set; }

        public ValueTask<RecoveryStateSnapshot?> LoadAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(Snapshot);

        public ValueTask SaveAsync(RecoveryStateSnapshot snapshot, long expectedGeneration,
            CancellationToken cancellationToken)
        {
            if (FailOnSaveNumber == SaveCount + 1)
                throw new IOException("Simulated reconciliation persistence failure.");
            var actual = Snapshot?.Generation ?? 0;
            if (actual != expectedGeneration)
                throw new RecoveryStateConcurrencyException(expectedGeneration, actual);
            Snapshot = snapshot;
            SaveCount++;
            return ValueTask.CompletedTask;
        }
    }
}
