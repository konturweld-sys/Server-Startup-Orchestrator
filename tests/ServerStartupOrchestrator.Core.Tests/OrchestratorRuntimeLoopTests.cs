using ServerStartupOrchestrator.Core.Configuration;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Notifications;
using ServerStartupOrchestrator.Core.Persistence;
using ServerStartupOrchestrator.Core.Runtime;
using ServerStartupOrchestrator.Core.Scheduling;

namespace ServerStartupOrchestrator.Core.Tests;

internal static class OrchestratorRuntimeLoopTests
{
    private static readonly DateTimeOffset InitialNow = DateTimeOffset.Parse("2026-12-04T12:00:00Z");
    private static readonly DateTimeOffset BootTime = InitialNow.AddHours(-3);
    private static readonly RecoveryAttemptPolicy Retry = new(3, TimeSpan.FromSeconds(30));
    private static readonly LoadStabilityPolicy LoadPolicy = new(
        TimeSpan.FromSeconds(10), 2, 45, 2, TimeSpan.FromSeconds(10));

    public static IReadOnlyList<(string Name, Action Run)> All =>
    [
        ("Runtime performs startup reconciliation once then runs periodic watchdog cycles", StartupThenPeriodicWatchdog),
        ("OS boot summary retries after an orchestrator-only restart until durable delivery succeeds", StartupSummaryRetriesAfterOrchestratorRestart),
        ("OS boot summary lists every component requiring attention", StartupSummaryReportsProblemComponents),
        ("Recovered is emitted once when an incident closes after Healthy confirmation", RecoveryClosureEmitsRecoveredOnce),
        ("Runtime retries unresolved startup component and unblocks its dependent", UnresolvedComponentRecovers),
        ("Storage corruption during watchdog closes SCM gate and emits Critical event", StorageCorruptionClosesGate),
        ("Notification deduplicator suppresses repeats until cooldown or state change", NotificationDeduplicates),
        ("Critical notifications survive ordinary queue overflow", CriticalNotificationsAreNotDropped),
        ("Slow notification sink never blocks the watchdog producer", SlowSinkDoesNotBlockProducer),
        ("Graceful cancellation preserves confirmed Prepared state without partial snapshot", CancellationPreservesPreparedState),
        ("Runtime reconciles issued-but-stopped action on next tick without blind retry", IssuedStoppedActionReconcilesNextTick)
    ];

    private static void StartupThenPeriodicWatchdog()
    {
        var clock = new FakeClock(InitialNow, cancelAfterDelayCount: 3);
        var store = new MemoryStore();
        var observer = new DelegateObserver((id, _) =>
            Task.FromResult(Fact(id, ServiceStatus.Running, ReadinessStatus.Ready, clock.UtcNow)));
        var boot = new FakeBoot(Boot(clock.UtcNow));
        var sink = new RecordingSink();
        var dispatcher = Dispatcher(sink);
        var consumer = dispatcher.RunAsync(CancellationToken.None);
        var components = Enumerable.Range(1, 15)
            .Select(index => Component($"worker-{index:00}", ManagementPolicy.ObserveOnly))
            .ToArray();
        var runtime = Runtime(Config(components, stabilization: 5), store, observer, boot,
            new FakeLoad(clock), new FakeCommands(), dispatcher, clock);

        using var stop = new CancellationTokenSource();
        clock.Attach(stop);
        runtime.RunAsync(stop.Token).GetAwaiter().GetResult();
        dispatcher.DisposeAsync().AsTask().GetAwaiter().GetResult();
        consumer.GetAwaiter().GetResult();

        var summary = sink.Items.Single(item => item.EventCode == "OsBootSummary");
        Equal(true, summary.Reason.Contains("15/15 components healthy", StringComparison.Ordinal));
        Equal(1, sink.Items.Count); // No per-component Healthy messages across two watchdog cycles.
        Equal(1, boot.CallCount);
        Equal(30, observer.CallCount);
        Equal(1, store.SaveCount); // One boot baseline commit; watchdog ticks do not rewrite it.
        Equal(TimeSpan.FromSeconds(5), clock.Delays[0]);
        Equal(TimeSpan.FromSeconds(30), clock.Delays[1]);
        Equal(TimeSpan.FromSeconds(30), clock.Delays[2]);
    }

