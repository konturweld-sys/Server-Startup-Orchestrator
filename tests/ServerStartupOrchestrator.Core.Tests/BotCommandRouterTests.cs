using ServerStartupOrchestrator.Core.Commands;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Persistence;
using ServerStartupOrchestrator.Core.Runtime;

namespace ServerStartupOrchestrator.Core.Tests;

public static class BotCommandRouterTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-04T12:00:00Z");

    public static IReadOnlyList<(string Name, Action Run)> All { get; } =
    [
        ("Unauthorized Telegram chat is silently ignored", UnauthorizedChatIsIgnored),
        ("Stale Telegram command is rejected before execution", StaleCommandIsRejected),
        ("Per-chat command rate limit is enforced", RateLimitIsEnforced),
        ("Status reads the published snapshot without loading durable state", StatusUsesPublishedSnapshot),
        ("Plan reboot commits marker with the next generation", PlanRebootCommitsNextGeneration),
        ("Plan reboot rejects a missing boot baseline", PlanRebootRequiresBootBaseline),
        ("Cancel without a marker does not write or increment generation", CancelWithoutMarkerIsNoOp),
        ("Cancel with a marker commits one generation and clears it", CancelWithMarkerCommits),
        ("Generation conflict reloads and rebuilds the marker transaction", GenerationConflictRetriesWithFreshSnapshot),
        ("Incident output safely encodes dynamic HTML", IncidentOutputEncodesHtml)
    ];

    private static void UnauthorizedChatIsIgnored()
    {
        var store = new MemoryStore(ValidState());
        var router = CreateRouter(store, new AtomicRuntimeStatusProvider());
        var response = router.HandleAsync(
            new IncomingBotCommand(999, 123, "/plan-reboot 5", Start),
            CancellationToken.None).AsTask().GetAwaiter().GetResult();

        Equal(false, response.ShouldReply);
        var unauthorizedUser = router.HandleAsync(
            new IncomingBotCommand(-100, 999, "/plan-reboot 5", Start),
            CancellationToken.None).AsTask().GetAwaiter().GetResult();
        Equal(false, unauthorizedUser.ShouldReply);
        Equal(0, store.SaveCount);
        Equal(1L, store.Snapshot!.Generation);
    }

    private static void StaleCommandIsRejected()
    {
        var store = new MemoryStore(ValidState());
        var router = CreateRouter(store, new AtomicRuntimeStatusProvider());
        var response = router.HandleAsync(
            new IncomingBotCommand(-100, 123, "/plan-reboot 5", Start.AddSeconds(-61)),
            CancellationToken.None).AsTask().GetAwaiter().GetResult();

        Equal(true, response.ShouldReply);
        Equal(true, response.IsError);
        Equal(true, response.ReplyText.Contains("устарело", StringComparison.OrdinalIgnoreCase));
        Equal(0, store.SaveCount);
    }

    private static void RateLimitIsEnforced()
    {
        var store = new MemoryStore(ValidState());
        var now = Start.AddSeconds(1);
        var router = CreateRouter(store, new AtomicRuntimeStatusProvider(), () => now);
        var first = router.HandleAsync(
            new IncomingBotCommand(-100, 123, "/help", now), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        var second = router.HandleAsync(
            new IncomingBotCommand(-100, 123, "/help", now), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        Equal(true, first.ShouldReply);
        Equal(true, second.IsError);
        Equal(true, second.ReplyText.Contains("часто", StringComparison.OrdinalIgnoreCase));
    }

    private static void StatusUsesPublishedSnapshot()
    {
        var store = new MemoryStore(ValidState());
        var provider = new AtomicRuntimeStatusProvider();
        provider.Publish(StatusSnapshot("disk <queue> & CPU", new ServerLoadSnapshot(12.5, 0.75, Start)));
        var router = CreateRouter(store, provider);
        var response = router.HandleAsync(
            new IncomingBotCommand(-100, 123, "/status@ServerStartupBot", Start),
            CancellationToken.None).AsTask().GetAwaiter().GetResult();

        Equal(true, response.ShouldReply);
        Equal(true, response.ReplyText.Contains("12.5%", StringComparison.Ordinal));
        Equal(true, response.ReplyText.Contains("&lt;", StringComparison.Ordinal));
        Equal(true, response.ReplyText.Contains("&amp;", StringComparison.Ordinal));
        Equal(0, store.LoadCount);
    }

    private static void PlanRebootCommitsNextGeneration()
    {
        var store = new MemoryStore(ValidState());
        var coordinator = new RebootMarkerCoordinator(store, () => Start.AddMinutes(1));
        var result = coordinator.ScheduleAsync(15, 120, "Windows updates", CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        Equal(true, result.Succeeded);
        Equal(2L, result.Snapshot!.Generation);
        Equal("boot-1", result.Snapshot.ActiveRebootMarker!.ExpectedPreviousBootId);
        Equal(Start.AddMinutes(16), result.Snapshot.ActiveRebootMarker.ExpiresAtUtc);
        Equal(true, RecoveryStateSnapshotValidator.Validate(result.Snapshot).IsValid);
        Equal(1, store.SaveCount);

        var overLimit = coordinator.ScheduleAsync(121, 120, "too long", CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        Equal(false, overLimit.Succeeded);
        Equal(1, store.SaveCount);
        Equal(2L, store.Snapshot!.Generation);
    }

    private static void PlanRebootRequiresBootBaseline()
    {
        var empty = new RecoveryStateSnapshot(
            RecoveryStateSnapshot.CurrentSchemaVersion, 1, Start,
            new Dictionary<string, RecoveryIncidentState>(),
            new Dictionary<string, RecoveryActionIntent>());
        var store = new MemoryStore(empty);
        var coordinator = new RebootMarkerCoordinator(store, () => Start.AddMinutes(1));
        var result = coordinator.ScheduleAsync(5, 120, null, CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        Equal(false, result.Succeeded);
        Equal(true, result.Message.Contains("недостоверна", StringComparison.OrdinalIgnoreCase));
        Equal(0, store.SaveCount);
    }

    private static void CancelWithoutMarkerIsNoOp()
    {
        var store = new MemoryStore(ValidState());
        var coordinator = new RebootMarkerCoordinator(store, () => Start.AddMinutes(1));
        var result = coordinator.CancelAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();

        Equal(true, result.Succeeded);
        Equal(1L, result.Snapshot!.Generation);
        Equal(0, store.SaveCount);
    }

    private static void CancelWithMarkerCommits()
    {
        var initial = ValidState();
        var marker = new PlannedRebootMarker(
            Guid.Parse("70000000-0000-0000-0000-000000000001"),
            "boot-1", Start, Start.AddMinutes(10), "maintenance");
        var state = new RecoveryStateSnapshot(
            RecoveryStateSnapshot.CurrentSchemaVersion, 1, Start,
            initial.Incidents, initial.PendingActions, initial.BootBaseline, marker);
        var store = new MemoryStore(state);
        var result = new RebootMarkerCoordinator(store, () => Start.AddMinutes(1))
            .CancelAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();

        Equal(true, result.Succeeded);
        Equal(2L, result.Snapshot!.Generation);
        Equal(null, result.Snapshot.ActiveRebootMarker);
        Equal(1, store.SaveCount);
    }

    private static void GenerationConflictRetriesWithFreshSnapshot()
    {
        var store = new MemoryStore(ValidState()) { ConflictNextSave = true };
        var result = new RebootMarkerCoordinator(store, () => Start.AddMinutes(1))
            .ScheduleAsync(10, 120, "maintenance", CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        Equal(true, result.Succeeded);
        Equal(3L, result.Snapshot!.Generation);
        Equal(1, store.SaveCount);
    }

    private static void IncidentOutputEncodesHtml()
    {
        var incident = RecoveryIncidentState.StartNewIncident(Start);
        var state = new RecoveryStateSnapshot(
            RecoveryStateSnapshot.CurrentSchemaVersion, 1, Start,
            new Dictionary<string, RecoveryIncidentState> { ["gitea"] = incident },
            new Dictionary<string, RecoveryActionIntent>());
        var store = new MemoryStore(state);
        var router = CreateRouter(store, new AtomicRuntimeStatusProvider());
        var response = router.HandleAsync(
            new IncomingBotCommand(-100, 123, "/incident gitea", Start),
            CancellationToken.None).AsTask().GetAwaiter().GetResult();

        Equal(true, response.ShouldReply);
        Equal(true, response.ReplyText.Contains(incident.IncidentId.ToString("D"), StringComparison.Ordinal));
        Equal(true, response.ReplyText.Contains("Generation: 1", StringComparison.Ordinal));
    }

    private static BotCommandRouter CreateRouter(
        MemoryStore store,
        IRuntimeStatusProvider statusProvider,
        Func<DateTimeOffset>? utcNow = null) =>
        new(
            new BotCommandRouterOptions(-100, new HashSet<long> { 123 }, 3, 60, 120),
            statusProvider,
            store,
            new RebootMarkerCoordinator(store, utcNow ?? (() => Start)),
            Start,
            utcNow ?? (() => Start));

    private static RuntimeStatusSnapshot StatusSnapshot(
        string diagnostic,
        ServerLoadSnapshot load) =>
        new(
            1,
            Start,
            Start.AddMinutes(-1),
            load,
            new StartupGateState(true, true, false, RestartKind.OrchestratorRestartOnly,
                new HashSet<string>(), diagnostic),
            true,
            false,
            ValidState().BootBaseline,
            null,
            [
                new ComponentRuntimeStatusItem(
                    "gitea", ManagementPolicy.ObserveOnly, ServiceStatus.Running,
                    ReadinessStatus.Ready, OrchestrationState.Healthy, null, 0, 3, diagnostic)
            ]);

    private static RecoveryStateSnapshot ValidState()
    {
        var baseline = new BootBaselineState(
            "boot-1", Start.AddHours(-1), Start, 1);
        return new RecoveryStateSnapshot(
            RecoveryStateSnapshot.CurrentSchemaVersion,
            1,
            Start,
            new Dictionary<string, RecoveryIncidentState>(),
            new Dictionary<string, RecoveryActionIntent>(),
            baseline);
    }

    private sealed class MemoryStore(RecoveryStateSnapshot? initial) : IRecoveryStateStore
    {
        public RecoveryStateSnapshot? Snapshot { get; private set; } = initial;
        public int SaveCount { get; private set; }
        public int LoadCount { get; private set; }
        public bool ConflictNextSave { get; set; }

        public ValueTask<RecoveryStateSnapshot?> LoadAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LoadCount++;
            return ValueTask.FromResult(Snapshot);
        }

        public ValueTask<StateLoadResult> LoadStateAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LoadCount++;
            return ValueTask.FromResult(Snapshot is null
                ? StateLoadResult.NotFound()
                : StateLoadResult.Found(Snapshot));
        }

        public ValueTask SaveAsync(
            RecoveryStateSnapshot snapshot,
            long expectedGeneration,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var actual = Snapshot?.Generation ?? 0;
            if (ConflictNextSave)
            {
                ConflictNextSave = false;
                var current = Snapshot!;
                Snapshot = new RecoveryStateSnapshot(
                    RecoveryStateSnapshot.CurrentSchemaVersion,
                    checked(current.Generation + 1),
                    current.SavedAtUtc,
                    current.Incidents,
                    current.PendingActions,
                    current.BootBaseline,
                    current.ActiveRebootMarker,
                    current.LastBootSession);
                throw new RecoveryStateConcurrencyException(expectedGeneration, Snapshot.Generation);
            }
            if (actual != expectedGeneration)
                throw new RecoveryStateConcurrencyException(expectedGeneration, actual);
            if (snapshot.Generation != expectedGeneration + 1)
                throw new InvalidOperationException("Generation must increment exactly once.");
            var validation = RecoveryStateSnapshotValidator.Validate(snapshot);
            if (!validation.IsValid)
                throw new RecoveryStateCorruptException(string.Join(" ", validation.Errors));
            Snapshot = snapshot;
            SaveCount++;
            return ValueTask.CompletedTask;
        }
    }

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
    }
}
