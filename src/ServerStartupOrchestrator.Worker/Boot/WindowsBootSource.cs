using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;

namespace ServerStartupOrchestrator.Worker.Boot;

/// <summary>Reads uptime and the latest Kernel-General/12 record from Windows.</summary>
public sealed class WindowsBootSource : IWindowsBootSource
{
    public WindowsBootEvidence ReadEvidence(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;
        var uptime = GetTickCount64();
        var bootEvent = ReadLatestKernelBootEvent();
        return new WindowsBootEvidence(now, uptime, bootEvent?.RecordId, bootEvent?.BootTimeUtc);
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

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern ulong GetTickCount64();
}
