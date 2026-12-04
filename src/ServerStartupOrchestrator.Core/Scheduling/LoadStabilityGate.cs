using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Scheduling;

/// <summary>
/// Enforces both the per-sample thresholds and the elapsed duration of the
/// requested stability window. A dense burst of samples cannot masquerade as
/// a complete time window.
/// </summary>
public static class LoadStabilityGate
{
    public static LoadGateDecision Evaluate(
        IReadOnlyList<ServerLoadSnapshot> samples,
        LoadStabilityPolicy policy,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(policy);
        policy.Validate();

        var decision = LoadWindowEvaluator.Evaluate(
            samples,
            policy.RequiredSamples,
            policy.CpuThresholdPercent,
            policy.DiskQueueThreshold,
            policy.MaximumSampleAge,
            nowUtc);

        if (!decision.AllowsStart)
            return decision;

        var firstRequiredSample = samples[samples.Count - policy.RequiredSamples];
        if (firstRequiredSample.TimestampUtc > nowUtc - policy.Window)
        {
            return new LoadGateDecision(
                LoadGateStatus.InsufficientSamples,
                decision.ConsecutiveGoodSamples,
                "The collected samples do not span the complete configured load-stability window.");
        }

        return decision;
    }
}
