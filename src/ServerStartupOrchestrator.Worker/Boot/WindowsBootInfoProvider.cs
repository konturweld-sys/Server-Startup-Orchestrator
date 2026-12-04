using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Runtime;

namespace ServerStartupOrchestrator.Worker.Boot;

/// <summary>
/// Reads the current kernel boot time from GetTickCount64 and cross-checks it
/// against Kernel-General/12. Missing or contradictory evidence remains
/// unreliable so Core keeps automatic actions fail-closed.
/// </summary>
public sealed class WindowsBootInfoProvider : ISystemBootSnapshotProvider
{
    private static readonly TimeSpan MaximumBootAge = TimeSpan.FromDays(365.25 * 10);
    private static readonly TimeSpan MaximumCrossCheckDrift = TimeSpan.FromMinutes(2);
    private readonly IWindowsBootSource _source;

    public WindowsBootInfoProvider() : this(new WindowsBootSource())
    {
    }

    public WindowsBootInfoProvider(IWindowsBootSource source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
    }

    public ValueTask<SystemBootSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;

        try
        {
            var evidence = _source.ReadEvidence(cancellationToken);
            now = evidence.CurrentUtcNow;
            if (now.Offset != TimeSpan.Zero || evidence.UptimeMilliseconds == 0 ||
                evidence.KernelBootEventRecordId is not long recordId || recordId <= 0 ||
                evidence.KernelBootEventTimeUtc is not DateTimeOffset eventBootTime ||
                eventBootTime.Offset != TimeSpan.Zero)
                return ValueTask.FromResult(Unreliable(now));

            var uptime = TimeSpan.FromMilliseconds(evidence.UptimeMilliseconds);
            var estimatedBootTime = now - uptime;
            if (uptime <= TimeSpan.Zero || uptime > MaximumBootAge ||
                estimatedBootTime > now || estimatedBootTime < DateTimeOffset.UnixEpoch ||
                eventBootTime > now ||
                (eventBootTime - estimatedBootTime).Duration() > MaximumCrossCheckDrift)
                return ValueTask.FromResult(Unreliable(now));

            var bootId = $"kernel-general-12:{recordId}:{eventBootTime.UtcTicks}";
            return ValueTask.FromResult(new SystemBootSnapshot(
                IsReliable: true,
                CurrentBootId: bootId,
                CurrentBootTimeUtc: eventBootTime,
                CurrentUtcNow: now));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return ValueTask.FromResult(Unreliable(now));
        }
    }

    private static SystemBootSnapshot Unreliable(DateTimeOffset now) =>
        new(false, null, null, now);
}
