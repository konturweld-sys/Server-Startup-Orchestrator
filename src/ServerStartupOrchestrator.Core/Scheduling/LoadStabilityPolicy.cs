namespace ServerStartupOrchestrator.Core.Scheduling;

/// <summary>Configuration for a complete, fresh load-stability window.</summary>
public sealed record LoadStabilityPolicy(
    TimeSpan Window,
    int RequiredSamples,
    double CpuThresholdPercent,
    double DiskQueueThreshold,
    TimeSpan MaximumSampleAge)
{
    public void Validate()
    {
        if (Window <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(Window));
        if (RequiredSamples < 2) throw new ArgumentOutOfRangeException(nameof(RequiredSamples), "At least two samples are required to establish stability.");
        if (!double.IsFinite(CpuThresholdPercent) || CpuThresholdPercent < 0 || CpuThresholdPercent > 100)
            throw new ArgumentOutOfRangeException(nameof(CpuThresholdPercent));
        if (!double.IsFinite(DiskQueueThreshold) || DiskQueueThreshold < 0)
            throw new ArgumentOutOfRangeException(nameof(DiskQueueThreshold));
        if (MaximumSampleAge < Window) throw new ArgumentOutOfRangeException(nameof(MaximumSampleAge), "MaximumSampleAge must cover the complete stability window.");
    }
}
