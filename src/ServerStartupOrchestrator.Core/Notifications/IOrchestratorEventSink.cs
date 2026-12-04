namespace ServerStartupOrchestrator.Core.Notifications;

/// <summary>Host adapter for Telegram, Windows Event Log, or another diagnostic destination.</summary>
public interface IOrchestratorEventSink
{
    ValueTask DeliverAsync(OrchestratorEvent item, CancellationToken cancellationToken);
}
