using ServerStartupOrchestrator.Core.Configuration;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Persistence;
using ServerStartupOrchestrator.Core.Scheduling;

namespace ServerStartupOrchestrator.Core.Tests;

public static class DagLaunchSchedulerTests
{
    public static readonly (string Name, Action Run)[] All =
    [
        ("Closed global gate blocks SCM while observations remain projected", Schedule_WhenGlobalGateIsClosed_BlocksAllScmCommandsAndAllowsObservationOnly),
        ("ObserveOnly never triggers a start", Schedule_ObserveOnlyComponent_NeverTriggersStartEvenWhenStoppedAndDependenciesReady),
        ("A blocked dependency branch does not stop an independent branch", Schedule_IndependentBranches_FailedOrBlockedBranchDoesNotStopHealthyBranch),
        ("Running but NotReady parent holds its child", Schedule_ParentRunningButNotReady_HoldsChildInBlockedByDependency),
        ("Unknown or excessive load defers without timeout force-start", Schedule_LoadIsUnknownOrAboveThreshold_DefersLaunchWithoutTimeoutForceStart),
        ("High load does not degrade an already healthy parent", Schedule_HighServerLoad_DoesNotDegradeAlreadyReadyParentComponent),
        ("Manual restoration clears Critical and unblocks children", Schedule_CriticalComponentManuallyRestored_ReturnsToHealthyAndUnblocksChildren),
        ("Selected maintenance pauses only selected components", Schedule_SelectedMaintenancePausesOnlySelectedComponent)
    ];

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-04T12:00:00Z");
    private static readonly RecoveryAttemptPolicy Retry = new(3, TimeSpan.FromSeconds(30));
    private static readonly LoadStabilityPolicy StablePolicy = new(
        TimeSpan.FromSeconds(10), 2, 45, 2, TimeSpan.FromSeconds(10));

    private static void Schedule_WhenGlobalGateIsClosed_BlocksAllScmCommandsAndAllowsObservationOnly()
    {
        var parent = Component("parent");
        var child = Component("child", ["parent"]);
        var facts = Facts(
            Fact("parent", ServiceStatus.Running, ReadinessStatus.Ready),
            Fact("child", ServiceStatus.Stopped, ReadinessStatus.Unknown));
        var run = Run([parent, child], facts, Gate(false), StableSamples());
        Equal(null, run.Result.StartedComponentId);
        Equal(0, run.Commands.StartCount);
        Equal(ScheduledComponentStatus.Healthy, run.Result.Components["parent"].Status);
        Equal(ScheduledComponentStatus.Pending, run.Result.Components["child"].Status);
    }

    private static void Schedule_ObserveOnlyComponent_NeverTriggersStartEvenWhenStoppedAndDependenciesReady()
    {
        var parent = Component("parent");
        var child = Component("child", ["parent"], ManagementPolicy.ObserveOnly);
        var run = Run([parent, child], Facts(
            Fact("parent", ServiceStatus.Running, ReadinessStatus.Ready),
            Fact("child", ServiceStatus.Stopped, ReadinessStatus.Unknown)), Gate(true), StableSamples());
        Equal(0, run.Commands.StartCount);
        Equal(ScheduledComponentStatus.Healthy, run.Result.Components["parent"].Status);
        Equal(ScheduledComponentStatus.ObserveOnly, run.Result.Components["child"].Status);
    }

    private static void Schedule_IndependentBranches_FailedOrBlockedBranchDoesNotStopHealthyBranch()
    {
        var sql = Component("a-sql");
        var oneC = Component("b-onec", ["a-sql"]);
        var rabbit = Component("z-rabbit");
        var snapshot = CriticalSnapshot("a-sql");
        var run = Run([sql, oneC, rabbit], Facts(
            Fact("a-sql", ServiceStatus.Stopped, ReadinessStatus.Unknown),
            Fact("b-onec", ServiceStatus.Stopped, ReadinessStatus.Unknown),
            Fact("z-rabbit", ServiceStatus.Stopped, ReadinessStatus.Unknown)), Gate(true), StableSamples(), snapshot);
        Equal("z-rabbit", run.Result.StartedComponentId);
        Equal(1, run.Commands.StartCount);
        Equal(ScheduledComponentStatus.Critical, run.Result.Components["a-sql"].Status);
        Equal(ScheduledComponentStatus.BlockedByDependency, run.Result.Components["b-onec"].Status);
    }

