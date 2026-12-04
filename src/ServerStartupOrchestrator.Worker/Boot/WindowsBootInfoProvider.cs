using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Runtime;

namespace ServerStartupOrchestrator.Worker.Boot;

/// <summary>
/// Reads the current kernel boot time from GetTickCount64 and cross-checks it
/// against the latest Kernel-General/12 event. Missing or contradictory evidence
/// is reported as unreliable so Core remains fail-closed.
/// </summary>
public sealed class WindowsBootInfoProvider : ISystemBootSnapshotProvider
{
    private static readonly TimeSpan MaximumBootAge = TimeSpan.FromDays(365.25 * 10);
    private static readonly TimeSpan MaximumCrossCheckDrift = TimeSpan.FromMinutes(2);

    public ValueTask<SystemBootSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;

        try
        {
            var uptimeMilliseconds = GetTickCount64();
            if (uptimeMilliseconds == 0)
                return ValueTask.FromResult(Unreliable(now));

            var uptime = TimeSpan.FromMilliseconds(uptimeMilliseconds);
            var estimatedBootTime = now - uptime;
            if (uptime <= TimeSpan.Zero || uptime > MaximumBootAge ||
                estimatedBootTime > now || estimatedBootTime < DateTimeOffset.UnixEpoch)
                return ValueTask.FromResult(Unreliable(now));

            var kernelBoot = ReadLatestKernelBootEvent();
            if (kernelBoot is null ||
                (kernelBoot.Value.BootTimeUtc - estimatedBootTime).Duration() > MaximumCrossCheckDrift)
                return ValueTask.FromResult(Unreliable(now));

            var bootId = $"kernel-general-12:{kernelBoot.Value.RecordId}:{kernelBoot.Value.BootTimeUtc.UtcTicks}";
            return ValueTask.FromResult(new SystemBootSnapshot(
                IsReliable: true,
                CurrentBootId: bootId,
                CurrentBootTimeUtc: kernelBoot.Value.BootTimeUtc,
                CurrentUtcNow: now));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is EventLogException or UnauthorizedAccessException or
            InvalidOperationException or System.ComponentModel.Win32Exception or
            IOException or ArgumentException)
        {
            return ValueTask.FromResult(Unreliable(now));
        }
    }

    private static (long RecordId, DateTimeOffset BootTimeUtc)? ReadLatestKernelBootEvent()
    {
        const string query = "*[System[Provider[@Name='Microsoft-Windows-Kernel-General'] and (EventID=12)]]";
        var eventQuery = new EventLogQuery("System", PathType.LogName, query)
        {
            ReverseDirection = true,
            TolerateQueryErrors = false
        };

        using var reader = new EventLogReader(eventQuery);
        using var record = reader.ReadEvent();
        if (record?.TimeCreated is not DateTime created || record.RecordId is not long recordId || recordId <= 0)
            return null;

        return (recordId, new DateTimeOffset(created.ToUniversalTime(), TimeSpan.Zero));
    }

    private static SystemBootSnapshot Unreliable(DateTimeOffset now) =>
        new(false, null, null, now);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern ulong GetTickCount64();
}
