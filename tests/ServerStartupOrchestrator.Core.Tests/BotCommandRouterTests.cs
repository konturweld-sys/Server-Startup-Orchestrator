using ServerStartupOrchestrator.Core.Commands;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Persistence;
using ServerStartupOrchestrator.Core.Runtime;
using ServerStartupOrchestrator.Core.Scheduling;

namespace ServerStartupOrchestrator.Core.Tests;

public static class BotCommandRouterTests
{
    private static readonly DateTimeOffset Now =
        DateTimeOffset.Parse("2026-12-04T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    public static IReadOnlyList<(string Name, Action Run)> All { get; } =
    [
        ("Unauthorized chat is silently ignored", UnauthorizedChatIsIgnored),
        ("Status reads the published snapshot without probing", StatusUsesPublishedSnapshot),
        ("Plan reboot commits marker with next generation", PlanRebootCommitsMarker),
        ("Plan reboot menu alias with underscore is accepted", PlanRebootMenuAliasIsAccepted),
        ("Plan reboot rejects duration above configured maximum", PlanRebootRejectsMaximumExceeded),
        ("Plan reboot rejects missing boot baseline", PlanRebootRejectsMissingBaseline),
        ("Incident command returns persisted incident details", IncidentCommandReturnsDetails),
        ("Stale message is rejected before state mutation", StaleMessageIsRejected),
        ("Status diagnostics are HTML encoded", DiagnosticsAreHtmlEncoded),
        ("Cancel without marker does not write or increment generation", CancelWithoutMarkerIsNoOp),
        ("Generation conflict is retried against a fresh read", GenerationConflictIsRetried),
        ("Per-chat command rate limit ignores rapid repeats", RateLimitIgnoresRapidRepeat),
        ("Plan reboot rejects indeterminate boot reconciliation", PlanRebootRejectsIndeterminateBoot),
        ("Cancel reboot clears active marker with next generation", CancelActiveMarkerCommits),
        ("Status returns all 15 configured components", StatusIncludesAll15Components),
        ("Maintenance command lists all components and current state", MaintenanceListShowsState),
        ("Maintenance command enables one component for a duration", MaintenanceEnablesSelectedComponent),
        ("Maintenance command enables all components", MaintenanceEnablesAllComponents),
        ("Maintenance command disables only selected component", MaintenanceDisablesSelectedComponent)
    ];

    private static void UnauthorizedChatIsIgnored()
    {
        var store = new MemoryStore(CreateState(withBaseline: true));
        var router = CreateRouter(store);
        var response = router.HandleAsync(Command(999, "/plan-reboot 10")).AsTask().GetAwaiter().GetResult();

        Equal(false, response.ShouldReply);
        Equal(0, store.SaveCount);
    }

    private static void StatusUsesPublishedSnapshot()
    {
        var store = new MemoryStore(CreateState(withBaseline: true));
        var provider = new FixedStatusProvider(CreateStatusSnapshot("<diagnostic>"));
        var localTimeZone = TimeZoneInfo.CreateCustomTimeZone(
            "Test UTC+03", TimeSpan.FromHours(3), "Test UTC+03", "Test UTC+03");
        var router = CreateRouter(store, provider, localTimeZone: localTimeZone);
        var response = router.HandleAsync(Command(100, "/status")).AsTask().GetAwaiter().GetResult();

        Equal(true, response.ShouldReply);
        Contains("Обновлён UTC: 2026-12-04T12:00:00.0000000+00:00", response.ReplyText);
        Contains("Обновлён LOCAL: 2026-12-04 15:00:00 +03:00", response.ReplyText);
        Contains("Запущен UTC: 2026-12-04T11:58:00.0000000+00:00", response.ReplyText);
        Contains("Запущен LOCAL: 2026-12-04 14:58:00 +03:00", response.ReplyText);
        Contains("CPU 12.5%", response.ReplyText);
        Contains("SCM gate: OPEN", response.ReplyText);
        Contains("gitea", response.ReplyText);
    }

    private static void StatusIncludesAll15Components()
    {
        var components = Enumerable.Range(1, 15)
            .Select(index => new ComponentRuntimeStatusItem(
                $"component-{index:00}",
                ManagementPolicy.ObserveOnly,
                ServiceStatus.Running,
                ReadinessStatus.Ready,
                ScheduledComponentStatus.Healthy,
                null,
                0,
                3,
                "healthy"))
            .ToArray();
        var store = new MemoryStore(CreateState(withBaseline: true));
        var router = CreateRouter(store, new FixedStatusProvider(CreateStatusSnapshot("diagnostic", components)));
        var response = router.HandleAsync(Command(100, "/status")).AsTask().GetAwaiter().GetResult();

        Equal(true, response.ShouldReply);
        foreach (var component in components)
            Contains(component.Id, response.ReplyText);
        Equal(15, components.Length);
    }

    private static void PlanRebootCommitsMarker()
    {
        var store = new MemoryStore(CreateState(withBaseline: true));
        var router = CreateRouter(store);
        var response = router.HandleAsync(Command(100, "/plan-reboot 15 Windows patching")).AsTask().GetAwaiter().GetResult();

        Equal(true, response.ShouldReply);
        Equal(false, response.IsError);
        Equal(1, store.SaveCount);
        Equal(2L, store.Snapshot!.Generation);
        Equal("boot-1", store.Snapshot.ActiveRebootMarker!.ExpectedPreviousBootId);
        Equal(Now.AddMinutes(15), store.Snapshot.ActiveRebootMarker.ExpiresAtUtc);
        Equal("Windows patching", store.Snapshot.ActiveRebootMarker.Reason);
    }

    private static void PlanRebootMenuAliasIsAccepted()
    {
        var store = new MemoryStore(CreateState(withBaseline: true));
        var router = CreateRouter(store);
        var response = router.HandleAsync(Command(100, "/plan_reboot 5 maintenance"), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        Equal(true, response.ShouldReply);
        Equal(false, response.IsError);
        Equal(1, store.SaveCount);
    }

    private static void PlanRebootRejectsMaximumExceeded()
    {
        var store = new MemoryStore(CreateState(withBaseline: true));
        var router = CreateRouter(store);
        var response = router.HandleAsync(Command(100, "/plan-reboot 121")).AsTask().GetAwaiter().GetResult();

        Equal(true, response.IsError);
        Equal(0, store.SaveCount);
        Equal(1L, store.Snapshot!.Generation);
    }

    private static void IncidentCommandReturnsDetails()
    {
        var store = new MemoryStore(CreateState(withBaseline: true, withIncident: true));
        var router = CreateRouter(store);
        var response = router.HandleAsync(Command(100, "/incident gitea")).AsTask().GetAwaiter().GetResult();

        Equal(true, response.ShouldReply);
        Contains("Карточка инцидента", response.ReplyText);
        Contains("Generation: 1", response.ReplyText);
        Contains("Попыток Issued: 0", response.ReplyText);
    }

    private static void PlanRebootRejectsMissingBaseline()
    {
        var store = new MemoryStore(CreateState(withBaseline: false));
        var router = CreateRouter(store);
        var response = router.HandleAsync(Command(100, "/plan-reboot 15")).AsTask().GetAwaiter().GetResult();

        Equal(true, response.IsError);
        Equal(0, store.SaveCount);
        Equal(1L, store.Snapshot!.Generation);
    }

    private static void StaleMessageIsRejected()
    {
        var store = new MemoryStore(CreateState(withBaseline: true));
        var router = CreateRouter(store);
        var response = router.HandleAsync(Command(100, "/plan-reboot 15", Now.AddMinutes(-3))).AsTask().GetAwaiter().GetResult();

        Equal(true, response.IsError);
        Contains("устарело", response.ReplyText);
        Equal(0, store.SaveCount);
    }

    private static void DiagnosticsAreHtmlEncoded()
    {
        var store = new MemoryStore(CreateState(withBaseline: true));
        var router = CreateRouter(store, new FixedStatusProvider(CreateStatusSnapshot("<bad>&")));
        var response = router.HandleAsync(Command(100, "/status")).AsTask().GetAwaiter().GetResult();

        Contains("&lt;bad&gt;&amp;", response.ReplyText);
        Equal(false, response.ReplyText.Contains("<bad>&", StringComparison.Ordinal));
    }

    private static void CancelWithoutMarkerIsNoOp()
    {
        var store = new MemoryStore(CreateState(withBaseline: true));
        var router = CreateRouter(store);
        var response = router.HandleAsync(Command(100, "/cancel-reboot")).AsTask().GetAwaiter().GetResult();

        Equal(false, response.IsError);
        Contains("отсутствует", response.ReplyText);
        Equal(0, store.SaveCount);
        Equal(1L, store.Snapshot!.Generation);
    }

    private static void GenerationConflictIsRetried()
    {
        var store = new MemoryStore(CreateState(withBaseline: true)) { ConflictOnce = true };
        var coordinator = new RebootMarkerCoordinator(store, 120, new FixedTimeProvider(Now));
        var result = coordinator.ScheduleAsync(5, "test", CancellationToken.None).AsTask().GetAwaiter().GetResult();

        Equal(true, result.Succeeded);
        Equal(1, store.SaveCount);
        Equal(2L, store.Snapshot!.Generation);
    }

    private static void RateLimitIgnoresRapidRepeat()
    {
        var router = CreateRouter(new MemoryStore(CreateState(withBaseline: true)));
        var first = router.HandleAsync(Command(100, "/help")).AsTask().GetAwaiter().GetResult();
        var second = router.HandleAsync(Command(100, "/help")).AsTask().GetAwaiter().GetResult();

        Equal(true, first.ShouldReply);
        Equal(false, second.ShouldReply);
    }

    private static void CancelActiveMarkerCommits()
    {
        var original = CreateState(withBaseline: true);
        var marker = new PlannedRebootMarker(
            Guid.NewGuid(), "boot-1", Now.AddMinutes(-1), Now.AddMinutes(10), "planned maintenance");
        var withMarker = new RecoveryStateSnapshot(
            original.SchemaVersion,
            original.Generation,
            original.SavedAtUtc,
            original.Incidents,
            original.PendingActions,
            original.BootBaseline,
            marker,
            original.LastBootSession);
        var store = new MemoryStore(withMarker);
        var router = CreateRouter(store);
        var response = router.HandleAsync(Command(100, "/cancel_reboot"), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        Equal(true, response.ShouldReply);
        Equal(false, response.IsError);
        Equal(1, store.SaveCount);
        Equal(2L, store.Snapshot!.Generation);
        Equal(null, store.Snapshot.ActiveRebootMarker);
    }

    private static void PlanRebootRejectsIndeterminateBoot()
    {
        var store = new MemoryStore(CreateState(withBaseline: true, indeterminateBoot: true));
        var coordinator = new RebootMarkerCoordinator(store, 120, new FixedTimeProvider(Now));
        var result = coordinator.ScheduleAsync(10, "maintenance", CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        Equal(false, result.Succeeded);
        Contains("Indeterminate", result.Message);
        Equal(0, store.SaveCount);
    }


    private static void MaintenanceListShowsState()
    {
        var manager = CreateMaintenanceManager();
        manager.InitializeAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        manager.EnableAsync(["rabbitmq"], 60, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var router = CreateRouter(new MemoryStore(CreateState(withBaseline: true)), maintenanceManager: manager);

        var response = router.HandleAsync(Command(100, "/maintenance list")).AsTask().GetAwaiter().GetResult();

        Equal(true, response.ShouldReply);
        Contains("rabbitmq", response.ReplyText);
        Contains("включён до", response.ReplyText);
        Contains("gitea", response.ReplyText);
        Contains("выключен", response.ReplyText);
    }

    private static void MaintenanceEnablesSelectedComponent()
    {
        var manager = CreateMaintenanceManager();
        manager.InitializeAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var router = CreateRouter(new MemoryStore(CreateState(withBaseline: true)), maintenanceManager: manager);

        var response = router.HandleAsync(Command(100, "/maintenance on rabbitmq 60")).AsTask().GetAwaiter().GetResult();

        Equal(false, response.IsError);
        Equal("rabbitmq", manager.GetActiveEntries().Single().ComponentId);
        Equal(Now.AddHours(1), manager.GetActiveEntries().Single().ExpiresAtUtc);
    }

    private static void MaintenanceEnablesAllComponents()
    {
        var manager = CreateMaintenanceManager();
        manager.InitializeAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var router = CreateRouter(new MemoryStore(CreateState(withBaseline: true)), maintenanceManager: manager);

        var response = router.HandleAsync(Command(100, "/maintenance on all 60")).AsTask().GetAwaiter().GetResult();

        Equal(false, response.IsError);
        Equal(2, manager.GetActiveEntries().Count);
    }

    private static void MaintenanceDisablesSelectedComponent()
    {
        var manager = CreateMaintenanceManager();
        manager.InitializeAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        manager.EnableAsync(["rabbitmq", "gitea"], 60, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var router = CreateRouter(new MemoryStore(CreateState(withBaseline: true)), maintenanceManager: manager);

        var response = router.HandleAsync(Command(100, "/maintenance off rabbitmq")).AsTask().GetAwaiter().GetResult();

        Equal(false, response.IsError);
        Equal("gitea", manager.GetActiveEntries().Single().ComponentId);
    }

    private static MaintenanceManager CreateMaintenanceManager() =>
        new(new MemoryMaintenanceStore(), ["rabbitmq", "gitea"], timeProvider: new FixedTimeProvider(Now));

    private static BotCommandRouter CreateRouter(
        MemoryStore store,
        IRuntimeStatusProvider? provider = null,
        MaintenanceManager? maintenanceManager = null,
        TimeZoneInfo? localTimeZone = null) =>
        new(
            new BotCommandOptions(100, new HashSet<long>(), 3, 60, 120, true, false),
            provider ?? new FixedStatusProvider(CreateStatusSnapshot("diagnostic")),
            new RebootMarkerCoordinator(store, 120, new FixedTimeProvider(Now)),
            store,
            Now.AddMinutes(-1),
            new FixedTimeProvider(Now, localTimeZone),
            maintenanceManager);

    private static IncomingBotCommand Command(long chatId, string text, DateTimeOffset? sentAt = null) =>
        new(chatId, 42, text, sentAt ?? Now);

    private static RecoveryStateSnapshot CreateState(bool withBaseline, bool withIncident = false, bool indeterminateBoot = false)
    {
        var baseline = withBaseline
            ? new BootBaselineState("boot-1", Now.AddHours(-1), Now.AddMinutes(-5), 1)
            : null;
        var incidents = new Dictionary<string, RecoveryIncidentState>(StringComparer.OrdinalIgnoreCase);
        if (withIncident)
            incidents["gitea"] = RecoveryIncidentState.StartNewIncident(Now.AddMinutes(-10));

        return new RecoveryStateSnapshot(
            RecoveryStateSnapshot.CurrentSchemaVersion,
            1,
            Now,
            incidents,
            new Dictionary<string, RecoveryActionIntent>(StringComparer.OrdinalIgnoreCase),
            baseline,
            null,
            withBaseline
                ? new OsBootSessionState(
                    indeterminateBoot ? RestartKind.Indeterminate : RestartKind.OrchestratorRestartOnly,
                    Now,
                    "test boot classification")
                : null);
    }

    private static RuntimeStatusSnapshot CreateStatusSnapshot(
        string diagnostic,
        IReadOnlyList<ComponentRuntimeStatusItem>? components = null) =>
        new(
            7,
            Now,
            Now.AddMinutes(-2),
            new ServerLoadSnapshot(12.5, 0.4, Now),
            new RuntimeGateStatus(true, RestartKind.OrchestratorRestartOnly, "gate ready", Array.Empty<string>()),
            true,
            false,
            new BootBaselineState("boot-1", Now.AddHours(-1), Now.AddMinutes(-5), 1),
            null,
            components ??
            [
                new ComponentRuntimeStatusItem(
                    "gitea",
                    ManagementPolicy.ObserveOnly,
                    ServiceStatus.Running,
                    ReadinessStatus.Ready,
                    ScheduledComponentStatus.Healthy,
                    null,
                    0,
                    3,
                    diagnostic)
            ]);

    private static void Contains(string expected, string actual)
    {
        if (!actual.Contains(expected, StringComparison.Ordinal))
            throw new InvalidOperationException($"Expected text '{expected}' was not found.");
    }

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
    }

    private sealed class FixedStatusProvider(RuntimeStatusSnapshot snapshot) : IRuntimeStatusProvider
    {
        public RuntimeStatusSnapshot? GetCurrentSnapshot() => snapshot;
    }

    private sealed class FixedTimeProvider(
        DateTimeOffset now,
        TimeZoneInfo? localTimeZone = null) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => localTimeZone ?? TimeZoneInfo.Utc;
    }


    private sealed class MemoryMaintenanceStore : IMaintenanceStateStore
    {
        private MaintenanceStateSnapshot? _snapshot;

        public ValueTask<MaintenanceStateSnapshot?> LoadAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(_snapshot);

        public ValueTask SaveAsync(
            MaintenanceStateSnapshot snapshot,
            long expectedGeneration,
            CancellationToken cancellationToken)
        {
            var actual = _snapshot?.Generation ?? 0;
            if (actual != expectedGeneration)
                throw new InvalidOperationException("Maintenance state generation conflict.");
            _snapshot = snapshot;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MemoryStore(RecoveryStateSnapshot? snapshot) : IRecoveryStateStore
    {
        public RecoveryStateSnapshot? Snapshot { get; private set; } = snapshot;
        public int SaveCount { get; private set; }
        public bool ConflictOnce { get; set; }

        public ValueTask<RecoveryStateSnapshot?> LoadAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(Snapshot);

        public ValueTask SaveAsync(
            RecoveryStateSnapshot next,
            long expectedGeneration,
            CancellationToken cancellationToken)
        {
            if (ConflictOnce)
            {
                ConflictOnce = false;
                throw new RecoveryStateConcurrencyException(expectedGeneration, expectedGeneration + 1);
            }

            var actual = Snapshot?.Generation ?? 0;
            if (actual != expectedGeneration)
                throw new RecoveryStateConcurrencyException(expectedGeneration, actual);
            if (next.Generation != expectedGeneration + 1)
                throw new InvalidOperationException("Next generation must be exactly expected generation + 1.");

            Snapshot = next;
            SaveCount++;
            return ValueTask.CompletedTask;
        }
    }
}
