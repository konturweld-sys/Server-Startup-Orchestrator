namespace ServerStartupOrchestrator.Core.Configuration;

public sealed record GeneralConfiguration(
    bool Enabled,
    bool DryRun,
    bool ActionsEnabled,
    int MonitoringIntervalSeconds,
    int InitialStabilizationSeconds,
    int LoadSampleIntervalSeconds,
    int LoadStabilityWindowSeconds,
    int MaxLoadWaitSeconds,
    double CpuThresholdPercent,
    double DiskQueueThreshold,
    int ServiceStartTimeoutSeconds,
    int ReadinessTimeoutSeconds,
    int MaxStartAttempts,
    int RecoveryDelaySeconds,
    string StateDirectory);

public sealed record MaintenanceConfiguration(
    bool Enabled,
    string Scope,
    IReadOnlyList<string> ComponentIds);

public sealed record TelegramConfiguration(
    bool Enabled,
    bool NotifyOnLoadDeferral,
    string? EncryptedBotToken,
    string? AdminChatId,
    int RequestTimeoutSeconds,
    int DeliveryAttempts,
    int RetryIntervalSeconds,
    string QueueDirectory)
{
    public int RepeatNotificationCooldownMinutes { get; init; } = 60;
    public int NotificationQueueCapacity { get; init; } = 256;
    public bool EnableInteractiveCommands { get; init; }
    public IReadOnlyList<long> AllowedUserIds { get; init; } = Array.Empty<long>();
    public int CommandRateLimitSeconds { get; init; } = 3;
    public int MaxCommandAgeSeconds { get; init; } = 60;
    public int MaxRebootMarkerMinutes { get; init; } = 120;
}

public sealed record LoggingConfiguration(
    bool WindowsEventLogEnabled,
    bool FileLogEnabled,
    string LogDirectory,
    string MinimumLevel,
    int MaxFileSizeMb,
    int RetainedFileCount);

/// <summary>
/// Fully validated immutable settings and component registry. It is created only
/// when every section and dependency reference passes semantic validation.
/// </summary>
public sealed record OrchestratorConfiguration(
    GeneralConfiguration General,
    MaintenanceConfiguration Maintenance,
    TelegramConfiguration Telegram,
    LoggingConfiguration Logging,
    IReadOnlyList<ComponentConfiguration> Components,
    IReadOnlyList<string> ComponentStartupOrder);