    private static void StartupSummaryRetriesAfterOrchestratorRestart()
    {
        var baseline = new BootBaselineState("boot-A", BootTime, InitialNow.AddMinutes(-5), 1);
        var initial = new RecoveryStateSnapshot(2, 1, InitialNow.AddMinutes(-1),
            new Dictionary<string, RecoveryIncidentState>(),
            new Dictionary<string, RecoveryActionIntent>(), baseline);
        var store = new MemoryStore(initial);
        var sink = new FailOnceSink();
        var components = new[] { Component("worker", ManagementPolicy.ObserveOnly) };

        var firstClock = new FakeClock(InitialNow, cancelAfterDelayCount: 1);
        var firstDispatcher = Dispatcher(sink);
        var firstRuntime = Runtime(Config(components), store,
            new DelegateObserver((id, _) => Task.FromResult(
                Fact(id, ServiceStatus.Running, ReadinessStatus.Ready, firstClock.UtcNow))),
            new FakeBoot(Boot(firstClock.UtcNow)), new FakeLoad(firstClock),
            new FakeCommands(), firstDispatcher, firstClock);

        using (var firstStop = new CancellationTokenSource())
        {
            firstClock.Attach(firstStop);
            firstRuntime.RunAsync(firstStop.Token).GetAwaiter().GetResult();
        }
        firstDispatcher.DisposeAsync().AsTask().GetAwaiter().GetResult();

        // The same OS BootId is observed after a service-only restart. The first
        // durable write failed, so the second runtime must retry the same event.
        var secondClock = new FakeClock(InitialNow.AddMinutes(1), cancelAfterDelayCount: 1);
        var secondDispatcher = Dispatcher(sink);
        var secondRuntime = Runtime(Config(components), store,
            new DelegateObserver((id, _) => Task.FromResult(
                Fact(id, ServiceStatus.Running, ReadinessStatus.Ready, secondClock.UtcNow))),
            new FakeBoot(Boot(secondClock.UtcNow)), new FakeLoad(secondClock),
            new FakeCommands(), secondDispatcher, secondClock);

        using (var secondStop = new CancellationTokenSource())
        {
            secondClock.Attach(secondStop);
            secondRuntime.RunAsync(secondStop.Token).GetAwaiter().GetResult();
        }
        secondDispatcher.DisposeAsync().AsTask().GetAwaiter().GetResult();

        Equal(2, sink.Attempts.Count);
        Equal(sink.Attempts[0], sink.Attempts[1]);
        Equal(1, sink.Delivered.Count);
        Equal("OsBootSummary", sink.Delivered[0].EventCode);
    }

