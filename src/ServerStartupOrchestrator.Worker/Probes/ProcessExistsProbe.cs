using System.Diagnostics;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Probes;

namespace ServerStartupOrchestrator.Worker.Probes;

public sealed class ProcessExistsProbe(string processName) : TimedReadinessProbe("process-present")
{
    private readonly string _processName = Path.GetFileNameWithoutExtension(processName);

    public static bool Exists(string processName)
    {
        var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(processName));
        try { return processes.Any(process => !process.HasExited); }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    protected override Task<(ReadinessStatus, ProbeFailureKind, bool, string)> ExecuteCoreAsync(
        ProbeContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var exists = Exists(_processName);
        return Task.FromResult(exists
            ? (ReadinessStatus.Ready, ProbeFailureKind.None, false, $"Process '{_processName}' is running.")
            : (ReadinessStatus.NotReady, ProbeFailureKind.ExecutableMissing, true, $"Process '{_processName}' is not running."));
    }
}
