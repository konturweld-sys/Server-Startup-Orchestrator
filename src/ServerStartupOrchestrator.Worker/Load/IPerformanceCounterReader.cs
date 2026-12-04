namespace ServerStartupOrchestrator.Worker.Load;

/// <summary>Small seam that makes counter warm-up and failure behavior testable.</summary>
public interface IPerformanceCounterReader : IDisposable
{
    float ReadCpuUtilityPercent();
    float ReadDiskQueueLength();
}
