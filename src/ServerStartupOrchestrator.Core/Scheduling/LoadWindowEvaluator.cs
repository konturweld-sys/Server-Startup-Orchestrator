using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Scheduling;

public static class LoadWindowEvaluator
{
    public static LoadGateDecision Evaluate(
        IReadOnlyList<ServerLoadSnapshot> samples,
        int requiredSamples,
        double maxCpuUtilityPercent,
        double maxDiskQueueLength,
        TimeSpan maximumSampleAge,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(samples);

        if (requiredSamples < 1)
            throw new ArgumentOutOfRangeException(nameof(requiredSamples));

        if (!double.IsFinite(maxCpuUtilityPercent) ||
            maxCpuUtilityPercent < 0 ||
            maxCpuUtilityPercent > 100)
            throw new ArgumentOutOfRangeException(nameof(maxCpuUtilityPercent));

        if (!double.IsFinite(maxDiskQueueLength) || maxDiskQueueLength < 0)
            throw new ArgumentOutOfRangeException(nameof(maxDiskQueueLength));

        if (maximumSampleAge <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maximumSampleAge));

        if (samples.Count < requiredSamples)
        {
            return new LoadGateDecision(
                LoadGateStatus.InsufficientSamples,
                0,
                "The complete consecutive load window has not been collected.");
        }

        var window = samples.Skip(samples.Count - requiredSamples).ToArray();

        for (var index = 0; index < window.Length; index++)
        {
            var sample = window[index];

            if (!sample.IsKnown)
            {
                return new LoadGateDecision(
                    LoadGateStatus.Unknown,
                    index,
                    "A required CPU or disk metric is unavailable or invalid.");
            }

            var age = nowUtc - sample.TimestampUtc;
            if (age < TimeSpan.Zero || age > maximumSampleAge)
            {
                return new LoadGateDecision(
                    LoadGateStatus.Unknown,
                    index,
                    "A load sample is stale or has a future timestamp.");
            }

            if (sample.CpuUtilityPercent!.Value > maxCpuUtilityPercent ||
                sample.DiskQueueLength!.Value > maxDiskQueueLength)
            {
                return new LoadGateDecision(
                    LoadGateStatus.AboveThreshold,
                    index,
                    "A sample in the stability window exceeded a configured threshold.");
            }

            if (index > 0 && sample.TimestampUtc <= window[index - 1].TimestampUtc)
            {
                return new LoadGateDecision(
                    LoadGateStatus.Unknown,
                    index,
                    "Load sample timestamps are not strictly increasing.");
            }
        }

        return new LoadGateDecision(
            LoadGateStatus.Stable,
            requiredSamples,
            "Every sample in the complete window is fresh, known, and within thresholds.");
    }
}
