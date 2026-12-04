namespace ServerStartupOrchestrator.Worker.Boot;

public sealed record WindowsBootEvidence(
    DateTimeOffset CurrentUtcNow,
    ulong UptimeMilliseconds,
    long? KernelBootEventRecordId,
    DateTimeOffset? KernelBootEventTimeUtc);

public interface IWindowsBootSource
{
    WindowsBootEvidence ReadEvidence(CancellationToken cancellationToken);
}
