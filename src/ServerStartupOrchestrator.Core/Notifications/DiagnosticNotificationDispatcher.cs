using System.Threading.Channels;

namespace ServerStartupOrchestrator.Core.Notifications;

/// <summary>
/// Bounded in-memory notification queue for ordinary diagnostics plus a separate
/// priority channel for Critical events. Producers never await the delivery sink.
/// </summary>
public sealed class DiagnosticNotificationDispatcher : IAsyncDisposable
{
    private readonly Channel<OrchestratorEvent> _channel;
    private readonly Channel<OrchestratorEvent> _criticalChannel;
    private readonly IOrchestratorEventSink _sink;
    private readonly DiagnosticNotificationPolicy _policy;
    private readonly NotificationDeduplicator _deduplicator;

    public DiagnosticNotificationDispatcher(
        IOrchestratorEventSink sink,
        DiagnosticNotificationPolicy policy,
        NotificationDeduplicator? deduplicator = null)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _policy.Validate();
        _deduplicator = deduplicator ?? new NotificationDeduplicator(policy.RepeatNotificationCooldown);
        _channel = Channel.CreateBounded<OrchestratorEvent>(new BoundedChannelOptions(policy.QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        _criticalChannel = Channel.CreateUnbounded<OrchestratorEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
    }

    /// <summary>Returns immediately. Critical events use a non-dropping priority queue.</summary>
    public bool TryEnqueue(OrchestratorEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!_deduplicator.ShouldDispatch(item))
            return false;

        return item.Severity == OrchestratorEventSeverity.Critical
            ? _criticalChannel.Writer.TryWrite(item)
            : _channel.Writer.TryWrite(item);
    }

    /// <summary>
    /// Delivers a one-time event directly to the host sink so durable destinations
    /// can commit it before the producer records the operation as complete.
    /// Callers must provide a stable EventId for idempotent durable delivery.
    /// </summary>
    public ValueTask DeliverDurablyAsync(OrchestratorEvent item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        return _sink.DeliverAsync(item, cancellationToken);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_criticalChannel.Reader.TryRead(out var critical))
            {
                await DeliverWithRetryAsync(critical, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (_channel.Reader.TryRead(out var ordinary))
            {
                await DeliverWithRetryAsync(ordinary, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var criticalWait = _criticalChannel.Reader.WaitToReadAsync(cancellationToken).AsTask();
            var ordinaryWait = _channel.Reader.WaitToReadAsync(cancellationToken).AsTask();

            if (criticalWait.IsCompletedSuccessfully && !criticalWait.Result)
            {
                if (ordinaryWait.IsCompletedSuccessfully && !ordinaryWait.Result)
                    break;
                await ordinaryWait.ConfigureAwait(false);
                continue;
            }

            if (ordinaryWait.IsCompletedSuccessfully && !ordinaryWait.Result)
            {
                await criticalWait.ConfigureAwait(false);
                continue;
            }

            await Task.WhenAny(criticalWait, ordinaryWait).ConfigureAwait(false);
        }
    }

    private async Task DeliverWithRetryAsync(OrchestratorEvent item, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= _policy.DeliveryAttempts; attempt++)
        {
            try
            {
                await _sink.DeliverAsync(item, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                if (attempt == _policy.DeliveryAttempts)
                    return; // The configured attempt limit remains observable to Core-only sinks.
                if (_policy.RetryInterval > TimeSpan.Zero)
                    await Task.Delay(_policy.RetryInterval, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _criticalChannel.Writer.TryComplete();
        _channel.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
