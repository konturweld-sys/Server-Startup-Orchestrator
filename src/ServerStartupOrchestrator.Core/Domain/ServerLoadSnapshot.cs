namespace ServerStartupOrchestrator.Core.Domain;

public sealed record ServerLoadSnapshot(
    double? CpuUtilityPercent,
    double? DiskQueueLength,
    DateTimeOffset TimestampUtc)
{
    public bool IsKnown =>
        IsValid(CpuUtilityPercent) &&
        IsValid(DiskQueueLength);

    private static bool IsValid(double? value) =>
        value.HasValue &&
        double.IsFinite(value.Value) &&
        value.Value >= 0;
}
