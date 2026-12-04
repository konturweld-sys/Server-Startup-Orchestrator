namespace ServerStartupOrchestrator.Core.Domain;

/// <summary>
/// Limits and timing for start attempts within one recovery incident.
/// </summary>
public sealed record RecoveryAttemptPolicy(int MaxAttempts, TimeSpan Cooldown);
