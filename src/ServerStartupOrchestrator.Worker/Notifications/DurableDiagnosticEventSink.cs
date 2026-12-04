using ServerStartupOrchestrator.Core.Notifications;

namespace ServerStartupOrchestrator.Worker.Notifications;

/// <summary>Performs local Event Log reporting before committing the durable Telegram outbox record.</summary>
public sealed class DurableDiagnosticEventSink(
    FileSystemOutboxStore outbox,
    WindowsEventLogSink eventLog) : IOrchestratorEventSink
{
    public async ValueTask DeliverAsync(OrchestratorEvent item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Severity is OrchestratorEventSeverity.Warning or OrchestratorEventSeverity.Critical)
            eventLog.TryWrite(item);

        await outbox.EnqueueAsync(item, cancellationToken).ConfigureAwait(false);
    }
}