    private static void StartupSummaryReportsProblemComponents()
    {
        var clock = new FakeClock(InitialNow, cancelAfterDelayCount: 1);
        var store = new MemoryStore();
        var observer = new DelegateObserver((id, _) =>
            Task.FromResult(Fact(id, ServiceStatus.Running, ReadinessStatus.NotReady, clock.UtcNow)));
        var sink = new RecordingSink();
        var dispatcher = Dispatcher(sink);
        var consumer = dispatcher.RunAsync(CancellationToken.None);
        var components = new[]
        {
            Component("alpha", ManagementPolicy.ObserveOnly),
            Component("beta", ManagementPolicy.ObserveOnly)
        };
        var runtime = Runtime(Config(components), store, observer,
            new FakeBoot(Boot(clock.UtcNow)), new FakeLoad(clock), new FakeCommands(), dispatcher, clock);

        using var stop = new CancellationTokenSource();
        clock.Attach(stop);
        try { runtime.RunAsync(stop.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        dispatcher.DisposeAsync().AsTask().GetAwaiter().GetResult();
        consumer.GetAwaiter().GetResult();

        var summary = sink.Items.Single(item => item.EventCode == "OsBootSummary");
        Equal(OrchestratorEventSeverity.Warning, summary.Severity);
        Equal("AttentionRequired", summary.State);
        Equal(true, summary.Reason.Contains("alpha", StringComparison.Ordinal));
        Equal(true, summary.Reason.Contains("beta", StringComparison.Ordinal));
        Equal(1, sink.Items.Count(item => item.EventCode == "OsBootSummary"));
    }

    private static void RecoveryClosureEmitsRecoveredOnce()
    {
        var clock = new FakeClock(InitialNow, cancelAfterDelayCount: 2);
        var incident = RecoveryIncidentState.StartNewIncident(InitialNow.AddMinutes(-2));
        var baseline = new BootBaselineState("boot-A", BootTime, InitialNow.AddMinutes(-5), 1);
        var initial = new RecoveryStateSnapshot(2, 1, InitialNow.AddMinutes(-1),
            new Dictionary<string, RecoveryIncidentState> { ["service"] = incident },
            new Dictionary<string, RecoveryActionIntent>(), baseline);
        var store = new MemoryStore(initial);
        var observer = new DelegateObserver((id, call) =>
            Task.FromResult(call == 1
                ? Fact(id, ServiceStatus.Running, ReadinessStatus.NotReady, clock.UtcNow)
                : Fact(id, ServiceStatus.Running, ReadinessStatus.Ready, clock.UtcNow)));
        var sink = new RecordingSink();
        var dispatcher = Dispatcher(sink);
        var consumer = dispatcher.RunAsync(CancellationToken.None);
        var runtime = Runtime(Config([Component("service", ManagementPolicy.ObserveOnly)]),
            store, observer, new FakeBoot(Boot(clock.UtcNow)), new FakeLoad(clock),
            new FakeCommands(), dispatcher, clock);

        using var stop = new CancellationTokenSource();
        clock.Attach(stop);
        try { runtime.RunAsync(stop.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        dispatcher.DisposeAsync().AsTask().GetAwaiter().GetResult();
        consumer.GetAwaiter().GetResult();

        Equal(false, store.Snapshot!.Incidents["service"].IsOpen);
        Equal(1, sink.Items.Count(item => item.EventCode == "Recovered"));
        var recovered = sink.Items.Single(item => item.EventCode == "Recovered");
        Equal(incident.IncidentId, recovered.IncidentId);
        Equal("Healthy", recovered.State);
        Equal(OrchestratorEventSeverity.Information, recovered.Severity);
    }

    private static void UnresolvedComponentRecovers()
    {
        var clock = new FakeClock(InitialNow, cancelAfterDelayCount: 1);
        var parentIncident = RecoveryIncidentState.StartNewIncident(InitialNow.AddMinutes(-3));
        var baseline = new BootBaselineState("boot-A", BootTime, InitialNow.AddMinutes(-5), 4);
        var initial = new RecoveryStateSnapshot(2, 4, InitialNow.AddMinutes(-1),
            new Dictionary<string, RecoveryIncidentState> { ["parent"] = parentIncident },
            new Dictionary<string, RecoveryActionIntent>(), baseline);
        var store = new MemoryStore(initial);
        var observer = new DelegateObserver((id, call) =>
        {
            if (id == "parent" && call == 1)
                return Task.FromResult(Fact(id, ServiceStatus.Unknown, ReadinessStatus.Unknown, clock.UtcNow));
            return Task.FromResult(id == "parent"
                ? Fact(id, ServiceStatus.Running, ReadinessStatus.Ready, clock.UtcNow)
                : Fact(id, ServiceStatus.Stopped, ReadinessStatus.Unknown, clock.UtcNow));
        });
        var components = new[] { Component("parent"), Component("child", dependencies: ["parent"]) };
        var dispatcher = Dispatcher(new RecordingSink());
        var commands = new FakeCommands();
        var runtime = Runtime(Config(components), store, observer,
            new FakeBoot(Boot(clock.UtcNow)), new FakeLoad(clock), commands, dispatcher, clock,
            new Dictionary<string, IReadOnlyCollection<string>>
            {
                ["child"] = new[] { "parent" }
            });

        using var stop = new CancellationTokenSource();
        clock.Attach(stop);
        runtime.RunAsync(stop.Token).GetAwaiter().GetResult();

        Equal(1, commands.StartCount);
        Equal(false, store.Snapshot!.Incidents["parent"].IsOpen);
        Equal(4L, store.Snapshot.BootBaseline!.Generation); // Retry reconciliation did not rewrite the boot baseline.
        Equal(RecoveryActionPhase.Issued, store.Snapshot.PendingActions["child"].Phase);
        Equal(3, observer.CallCount); // One startup reconciliation observation, then one full watchdog observation of both components.
    }

    private static void StorageCorruptionClosesGate()
    {
        var clock = new FakeClock(InitialNow, cancelAfterDelayCount: 1);
        var baseline = new BootBaselineState("boot-A", BootTime, InitialNow.AddMinutes(-5), 1);
        var store = new MemoryStore(new RecoveryStateSnapshot(2, 1, InitialNow.AddMinutes(-1),
            new Dictionary<string, RecoveryIncidentState>(),
            new Dictionary<string, RecoveryActionIntent>(), baseline));
        var observer = new DelegateObserver((id, _) =>
        {
            store.FailLoads = true;
            return Task.FromResult(Fact(id, ServiceStatus.Stopped, ReadinessStatus.Unknown, clock.UtcNow));
        });
        var sink = new RecordingSink();
        var dispatcher = Dispatcher(sink);
        var dispatchTask = dispatcher.RunAsync(CancellationToken.None);
        var commands = new FakeCommands();
        var components = new[] { Component("service") };
        var runtime = Runtime(Config(components), store, observer, new FakeBoot(Boot(clock.UtcNow)),
            new FakeLoad(clock), commands, dispatcher, clock);

        using var stop = new CancellationTokenSource();
        clock.Attach(stop);
        runtime.RunAsync(stop.Token).GetAwaiter().GetResult();
        dispatcher.DisposeAsync().AsTask().GetAwaiter().GetResult();
        dispatchTask.GetAwaiter().GetResult();

        Equal(0, commands.StartCount);
        Equal(true, sink.Items.Any(item => item.Severity == OrchestratorEventSeverity.Critical &&
            item.EventCode == "RecoveryStateLoadFailed"));
    }

    private static void NotificationDeduplicates()
    {
        var deduplicator = new NotificationDeduplicator(TimeSpan.FromMinutes(60));
        var incident = Guid.NewGuid();
        OrchestratorEvent Event(int minute, string state, string reason = "same reason") =>
            new(Guid.NewGuid(), InitialNow.AddMinutes(minute), "gitea", incident,
                "ComponentState", state, reason, OrchestratorEventSeverity.Warning);

        Equal(true, deduplicator.ShouldDispatch(Event(0, "DeferredByLoad")));
        Equal(false, deduplicator.ShouldDispatch(Event(1, "DeferredByLoad")));
        Equal(true, deduplicator.ShouldDispatch(Event(2, "DeferredByLoad", "CPU threshold exceeded")));
        Equal(true, deduplicator.ShouldDispatch(Event(3, "Healthy", "readiness restored")));
        Equal(true, deduplicator.ShouldDispatch(Event(4, "Critical", "attempt limit reached")));
        Equal(false, deduplicator.ShouldDispatch(Event(60, "Critical", "attempt limit reached")));
        Equal(true, deduplicator.ShouldDispatch(Event(64, "Critical", "attempt limit reached")));
    }

    private static void CriticalNotificationsAreNotDropped()
    {
        var sink = new RecordingSink();
        var dispatcher = new DiagnosticNotificationDispatcher(sink,
            new DiagnosticNotificationPolicy(TimeSpan.Zero, 1, 1, TimeSpan.Zero));
        var criticalOne = Event("critical-one", InitialNow) with { Severity = OrchestratorEventSeverity.Critical };
        var warningOne = Event("warning-one", InitialNow.AddSeconds(1));
        var warningTwo = Event("warning-two", InitialNow.AddSeconds(2));
        var criticalTwo = Event("critical-two", InitialNow.AddSeconds(3)) with { Severity = OrchestratorEventSeverity.Critical };

        Equal(true, dispatcher.TryEnqueue(criticalOne));
        Equal(true, dispatcher.TryEnqueue(warningOne));
        Equal(true, dispatcher.TryEnqueue(warningTwo));
        Equal(true, dispatcher.TryEnqueue(criticalTwo));
        dispatcher.DisposeAsync().AsTask().GetAwaiter().GetResult();
        dispatcher.RunAsync(CancellationToken.None).GetAwaiter().GetResult();

        Equal(true, sink.Items.Any(item => item.EventId == criticalOne.EventId));
        Equal(true, sink.Items.Any(item => item.EventId == criticalTwo.EventId));
        Equal(false, sink.Items.Any(item => item.EventId == warningOne.EventId));
        Equal(true, sink.Items.Any(item => item.EventId == warningTwo.EventId));
    }

    private static void SlowSinkDoesNotBlockProducer()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new List<string>();
        var firstAttempts = 0;
        var sink = new DelegateSink(async (item, ct) =>
        {
            if (item.ComponentId == "first")
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                if (Interlocked.Increment(ref firstAttempts) == 1)
                    throw new IOException("Simulated transient Telegram failure.");
            }
            delivered.Add(item.ComponentId);
        });
        var dispatcher = new DiagnosticNotificationDispatcher(sink,
            new DiagnosticNotificationPolicy(TimeSpan.FromMinutes(60), 2, 2, TimeSpan.Zero));
        var worker = dispatcher.RunAsync(CancellationToken.None);
        Equal(true, dispatcher.TryEnqueue(Event("first", InitialNow)));
        entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();

        Equal(true, dispatcher.TryEnqueue(Event("second", InitialNow.AddSeconds(1))));
        Equal(true, dispatcher.TryEnqueue(Event("third", InitialNow.AddSeconds(2))));
        Equal(true, dispatcher.TryEnqueue(Event("fourth", InitialNow.AddSeconds(3))));

        release.TrySetResult();
        dispatcher.DisposeAsync().AsTask().GetAwaiter().GetResult();
        worker.GetAwaiter().GetResult();
        Equal(2, firstAttempts);
        Equal("first,third,fourth", string.Join(",", delivered));
    }

    private static void CancellationPreservesPreparedState()
    {
        var clock = new FakeClock(InitialNow, cancelAfterDelayCount: int.MaxValue);
        var baseline = new BootBaselineState("boot-A", BootTime, InitialNow.AddMinutes(-5), 1);
        var store = new MemoryStore(new RecoveryStateSnapshot(2, 1, InitialNow.AddMinutes(-1),
            new Dictionary<string, RecoveryIncidentState>(),
            new Dictionary<string, RecoveryActionIntent>(), baseline));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commands = new BlockingCommands(entered);
        var components = new[] { Component("service") };
        var dispatcher = Dispatcher(new RecordingSink());
        var runtime = Runtime(Config(components), store,
            new DelegateObserver((id, _) => Task.FromResult(Fact(id, ServiceStatus.Stopped, ReadinessStatus.Unknown, clock.UtcNow))),
            new FakeBoot(Boot(clock.UtcNow)), new FakeLoad(clock), commands, dispatcher, clock);

        using var cancellation = new CancellationTokenSource();
        var run = runtime.RunAsync(cancellation.Token);
        entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        cancellation.Cancel();
        try { run.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }

        Equal(1, store.Snapshot!.PendingActions.Count);
        Equal(RecoveryActionPhase.Prepared, store.Snapshot.PendingActions["service"].Phase);
        Equal(true, RecoveryStateSnapshotValidator.Validate(store.Snapshot).IsValid);
    }

    private static void IssuedStoppedActionReconcilesNextTick()
    {
        var clock = new FakeClock(InitialNow, cancelAfterDelayCount: 2);
        var baseline = new BootBaselineState("boot-A", BootTime, InitialNow.AddMinutes(-5), 1);
        var store = new MemoryStore(new RecoveryStateSnapshot(2, 1, InitialNow.AddMinutes(-1),
            new Dictionary<string, RecoveryIncidentState>(),
            new Dictionary<string, RecoveryActionIntent>(), baseline));
        var observer = new DelegateObserver((id, _) =>
            Task.FromResult(Fact(id, ServiceStatus.Stopped, ReadinessStatus.Unknown, clock.UtcNow)));
        var commands = new FakeCommands();
        var runtime = Runtime(Config([Component("service")]), store, observer,
            new FakeBoot(Boot(clock.UtcNow)), new FakeLoad(clock), commands,
            Dispatcher(new RecordingSink()), clock);

        using var stop = new CancellationTokenSource();
        clock.Attach(stop);
        runtime.RunAsync(stop.Token).GetAwaiter().GetResult();

        Equal(1, commands.StartCount);
        Equal(0, store.Snapshot!.PendingActions.Count);
        Equal(1, store.Snapshot.Incidents["service"].AttemptsIssued);
        Equal(true, store.Snapshot.Incidents["service"].IsOpen);
        Equal(RecoveryActionResolution.FailedAfterIssue,
            store.Snapshot.Incidents["service"].LastActionResolution);
        Equal(TimeSpan.FromSeconds(30), clock.Delays[0]);
        Equal(TimeSpan.FromSeconds(30), clock.Delays[1]);
    }

    private static OrchestratorRuntimeLoop Runtime(
        OrchestratorConfiguration config,
        MemoryStore store,
        IComponentFactObserver observer,
        ISystemBootSnapshotProvider boot,
        IServerLoadProvider load,
        IComponentCommandExecutor commands,
        DiagnosticNotificationDispatcher dispatcher,
        IOrchestratorClock clock,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>>? dependencies = null)
    {
        var recovery = new RecoveryStateCoordinator(store);
        var pipeline = new StartupReconciliationPipeline(new BootReconciliationCoordinator(store),
            recovery, observer, Retry, dependencies);
        var scheduler = new DagLaunchScheduler(recovery, load, commands, Retry, LoadPolicy);
        return new OrchestratorRuntimeLoop(config, pipeline, boot, observer, recovery,
            scheduler, dispatcher, clock, maximumConcurrentObservations: 4);
    }

    private static OrchestratorConfiguration Config(
        IReadOnlyList<ComponentConfiguration> components,
        int stabilization = 0) =>
        new(
            new GeneralConfiguration(true, false, true, 30, stabilization, 1, 10, 180,
                45, 2, 120, 5, 3, 30, "state"),
            new MaintenanceConfiguration(false, "All", []),
            new TelegramConfiguration(false, true, null, null, 8, 3, 60, "queue"),
            new LoggingConfiguration(true, true, "logs", "Information", 20, 10),
            components, components.Select(component => component.Id).ToArray());

    private static ComponentConfiguration Component(
        string id,
        ManagementPolicy policy = ManagementPolicy.StartIfStopped,
        string[]? dependencies = null) =>
        new(id, true, ComponentKind.WindowsService, id, null, dependencies ?? [], [],
            ["service-running"], policy, 120, 5, null, null, null, null, null, null, null, null);

    private static SystemBootSnapshot Boot(DateTimeOffset now) =>
        new(true, "boot-A", BootTime, now);

    private static ComponentObservedFact Fact(
        string id, ServiceStatus status, ReadinessStatus readiness, DateTimeOffset now) =>
        new(id, status, readiness, now.UtcDateTime, null);

    private static DiagnosticNotificationDispatcher Dispatcher(IOrchestratorEventSink sink) =>
        new(sink, new DiagnosticNotificationPolicy(TimeSpan.FromMinutes(60), 32, 2, TimeSpan.Zero));

    private static OrchestratorEvent Event(string id, DateTimeOffset at) =>
        new(Guid.NewGuid(), at, id, null, "test", "Warning", "test event", OrchestratorEventSeverity.Warning);

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
    }

    private sealed class FakeClock(DateTimeOffset initial, int cancelAfterDelayCount) : IOrchestratorClock
    {
        private long _ticks;
        private int _delayCount;
        public List<TimeSpan> Delays { get; } = [];
        public DateTimeOffset UtcNow => initial.AddTicks(_ticks);
        public DateTimeOffset GetUtcNow() => UtcNow;
        public long GetTimestamp() => _ticks;
        public TimeSpan GetElapsedTime(long startingTimestamp) => TimeSpan.FromTicks(_ticks - startingTimestamp);
        public void Advance(TimeSpan duration) => _ticks += duration.Ticks;
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Delays.Add(delay);
            _ticks += delay.Ticks;
            _delayCount++;
            if (_delayCount >= cancelAfterDelayCount)
                _cancel?.Cancel();
            return Task.CompletedTask;
        }
        private CancellationTokenSource? _cancel;
        public void Attach(CancellationTokenSource cancellation) => _cancel = cancellation;
    }

