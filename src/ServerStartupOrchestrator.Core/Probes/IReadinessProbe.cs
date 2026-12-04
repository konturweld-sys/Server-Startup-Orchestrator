namespace ServerStartupOrchestrator.Core.Probes;

public interface IReadinessProbe
{
    string ProbeId { get; }

    ValueTask<ProbeResult> ExecuteAsync(
        ProbeContext context,
        CancellationToken cancellationToken);
}
