namespace ServerStartupOrchestrator.Core.Domain;

public sealed record ServerLoadSnapshot(
    double? CpuUtilityPercent,
    double? DiskQueueLength,
    DateTimeOffset TimestampUtc)
{
    public bool IsKnown =>
        IsValid(CpuUtilityPercent, maximum: 100) &&
        IsValid(DiskQueueLength);

    private static bool IsValid(double? value, double? maximum = null) =>
        value.HasValue &&
        double.IsFinite(value.Value) &&
        value.Value >= 0 &&
        (!maximum.HasValue || value.Value <= maximum.Value);
}
