using System.Threading.Channels;

namespace ServerStartupOrchestrator.Core.Notifications;

/// <summary>
/// Bounded in-memory notification outbox. Producers never await the sink; overflow
/// drops the oldest queued diagnostic so monitoring remains independent of Telegram.
/// </summary>
public sealed class DiagnosticNotificationDispatcher : IAsyncDisposable
{
    private readonly Channel<OrchestratorEvent> _channel;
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
    }

    /// <summary>Returns immediately and never calls or waits for the delivery sink.</summary>
    public bool TryEnqueue(OrchestratorEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return _deduplicator.ShouldDispatch(item) && _channel.Writer.TryWrite(item);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await foreach (var item in _channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            for (var attempt = 1; attempt <= _policy.DeliveryAttempts; attempt++)
            {
                try
                {
                    await _sink.DeliverAsync(item, cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    if (attempt == _policy.DeliveryAttempts)
                        break; // Delivery failure is isolated from the producer/runtime loop.
                    if (_policy.RetryInterval > TimeSpan.Zero)
                        await Task.Delay(_policy.RetryInterval, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _channel.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
