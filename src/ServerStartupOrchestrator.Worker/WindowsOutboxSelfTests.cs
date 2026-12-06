using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ServerStartupOrchestrator.Core.Notifications;
using ServerStartupOrchestrator.Worker.Notifications;
using Telegram.Bot;

namespace ServerStartupOrchestrator.Worker;

internal static class WindowsOutboxSelfTests
{
    public static async Task RunAsync(IServiceProvider services, ILoggerFactory loggerFactory)
    {
        await VerifyDurableFifoAndRedactionAsync().ConfigureAwait(false);
        await VerifyBootSummaryOutboxDeduplicationAsync().ConfigureAwait(false);
        await VerifyTelegramFilteringKeepsEventLogAsync().ConfigureAwait(false);
        await VerifyCriticalCapacityPriorityAsync().ConfigureAwait(false);
        await VerifyCorruptRecordQuarantineAsync().ConfigureAwait(false);
        await VerifyTelegramAcknowledgementAsync().ConfigureAwait(false);
        await VerifyWorkerRuntimeCompositionAsync(services, loggerFactory).ConfigureAwait(false);
    }

    private static async Task VerifyDurableFifoAndRedactionAsync()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileSystemOutboxStore(temp.Path, maximumFiles: 10);
        var first = Event("first", OrchestratorEventSeverity.Information, "first");
        var second = Event("second", OrchestratorEventSeverity.Warning, "Password=super secret; Pwd=other-secret; SqlConnectionString=Server=localhost;Password={semi;colon secret}");
        var third = Event("third", OrchestratorEventSeverity.Critical,
            "BotToken=123456:ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijk");

        await store.EnqueueAsync(first, CancellationToken.None).ConfigureAwait(false);
        await store.EnqueueAsync(second, CancellationToken.None).ConfigureAwait(false);
        await store.EnqueueAsync(third, CancellationToken.None).ConfigureAwait(false);

        if (await store.CountAsync(CancellationToken.None).ConfigureAwait(false) != 3)
            throw new InvalidOperationException("Outbox did not persist all test events.");

        var files = Directory.GetFiles(temp.Path, "*.json");
        var allJson = string.Join("\n", files.Select(File.ReadAllText));
        if (allJson.Contains("super secret", StringComparison.Ordinal) ||
            allJson.Contains("other-secret", StringComparison.Ordinal) ||
            allJson.Contains("semi;colon secret", StringComparison.Ordinal) ||
            allJson.Contains("123456:ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijk", StringComparison.Ordinal))
            throw new InvalidOperationException("A diagnostic secret was written to the Outbox.");

        var oldest = await store.ReadOldestAsync(CancellationToken.None).ConfigureAwait(false);
        if (oldest?.Event.EventId != first.EventId)
            throw new InvalidOperationException("Outbox FIFO order is incorrect.");

        // A failed delivery does not acknowledge or remove the record.
        var same = await store.ReadOldestAsync(CancellationToken.None).ConfigureAwait(false);
        if (same?.FileName != oldest.FileName)
            throw new InvalidOperationException("An unacknowledged Outbox record was removed.");

