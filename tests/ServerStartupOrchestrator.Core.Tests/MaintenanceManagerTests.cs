using ServerStartupOrchestrator.Core.Commands;

namespace ServerStartupOrchestrator.Core.Tests;

public static class MaintenanceManagerTests
{
    private static readonly DateTimeOffset Now =
        DateTimeOffset.Parse("2026-12-06T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    public static IReadOnlyList<(string Name, Action Run)> All { get; } =
    [
        ("Maintenance activation is durable and time-limited", ActivationIsDurableAndTimeLimited),
        ("Maintenance expiry automatically restores eligibility", ExpiredMaintenanceIsInactive),
        ("Disabling one component leaves other maintenance active", DisableIsScoped),
        ("Unknown component is rejected without persistence", UnknownComponentIsRejected),
        ("Maintenance state survives manager restart", StateSurvivesRestart),
        ("Persistence failure does not publish maintenance state", PersistenceFailureDoesNotPublish),
        ("Maintenance guard suppresses an action after activation", GuardSuppressesActionWhenActive),
        ("Maintenance activation waits for an in-flight start action", ActivationWaitsForInFlightAction),
        ("JSON maintenance store survives reload and atomic replacement", FileStoreRoundTripsAndReplaces)
    ];

    private static void ActivationIsDurableAndTimeLimited()
    {
        var store = new MemoryStore();
        var manager = CreateManager(store);
        manager.InitializeAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();

        var result = manager.EnableAsync(["rabbitmq"], 60, CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        Equal(true, result.Succeeded);
        Equal(1L, result.Generation);
        Equal(1, store.SaveCount);
        Equal(Now.AddHours(1), manager.GetActiveEntries().Single().ExpiresAtUtc);
        Equal(true, manager.GetActiveComponentIds().Contains("rabbitmq"));
    }

    private static void ExpiredMaintenanceIsInactive()
    {
        var clock = new FakeTimeProvider(Now);
        var store = new MemoryStore();
        var manager = CreateManager(store, clock);
        manager.InitializeAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        manager.EnableAsync(["gitea"], 1, CancellationToken.None).AsTask().GetAwaiter().GetResult();

        clock.Set(Now.AddMinutes(1));
        Equal(0, manager.GetActiveEntries().Count);
        Equal(false, manager.GetActiveComponentIds().Contains("gitea"));
    }

    private static void DisableIsScoped()
    {
        var store = new MemoryStore();
        var manager = CreateManager(store);
        manager.InitializeAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        manager.EnableAsync(["rabbitmq", "gitea"], 60, CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        var result = manager.DisableAsync(["rabbitmq"], CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        Equal(true, result.Succeeded);
        Equal(1, manager.GetActiveEntries().Count);
        Equal("gitea", manager.GetActiveEntries().Single().ComponentId);
    }

    private static void UnknownComponentIsRejected()
    {
        var store = new MemoryStore();
        var manager = CreateManager(store);
        manager.InitializeAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();

        var result = manager.EnableAsync(["sql-special"], 60, CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        Equal(false, result.Succeeded);
        Equal(0, store.SaveCount);
        Equal(0, manager.GetActiveEntries().Count);
    }

    private static void StateSurvivesRestart()
    {
        var store = new MemoryStore();
        var first = CreateManager(store);
        first.InitializeAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        first.EnableAsync(["rabbitmq"], 60, CancellationToken.None).AsTask().GetAwaiter().GetResult();

        var restarted = CreateManager(store);
        restarted.InitializeAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();

        Equal(true, restarted.GetActiveComponentIds().Contains("rabbitmq"));
        Equal(Now.AddHours(1), restarted.GetActiveEntries().Single().ExpiresAtUtc);
    }

    private static void PersistenceFailureDoesNotPublish()
    {
        var store = new MemoryStore { FailNextSave = true };
        var manager = CreateManager(store);
        manager.InitializeAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();

        var result = manager.EnableAsync(["gitea"], 60, CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        Equal(false, result.Succeeded);
        Equal(0, manager.GetActiveEntries().Count);
    }


    private static void GuardSuppressesActionWhenActive()
    {
        var manager = CreateManager(new MemoryStore());
        manager.InitializeAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        manager.EnableAsync(["rabbitmq"], 60, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var invoked = false;

        var allowed = manager.ExecuteIfNotActiveAsync("rabbitmq", _ =>
        {
            invoked = true;
            return ValueTask.CompletedTask;
        }, CancellationToken.None).AsTask().GetAwaiter().GetResult();

        Equal(false, allowed);
        Equal(false, invoked);
    }

    private static void ActivationWaitsForInFlightAction()
    {
        var manager = CreateManager(new MemoryStore());
        manager.InitializeAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var actionTask = manager.ExecuteIfNotActiveAsync("rabbitmq", async _ =>
        {
            entered.SetResult(true);
            await release.Task.ConfigureAwait(false);
        }, CancellationToken.None).AsTask();
        entered.Task.GetAwaiter().GetResult();

        var enableTask = manager.EnableAsync(["rabbitmq"], 60, CancellationToken.None).AsTask();
        Equal(false, enableTask.IsCompleted);
        release.SetResult(true);

        Equal(true, actionTask.GetAwaiter().GetResult());
        Equal(true, enableTask.GetAwaiter().GetResult().Succeeded);
        Equal(true, manager.GetActiveComponentIds().Contains("rabbitmq"));
    }


    private static void FileStoreRoundTripsAndReplaces()
    {
        var directory = Path.Combine(Path.GetTempPath(), "sso-maintenance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "maintenance-state.json");
            var first = new MaintenanceManager(
                new JsonFileMaintenanceStateStore(path),
                ["rabbitmq"], timeProvider: new FakeTimeProvider(Now));
            first.InitializeAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
            first.EnableAsync(["rabbitmq"], 60, CancellationToken.None).AsTask().GetAwaiter().GetResult();

            var reloaded = new MaintenanceManager(
                new JsonFileMaintenanceStateStore(path),
                ["rabbitmq"], timeProvider: new FakeTimeProvider(Now));
            reloaded.InitializeAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
            Equal(true, reloaded.GetActiveComponentIds().Contains("rabbitmq"));

            reloaded.DisableAsync(["rabbitmq"], CancellationToken.None).AsTask().GetAwaiter().GetResult();
            var final = new JsonFileMaintenanceStateStore(path).LoadAsync(CancellationToken.None)
                .AsTask().GetAwaiter().GetResult();
            Equal(2L, final!.Generation);
            Equal(0, final.Entries.Count);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static MaintenanceManager CreateManager(MemoryStore store, TimeProvider? clock = null) =>
        new(store, ["sql-default", "rabbitmq", "gitea"], timeProvider: clock ?? new FakeTimeProvider(Now));

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
    }

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Set(DateTimeOffset value) => _now = value;
    }

    private sealed class MemoryStore : IMaintenanceStateStore
    {
        public MaintenanceStateSnapshot? Snapshot { get; private set; }
        public int SaveCount { get; private set; }
        public bool FailNextSave { get; set; }

        public ValueTask<MaintenanceStateSnapshot?> LoadAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Snapshot);
        }

        public ValueTask SaveAsync(
            MaintenanceStateSnapshot snapshot,
            long expectedGeneration,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FailNextSave)
            {
                FailNextSave = false;
                throw new IOException("Simulated maintenance-state write failure.");
            }

            var actual = Snapshot?.Generation ?? 0;
            if (actual != expectedGeneration)
                throw new InvalidOperationException("Simulated maintenance-state generation conflict.");
            Snapshot = snapshot;
            SaveCount++;
            return ValueTask.CompletedTask;
        }
    }
}
