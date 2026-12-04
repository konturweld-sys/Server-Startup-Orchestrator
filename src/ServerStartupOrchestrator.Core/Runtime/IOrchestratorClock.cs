namespace ServerStartupOrchestrator.Core.Runtime;

/// <summary>Monotonic scheduling clock plus UTC wall time, replaceable in deterministic tests.</summary>
public interface IOrchestratorClock
{
    DateTimeOffset UtcNow { get; }
    long GetTimestamp();
    TimeSpan GetElapsedTime(long startingTimestamp);
    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}

public sealed class SystemOrchestratorClock : IOrchestratorClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    public long GetTimestamp() => System.Diagnostics.Stopwatch.GetTimestamp();
    public TimeSpan GetElapsedTime(long startingTimestamp) =>
        System.Diagnostics.Stopwatch.GetElapsedTime(startingTimestamp);
    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        Task.Delay(delay, cancellationToken);
}
