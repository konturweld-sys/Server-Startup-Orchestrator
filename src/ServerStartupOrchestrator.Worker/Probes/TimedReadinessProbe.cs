using System.Diagnostics;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Probes;

namespace ServerStartupOrchestrator.Worker.Probes;

public abstract class TimedReadinessProbe(string probeId) : IReadinessProbe
{
    public string ProbeId { get; } = probeId;

    public async ValueTask<ProbeResult> ExecuteAsync(ProbeContext context, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var now = DateTimeOffset.UtcNow;
        if (context.Timeout <= TimeSpan.Zero)
            return Result(context, ReadinessStatus.Unknown, ProbeFailureKind.Timeout, true, "Probe timeout expired before execution.", started, now);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(context.Timeout);
        try
        {
            var (status, failure, retryable, summary) = await ExecuteCoreAsync(context, timeout.Token).ConfigureAwait(false);
            return Result(context, status, failure, retryable, summary, started, now);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Result(context, ReadinessStatus.NotReady, ProbeFailureKind.Timeout, true,
                "Probe exceeded its configured timeout.", started, now);
        }
        catch (Exception ex)
        {
            return Result(context, ReadinessStatus.NotReady, ProbeFailureKind.ProbeError, true,
                ex.Message, started, now);
        }
    }

    protected abstract Task<(ReadinessStatus Status, ProbeFailureKind Failure, bool Retryable, string Summary)>
        ExecuteCoreAsync(ProbeContext context, CancellationToken cancellationToken);

    private ProbeResult Result(ProbeContext context, ReadinessStatus status, ProbeFailureKind failure,
        bool retryable, string summary, long started, DateTimeOffset observed) =>
        new(ProbeId, context.ComponentId, status, observed,
            Stopwatch.GetElapsedTime(started), failure, retryable, summary);
}