    private static void Schedule_ParentRunningButNotReady_HoldsChildInBlockedByDependency()
    {
        var parent = Component("parent");
        var child = Component("child", ["parent"]);
        var run = Run([parent, child], Facts(
            Fact("parent", ServiceStatus.Running, ReadinessStatus.NotReady),
            Fact("child", ServiceStatus.Stopped, ReadinessStatus.Unknown)), Gate(true), StableSamples());
        Equal(null, run.Result.StartedComponentId);
        Equal(0, run.Commands.StartCount);
        Equal(ScheduledComponentStatus.AwaitingReadiness, run.Result.Components["parent"].Status);
        Equal(ScheduledComponentStatus.BlockedByDependency, run.Result.Components["child"].Status);
    }

    private static void Schedule_LoadIsUnknownOrAboveThreshold_DefersLaunchWithoutTimeoutForceStart()
    {
        foreach (var samples in new[]
        {
            (IReadOnlyList<ServerLoadSnapshot>)[Sample(null, 0, 2), Sample(10, 0, 1)],
            (IReadOnlyList<ServerLoadSnapshot>)[Sample(10, 0, 2), Sample(95, 0, 1)],
            (IReadOnlyList<ServerLoadSnapshot>)[Sample(10, 0, 2), Sample(12, 0, 1)]
        })
        {
            var run = Run([Component("service")],
                Facts(Fact("service", ServiceStatus.Stopped, ReadinessStatus.Unknown)),
                Gate(true), samples);
            Equal(null, run.Result.StartedComponentId);
            Equal(0, run.Commands.StartCount);
            Equal(ScheduledComponentStatus.DeferredByLoad, run.Result.Components["service"].Status);
            Equal(false, run.Result.LoadDecision!.AllowsStart);
        }
    }

    private static void Schedule_HighServerLoad_DoesNotDegradeAlreadyReadyParentComponent()
    {
        var parent = Component("parent");
        var child = Component("child", ["parent"]);
        var run = Run([parent, child], Facts(
            Fact("parent", ServiceStatus.Running, ReadinessStatus.Ready),
            Fact("child", ServiceStatus.Stopped, ReadinessStatus.Unknown)),
            Gate(true), [Sample(95, 0, 2), Sample(95, 0, 1)]);
        Equal(ScheduledComponentStatus.Healthy, run.Result.Components["parent"].Status);
        Equal(ScheduledComponentStatus.DeferredByLoad, run.Result.Components["child"].Status);
        Equal(0, run.Commands.StartCount);
    }

    private static void Schedule_CriticalComponentManuallyRestored_ReturnsToHealthyAndUnblocksChildren()
    {
        var restored = Component("restored");
        var child = Component("child", ["restored"]);
        var snapshot = CriticalSnapshot("restored");
        var store = new MemoryStore(snapshot);
        var coordinator = new RecoveryStateCoordinator(store);
        var commands = new FakeCommands();
        var scheduler = new DagLaunchScheduler(coordinator, new FakeLoad(StableSamples()),
            commands, Retry, StablePolicy);
        var result = scheduler.ScheduleAsync(new SchedulingCycleContext(
            Gate(true), [restored, child], Facts(
                Fact("restored", ServiceStatus.Running, ReadinessStatus.Ready),
                Fact("child", ServiceStatus.Stopped, ReadinessStatus.Unknown)),
            snapshot, Now), CancellationToken.None).GetAwaiter().GetResult();
        Equal(ScheduledComponentStatus.Healthy, result.Components["restored"].Status);
        Equal("child", result.StartedComponentId);
        Equal(false, store.Snapshot!.Incidents["restored"].IsOpen);
        Equal(1, commands.StartCount);
    }

    private static void Schedule_SelectedMaintenancePausesOnlySelectedComponent()
    {
        var maintenance = Component("a-maintenance");
        var independent = Component("z-independent");
        var run = Run([maintenance, independent], Facts(
            Fact("a-maintenance", ServiceStatus.Stopped, ReadinessStatus.Unknown),
            Fact("z-independent", ServiceStatus.Stopped, ReadinessStatus.Unknown)),
            Gate(true), StableSamples(), maintenance: new HashSet<string>(["a-maintenance"], StringComparer.OrdinalIgnoreCase));

        Equal("z-independent", run.Result.StartedComponentId);
        Equal(1, run.Commands.StartCount);
        Equal(ScheduledComponentStatus.MaintenancePaused, run.Result.Components["a-maintenance"].Status);
        Equal(ScheduledComponentStatus.StartIssued, run.Result.Components["z-independent"].Status);
    }

