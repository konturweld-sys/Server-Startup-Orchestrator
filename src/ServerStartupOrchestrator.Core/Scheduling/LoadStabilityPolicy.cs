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
        if (RequiredSamples < 1) throw new ArgumentOutOfRangeException(nameof(RequiredSamples));
        if (!double.IsFinite(CpuThresholdPercent) || CpuThresholdPercent < 0 || CpuThresholdPercent > 100)
            throw new ArgumentOutOfRangeException(nameof(CpuThresholdPercent));
        if (!double.IsFinite(DiskQueueThreshold) || DiskQueueThreshold < 0)
            throw new ArgumentOutOfRangeException(nameof(DiskQueueThreshold));
        if (MaximumSampleAge <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(MaximumSampleAge));
    }
}
