using ServerStartupOrchestrator.Worker.Boot;
using ServerStartupOrchestrator.Worker.Load;

namespace ServerStartupOrchestrator.Worker;

internal static class WindowsAdapterSelfTests
{
    public static async Task RunAsync()
    {
        VerifyBootEvidence();
        await VerifyPerformanceCounterWarmupAsync().ConfigureAwait(false);
        await VerifyPerformanceCounterFailureAndRecoveryAsync().ConfigureAwait(false);
    }

    private static void VerifyBootEvidence()
    {
        var now = DateTimeOffset.UtcNow;
        var valid = new WindowsBootEvidence(now, 60_000, 42, now.AddSeconds(-60));
        var reliable = new WindowsBootInfoProvider(new FakeBootSource(valid))
            .GetSnapshotAsync(CancellationToken.None).Result;
        if (!reliable.IsReliable || string.IsNullOrWhiteSpace(reliable.CurrentBootId))
            throw new InvalidOperationException("Valid boot evidence was not accepted.");

        var missingEvent = valid with { KernelBootEventRecordId = null };
        var missing = new WindowsBootInfoProvider(new FakeBootSource(missingEvent))
            .GetSnapshotAsync(CancellationToken.None).Result;
        if (missing.IsReliable)
            throw new InvalidOperationException("Missing boot event must produce an unreliable snapshot.");

        var contradictory = valid with { KernelBootEventTimeUtc = now.AddMinutes(-5) };
        var mismatch = new WindowsBootInfoProvider(new FakeBootSource(contradictory))
            .GetSnapshotAsync(CancellationToken.None).Result;
        if (mismatch.IsReliable)
            throw new InvalidOperationException("Contradictory boot timestamps must produce an unreliable snapshot.");
    }

    private static async Task VerifyPerformanceCounterWarmupAsync()
    {
        var reader = new FakeCounterReader();
        using var provider = new WindowsPerformanceLoadProvider(() => reader);
        var samples = await provider.GetWindowAsync(TimeSpan.FromMinutes(1), CancellationToken.None)
            .ConfigureAwait(false);
        if (samples.Count != 1 || !samples[0].IsKnown ||
            samples[0].CpuUtilityPercent == 0 || samples[0].DiskQueueLength == 0)
            throw new InvalidOperationException("Counter warm-up published an invalid first sample.");
    }

    private static async Task VerifyPerformanceCounterFailureAndRecoveryAsync()
    {
        var failedReader = new FakeCounterReader(throwOnSecondCpuRead: true);
        var recoveredReader = new FakeCounterReader();
        var readers = new Queue<IPerformanceCounterReader>([failedReader, recoveredReader]);
        using var provider = new WindowsPerformanceLoadProvider(() => readers.Dequeue());

        var failed = await provider.GetWindowAsync(TimeSpan.FromMinutes(1), CancellationToken.None)
            .ConfigureAwait(false);
        if (failed.Count != 1 || failed[0].IsKnown || !failedReader.IsDisposed)
            throw new InvalidOperationException("Counter exception did not dispose the reader and return Unknown.");

        var recovered = await provider.GetWindowAsync(TimeSpan.FromMinutes(1), CancellationToken.None)
            .ConfigureAwait(false);
        if (recovered.Count != 2 || !recovered[^1].IsKnown || recoveredReader.CpuReadCount < 2)
            throw new InvalidOperationException("Counter recovery did not repeat warm-up before publishing data.");
    }

    private sealed class FakeBootSource(WindowsBootEvidence evidence) : IWindowsBootSource
    {
        public WindowsBootEvidence ReadEvidence(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return evidence;
        }
    }

    private sealed class FakeCounterReader(bool throwOnSecondCpuRead = false) : IPerformanceCounterReader
    {
        public int CpuReadCount { get; private set; }
        public bool IsDisposed { get; private set; }

        public float ReadCpuUtilityPercent()
        {
            CpuReadCount++;
            if (throwOnSecondCpuRead && CpuReadCount == 2)
                throw new InvalidOperationException("Simulated counter failure.");
            return CpuReadCount == 1 ? 0 : 35;
        }

        public float ReadDiskQueueLength() => CpuReadCount == 1 ? 0 : 1;

        public void Dispose() => IsDisposed = true;
    }
}
