namespace ServerStartupOrchestrator.Core.Persistence;

public sealed class RecoveryStateCorruptException : IOException
{
    public RecoveryStateCorruptException(string message)
        : base(message)
    {
    }

    public RecoveryStateCorruptException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
