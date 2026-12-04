namespace ServerStartupOrchestrator.Core.Notifications;

public enum OrchestratorEventSeverity
{
    Information = 0,
    Warning = 1,
    Critical = 2
}

/// <summary>Immutable diagnostic envelope; IncidentId keeps retries for one incident correlated.</summary>
public sealed record OrchestratorEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    string ComponentId,
    Guid? IncidentId,
    string EventCode,
    string State,
    string Reason,
    OrchestratorEventSeverity Severity);

public sealed record DiagnosticNotificationPolicy(
    TimeSpan RepeatNotificationCooldown,
    int QueueCapacity,
    int DeliveryAttempts,
    TimeSpan RetryInterval)
{
    public static DiagnosticNotificationPolicy FromConfiguration(
        ServerStartupOrchestrator.Core.Configuration.TelegramConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return new DiagnosticNotificationPolicy(
            TimeSpan.FromMinutes(configuration.RepeatNotificationCooldownMinutes),
            configuration.NotificationQueueCapacity,
            configuration.DeliveryAttempts,
            TimeSpan.FromSeconds(configuration.RetryIntervalSeconds));
    }

    public void Validate()
    {
        if (RepeatNotificationCooldown < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(RepeatNotificationCooldown));
        if (QueueCapacity < 1)
            throw new ArgumentOutOfRangeException(nameof(QueueCapacity));
        if (DeliveryAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(DeliveryAttempts));
        if (RetryInterval < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(RetryInterval));
    }
}
