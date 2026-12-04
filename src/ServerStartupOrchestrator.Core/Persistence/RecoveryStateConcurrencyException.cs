namespace ServerStartupOrchestrator.Core.Persistence;

public sealed class RecoveryStateConcurrencyException : InvalidOperationException
{
    public RecoveryStateConcurrencyException(long expectedGeneration, long actualGeneration)
        : base($"Recovery state generation conflict. Expected {expectedGeneration}, actual {actualGeneration}.")
    {
        ExpectedGeneration = expectedGeneration;
        ActualGeneration = actualGeneration;
    }

    public long ExpectedGeneration { get; }

    public long ActualGeneration { get; }
}
