using ServerStartupOrchestrator.Core.Notifications;

namespace ServerStartupOrchestrator.Worker.Notifications;

/// <summary>Performs local Event Log reporting before committing the durable Telegram outbox record.</summary>
public sealed class DurableDiagnosticEventSink(
    FileSystemOutboxStore outbox,
    WindowsEventLogSink eventLog,
    Action<OrchestratorEvent>? eventLogWriter = null) : IOrchestratorEventSink
{
    public async ValueTask DeliverAsync(OrchestratorEvent item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        // Event Log remains independent of Telegram filtering. Its adapter decides
        // which severities are meaningful for the Windows Application log.
        if (eventLogWriter is null)
            eventLog.TryWrite(item);
        else
            eventLogWriter(item);

        // Telegram receives actionable alerts plus the single OS-boot summary.
        // Routine informational events stay out of Telegram; only boot summaries and recovery transitions are admitted.
        if (item.Severity is OrchestratorEventSeverity.Warning or OrchestratorEventSeverity.Critical ||
            item.EventCode is "OsBootSummary" or "Recovered")
        {
            var accepted = await outbox.EnqueueAsync(item, cancellationToken).ConfigureAwait(false);
            if (!accepted)
                throw new OutboxCapacityException("Telegram outbox is at capacity and contains only Critical records.");
        }
    }
}