    private sealed class FakeBoot(SystemBootSnapshot snapshot) : ISystemBootSnapshotProvider
    {
        public int CallCount { get; private set; }
        public ValueTask<SystemBootSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
        {
            CallCount++;
            return ValueTask.FromResult(snapshot);
        }
    }

    private sealed class DelegateObserver(Func<string, int, Task<ComponentObservedFact>> observe) : IComponentFactObserver
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _calls =
            new(StringComparer.OrdinalIgnoreCase);
        public int CallCount => _calls.Values.Sum();
        public Task<ComponentObservedFact> ObserveAsync(string componentId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var count = _calls.AddOrUpdate(componentId, 1, (_, previous) => previous + 1);
            return observe(componentId, count);
        }
    }

    private sealed class FakeLoad(FakeClock clock) : IServerLoadProvider
    {
        public ValueTask<IReadOnlyList<ServerLoadSnapshot>> GetWindowAsync(TimeSpan window, CancellationToken cancellationToken)
        {
            IReadOnlyList<ServerLoadSnapshot> samples =
            [
                new(10, 0.5, clock.UtcNow.AddSeconds(-10)),
                new(12, 0.7, clock.UtcNow)
            ];
            return ValueTask.FromResult(samples);
        }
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

    private sealed class BlockingCommands(TaskCompletionSource entered) : IComponentCommandExecutor
    {
        public async Task StartServiceAsync(string serviceName, CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class MemoryStore(RecoveryStateSnapshot? initial = null) : IRecoveryStateStore
    {
        public RecoveryStateSnapshot? Snapshot { get; private set; } = initial;
        public int SaveCount { get; private set; }
        public bool FailLoads { get; set; }
        public ValueTask<RecoveryStateSnapshot?> LoadAsync(CancellationToken cancellationToken)
        {
            if (FailLoads) throw new RecoveryStateCorruptException("Injected corrupt state file.");
            return ValueTask.FromResult(Snapshot);
        }
        public ValueTask SaveAsync(RecoveryStateSnapshot snapshot, long expectedGeneration, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var actual = Snapshot?.Generation ?? 0;
            if (actual != expectedGeneration)
                throw new RecoveryStateConcurrencyException(expectedGeneration, actual);
            Snapshot = snapshot;
            SaveCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailOnceSink : IOrchestratorEventSink
    {
        private bool _failed;
        public List<Guid> Attempts { get; } = [];
        public List<OrchestratorEvent> Delivered { get; } = [];

        public ValueTask DeliverAsync(OrchestratorEvent item, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Attempts.Add(item.EventId);
            if (!_failed)
            {
                _failed = true;
                throw new IOException("Injected durable sink failure before the boot summary was committed.");
            }

            Delivered.Add(item);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingSink : IOrchestratorEventSink
    {
        public List<OrchestratorEvent> Items { get; } = [];
        public ValueTask DeliverAsync(OrchestratorEvent item, CancellationToken cancellationToken)
        {
            Items.Add(item);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DelegateSink(Func<OrchestratorEvent, CancellationToken, ValueTask> deliver) : IOrchestratorEventSink
    {
        public ValueTask DeliverAsync(OrchestratorEvent item, CancellationToken cancellationToken) =>
            deliver(item, cancellationToken);
    }
}