        await store.AcknowledgeDeliveredAsync(oldest.FileName, CancellationToken.None).ConfigureAwait(false);
        var next = await store.ReadOldestAsync(CancellationToken.None).ConfigureAwait(false);
        if (next?.Event.EventId != second.EventId)
            throw new InvalidOperationException("Outbox did not advance to the next FIFO record after acknowledgement.");
    }

    private static async Task VerifyBootSummaryOutboxDeduplicationAsync()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileSystemOutboxStore(temp.Path);
        var bootSummary = new OrchestratorEvent(
            Guid.Parse("7a21e7a9-07f2-4b11-a92e-4ef84d7c9b1a"),
            DateTimeOffset.UtcNow, "os-startup", null, "OsBootSummary", "Healthy",
            "Initial watchdog check completed.", OrchestratorEventSeverity.Information);

        await store.EnqueueAsync(bootSummary, CancellationToken.None).ConfigureAwait(false);
        await store.EnqueueAsync(bootSummary, CancellationToken.None).ConfigureAwait(false);
        if (await store.CountAsync(CancellationToken.None).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("Repeated enqueue created duplicate OS boot summary records.");

        using var corruptTemp = new TemporaryDirectory();
        var corruptReports = new List<string>();
        var corruptStore = new FileSystemOutboxStore(corruptTemp.Path, corruptionReporter: corruptReports.Add);
        var corruptPath = Path.Combine(corruptTemp.Path,
            $"20261205T000000000Z_0000000000_{bootSummary.EventId:N}.json");
        await File.WriteAllTextAsync(corruptPath, "{ not-json").ConfigureAwait(false);
        if (!await corruptStore.EnqueueAsync(bootSummary, CancellationToken.None).ConfigureAwait(false) ||
            await corruptStore.CountAsync(CancellationToken.None).ConfigureAwait(false) != 1 ||
            corruptReports.Count != 1)
            throw new InvalidOperationException("A corrupt queued summary was mistaken for a durable valid record.");

        var record = await store.ReadOldestAsync(CancellationToken.None).ConfigureAwait(false)
            ?? throw new InvalidOperationException("OS boot summary was not persisted.");
        await store.AcknowledgeDeliveredAsync(record.FileName, CancellationToken.None).ConfigureAwait(false);

        // A restarted orchestrator may attempt the same BootId summary again after
        // Telegram has acknowledged it. The durable receipt must suppress the retry.
        await store.EnqueueAsync(bootSummary, CancellationToken.None).ConfigureAwait(false);
        if (await store.CountAsync(CancellationToken.None).ConfigureAwait(false) != 0)
            throw new InvalidOperationException("Delivered OS boot summary was re-enqueued after service restart.");

        using var pressureTemp = new TemporaryDirectory();
        var pressureStore = new FileSystemOutboxStore(pressureTemp.Path, maximumFiles: 1);
        var critical = Event("critical-pressure", OrchestratorEventSeverity.Critical, "critical");
        await pressureStore.EnqueueAsync(critical, CancellationToken.None).ConfigureAwait(false);
        if (await pressureStore.EnqueueAsync(bootSummary, CancellationToken.None).ConfigureAwait(false))
            throw new InvalidOperationException("Boot summary should report a retryable rejection when the outbox is full of Critical records.");

        var criticalRecord = await pressureStore.ReadOldestAsync(CancellationToken.None).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Critical pressure record disappeared.");
        await pressureStore.AcknowledgeDeliveredAsync(criticalRecord.FileName, CancellationToken.None).ConfigureAwait(false);
        if (!await pressureStore.EnqueueAsync(bootSummary, CancellationToken.None).ConfigureAwait(false))
            throw new InvalidOperationException("Boot summary was not accepted after outbox capacity became available.");

        using var protectedTemp = new TemporaryDirectory();
        var protectedStore = new FileSystemOutboxStore(protectedTemp.Path, maximumFiles: 1);
        await protectedStore.EnqueueAsync(bootSummary with { EventId = Guid.NewGuid() }, CancellationToken.None).ConfigureAwait(false);
        var warningAccepted = await protectedStore.EnqueueAsync(
            Event("warning-under-pressure", OrchestratorEventSeverity.Warning, "warning"),
            CancellationToken.None).ConfigureAwait(false);
        if (warningAccepted)
            throw new InvalidOperationException("An actionable queue event unexpectedly evicted the pending OS boot summary.");
        var retained = await protectedStore.ReadOldestAsync(CancellationToken.None).ConfigureAwait(false);
        if (retained?.Event.EventCode != "OsBootSummary")
            throw new InvalidOperationException("Pending OS boot summary was evicted under outbox capacity pressure.");
    }

    private static async Task VerifyTelegramFilteringKeepsEventLogAsync()
    {
        using var temp = new TemporaryDirectory();
        var outbox = new FileSystemOutboxStore(temp.Path);
        var eventLogEvents = new List<OrchestratorEvent>();
        var eventLog = new WindowsEventLogSink(NullLogger<WindowsEventLogSink>.Instance, enabled: false);
        var sink = new DurableDiagnosticEventSink(outbox, eventLog, eventLogEvents.Add);
        // Regression case from the production backlog: healthy component heartbeats
        // are informational and must remain visible to Event Log, never enter Telegram.
        var routine = Event("routine-healthy", OrchestratorEventSeverity.Information, "Service is Running and readiness is Ready.") with
        {
            EventCode = "ComponentState",
            ComponentId = "pdm-database",
            State = "Healthy"
        };
        var warning = Event("warning", OrchestratorEventSeverity.Warning, "requires attention");
        var summary = Event("boot-summary", OrchestratorEventSeverity.Information, "boot healthy") with
        {
            EventCode = "OsBootSummary"
        };
        var recovered = Event("recovered", OrchestratorEventSeverity.Information, "service recovered") with
        {
            EventCode = "Recovered"
        };

        await sink.DeliverAsync(routine, CancellationToken.None).ConfigureAwait(false);
        await sink.DeliverAsync(warning, CancellationToken.None).ConfigureAwait(false);
        await sink.DeliverAsync(summary, CancellationToken.None).ConfigureAwait(false);
        await sink.DeliverAsync(recovered, CancellationToken.None).ConfigureAwait(false);

        if (eventLogEvents.Count != 4 ||
            !eventLogEvents.Any(item => item.EventId == routine.EventId) ||
            !eventLogEvents.Any(item => item.EventId == warning.EventId))
            throw new InvalidOperationException("Telegram filtering prevented events from reaching the independent Event Log sink.");

        if (await outbox.CountAsync(CancellationToken.None).ConfigureAwait(false) != 3)
            throw new InvalidOperationException("Telegram outbox must contain actionable alerts, the OS boot summary, and Recovered only.");

        var first = await outbox.ReadOldestAsync(CancellationToken.None).ConfigureAwait(false);
        if (first?.Event.EventId != warning.EventId)
            throw new InvalidOperationException("Actionable warning was not retained in the Telegram outbox.");
        await outbox.AcknowledgeDeliveredAsync(first.FileName, CancellationToken.None).ConfigureAwait(false);
        var second = await outbox.ReadOldestAsync(CancellationToken.None).ConfigureAwait(false);
        if (second?.Event.EventId != summary.EventId)
            throw new InvalidOperationException("The one-time OS boot summary was not retained in the Telegram outbox.");
        await outbox.AcknowledgeDeliveredAsync(second.FileName, CancellationToken.None).ConfigureAwait(false);
        var third = await outbox.ReadOldestAsync(CancellationToken.None).ConfigureAwait(false);
        if (third?.Event.EventId != recovered.EventId)
            throw new InvalidOperationException("The one-time Recovered transition was not retained in the Telegram outbox.");
    }

    private static async Task VerifyCriticalCapacityPriorityAsync()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileSystemOutboxStore(temp.Path, maximumFiles: 1);
        await store.EnqueueAsync(Event("critical-1", OrchestratorEventSeverity.Critical, "one"),
            CancellationToken.None).ConfigureAwait(false);
        await store.EnqueueAsync(Event("critical-2", OrchestratorEventSeverity.Critical, "two"),
            CancellationToken.None).ConfigureAwait(false);

        if (await store.CountAsync(CancellationToken.None).ConfigureAwait(false) != 2)
            throw new InvalidOperationException("Critical events must not be evicted to satisfy the soft Outbox cap.");

        using var secondTemp = new TemporaryDirectory();
        var bounded = new FileSystemOutboxStore(secondTemp.Path, maximumFiles: 2);
        var oldInfo = Event("old-info", OrchestratorEventSeverity.Information, "old");
        var warning = Event("warning", OrchestratorEventSeverity.Warning, "warning");
        var critical = Event("critical", OrchestratorEventSeverity.Critical, "critical");
        await bounded.EnqueueAsync(oldInfo, CancellationToken.None).ConfigureAwait(false);
        await bounded.EnqueueAsync(warning, CancellationToken.None).ConfigureAwait(false);
        await bounded.EnqueueAsync(critical, CancellationToken.None).ConfigureAwait(false);
        var remaining = new List<Guid>();
        while (await bounded.ReadOldestAsync(CancellationToken.None).ConfigureAwait(false) is { } record)
        {
            remaining.Add(record.Event.EventId);
            await bounded.AcknowledgeDeliveredAsync(record.FileName, CancellationToken.None).ConfigureAwait(false);
        }
        if (remaining.Contains(oldInfo.EventId) || !remaining.Contains(critical.EventId))
            throw new InvalidOperationException("Outbox capacity policy did not evict the oldest non-critical event first.");
    }

    private static async Task VerifyCorruptRecordQuarantineAsync()
    {
        using var temp = new TemporaryDirectory();
        var reports = new List<string>();
        var store = new FileSystemOutboxStore(temp.Path, corruptionReporter: reports.Add);
        Directory.CreateDirectory(temp.Path);
        var corruptPath = Path.Combine(temp.Path, "00000000T000000000Z_0000000000_00000000000000000000000000000000.json");
        await File.WriteAllTextAsync(corruptPath, "{ not-json").ConfigureAwait(false);

        var record = await store.ReadOldestAsync(CancellationToken.None).ConfigureAwait(false);
        if (record is not null || File.Exists(corruptPath) ||
            !Directory.Exists(Path.Combine(temp.Path, "Corrupted")) || reports.Count != 1)
            throw new InvalidOperationException("Corrupt Outbox record was not quarantined and reported.");
    }

    private static async Task VerifyTelegramAcknowledgementAsync()
    {
        using var temp = new TemporaryDirectory();
        var store = new FileSystemOutboxStore(temp.Path);
        await store.EnqueueAsync(Event("telegram-test", OrchestratorEventSeverity.Critical, "safe message"),
            CancellationToken.None).ConfigureAwait(false);

        var handler = new RateLimitThenSuccessHandler();
        using var client = new HttpClient(handler);
        var telegramClient = new TelegramBotClient(
            new TelegramBotClientOptions("123456:ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijk") { RetryThreshold = 0, RetryCount = 1 },
            client);
        var sender = new TelegramOutboxSender(store, telegramClient, "12345",
            TimeSpan.FromSeconds(3), NullLogger<TelegramOutboxSender>.Instance);

        await sender.StartAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await handler.FirstRequest.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            if (await store.CountAsync(CancellationToken.None).ConfigureAwait(false) != 1)
                throw new InvalidOperationException("Telegram failure incorrectly acknowledged the Outbox record.");

            await handler.SecondRequest.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
            while (await store.CountAsync(CancellationToken.None).ConfigureAwait(false) != 0 &&
                   DateTimeOffset.UtcNow < deadline)
                await Task.Delay(50).ConfigureAwait(false);

            if (await store.CountAsync(CancellationToken.None).ConfigureAwait(false) != 0)
                throw new InvalidOperationException("Confirmed Telegram delivery did not acknowledge the Outbox record.");
        }
        finally
        {
            using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await sender.StopAsync(stopTimeout.Token).ConfigureAwait(false);
            sender.Dispose();
        }
    }

    private static async Task VerifyWorkerRuntimeCompositionAsync(IServiceProvider services, ILoggerFactory loggerFactory)
    {
        using var temp = new TemporaryDirectory();
        var configPath = System.IO.Path.Combine(temp.Path, "ServerStartupOrchestrator.ini");
        var ini = """
[General]
Enabled=true
DryRun=true
ActionsEnabled=false
MonitoringIntervalSeconds=10
InitialStabilizationSeconds=0
LoadSampleIntervalSeconds=1
LoadStabilityWindowSeconds=3
MaxLoadWaitSeconds=10
CpuThresholdPercent=45
DiskQueueThreshold=2
ServiceStartTimeoutSeconds=120
ReadinessTimeoutSeconds=5
MaxStartAttempts=3
RecoveryDelaySeconds=30
StateDirectory=State

[Maintenance]
Enabled=false
Scope=All
ComponentIds=

[Telegram]
Enabled=false
QueueDirectory=Outbox
NotificationQueueCapacity=32

[Logging]
WindowsEventLogEnabled=false
FileLogEnabled=false
LogDirectory=Logs

[Component.event-log]
Enabled=true
Kind=WindowsService
ServiceName=EventLog
ProbeSet=service-running
ActionPolicy=ObserveOnly
""";
        await File.WriteAllTextAsync(configPath, ini).ConfigureAwait(false);

        var worker = new OrchestratorWorker(
            services,
            services.GetRequiredService<ILogger<OrchestratorWorker>>(),
            loggerFactory,
            configPath);
        await worker.StartAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var outboxDirectory = System.IO.Path.Combine(temp.Path, "Outbox");
            var deadline = DateTimeOffset.UtcNow.AddSeconds(12);
            while ((!Directory.Exists(outboxDirectory) ||
                    !Directory.GetFiles(outboxDirectory, "*.json", SearchOption.TopDirectoryOnly).Any()) &&
                   DateTimeOffset.UtcNow < deadline)
                await Task.Delay(100).ConfigureAwait(false);

            if (!Directory.Exists(outboxDirectory) ||
                !Directory.GetFiles(outboxDirectory, "*.json", SearchOption.TopDirectoryOnly).Any())
                throw new InvalidOperationException("Isolated Worker runtime did not persist a diagnostic event to the Outbox.");
        }
        finally
        {
            using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            await worker.StopAsync(stopTimeout.Token).ConfigureAwait(false);
            worker.Dispose();
        }
    }

    private static OrchestratorEvent Event(string id, OrchestratorEventSeverity severity, string reason) =>
        new(Guid.NewGuid(), DateTimeOffset.UtcNow, id, null, "SmokeTest", "Test", reason, severity);

    private sealed class RateLimitThenSuccessHandler : HttpMessageHandler
    {
        private int _calls;
        public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call == 1)
            {
                FirstRequest.TrySetResult();
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)429)
                {
                    Content = new StringContent("{\"ok\":false,\"error_code\":429,\"description\":\"Too Many Requests: retry after 1\",\"parameters\":{\"retry_after\":1}}")
                });
            }

            SecondRequest.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":1,\"date\":1730000000,\"chat\":{\"id\":12345,\"type\":\"private\"}}}")
            });
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sso-outbox-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