    private static (SchedulingCycleResult Result, FakeCommands Commands) Run(
        IReadOnlyList<ComponentConfiguration> components,
        IReadOnlyDictionary<string, ComponentObservedFact> facts,
        StartupGateState gate,
        IReadOnlyList<ServerLoadSnapshot> samples,
        RecoveryStateSnapshot? snapshot = null,
        IReadOnlySet<string>? maintenance = null)
    {
        snapshot ??= RecoveryStateSnapshot.Empty(Now);
        var store = new MemoryStore(snapshot);
        var commands = new FakeCommands();
        var scheduler = new DagLaunchScheduler(
            new RecoveryStateCoordinator(store), new FakeLoad(samples), commands, Retry, StablePolicy);
        var result = scheduler.ScheduleAsync(
            new SchedulingCycleContext(gate, components, facts, snapshot, Now, 120, maintenance),
            CancellationToken.None).GetAwaiter().GetResult();
        return (result, commands);
    }

    private static RecoveryStateSnapshot CriticalSnapshot(string id)
    {
        var incident = RecoveryIncidentState.StartNewIncident(Now.AddMinutes(-3)) with
        {
            AttemptsIssued = 3,
            IsCritical = true,
            LastAttemptUtc = Now.AddMinutes(-2)
        };
        return new RecoveryStateSnapshot(2, 1, Now,
            new Dictionary<string, RecoveryIncidentState> { [id] = incident },
            new Dictionary<string, RecoveryActionIntent>());
    }

    private static ComponentConfiguration Component(
        string id,
        string[]? dependencies = null,
        ManagementPolicy policy = ManagementPolicy.StartIfStopped) =>
        new(id, true, ComponentKind.WindowsService, id, null,
            dependencies ?? [], [], ["service-running"], policy,
            120, 120, null, null, null, null, null, null, null, null);

    private static StartupGateState Gate(bool open) =>
        new(true, true, open, RestartKind.OrchestratorRestartOnly,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase), open ? "open" : "closed");

    private static ComponentObservedFact Fact(string id, ServiceStatus status, ReadinessStatus readiness) =>
        new(id, status, readiness, Now.UtcDateTime, null);

    private static IReadOnlyDictionary<string, ComponentObservedFact> Facts(params ComponentObservedFact[] facts) =>
        facts.ToDictionary(f => f.ComponentId, StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyList<ServerLoadSnapshot> StableSamples() =>
        [Sample(10, 0.5, 10), Sample(12, 0.7, 0)];

    private static ServerLoadSnapshot Sample(double? cpu, double? disk, int secondsAgo) =>
        new(cpu, disk, Now.AddSeconds(-secondsAgo));

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
    }

    private sealed class FakeLoad(IReadOnlyList<ServerLoadSnapshot> samples) : IServerLoadProvider
    {
        public ValueTask<IReadOnlyList<ServerLoadSnapshot>> GetWindowAsync(
            TimeSpan window, CancellationToken cancellationToken) => ValueTask.FromResult(samples);
    }

    private sealed class FakeCommands : IComponentCommandExecutor
    {
        public int StartCount { get; private set; }
        public Task StartServiceAsync(string serviceName, CancellationToken cancellationToken)
        {
            StartCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryStore(RecoveryStateSnapshot initial) : IRecoveryStateStore
    {
        public RecoveryStateSnapshot? Snapshot { get; private set; } = initial;

        public ValueTask<RecoveryStateSnapshot?> LoadAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(Snapshot);

        public ValueTask SaveAsync(RecoveryStateSnapshot snapshot, long expectedGeneration,
            CancellationToken cancellationToken)
        {
            var actual = Snapshot?.Generation ?? 0;
            if (actual != expectedGeneration)
                throw new RecoveryStateConcurrencyException(expectedGeneration, actual);
            Snapshot = snapshot;
            return ValueTask.CompletedTask;
        }
    }
}
