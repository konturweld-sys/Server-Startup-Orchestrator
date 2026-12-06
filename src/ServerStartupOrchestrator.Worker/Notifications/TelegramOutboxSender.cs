using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ServerStartupOrchestrator.Core.Notifications;
using Telegram.Bot;
using Telegram.Bot.Exceptions;

namespace ServerStartupOrchestrator.Worker.Notifications;

/// <summary>Delivers the oldest durable event and acknowledges it only after Telegram confirms success.</summary>
public sealed class TelegramOutboxSender(
    FileSystemOutboxStore outbox,
    ITelegramBotClient botClient,
    string adminChatId,
    TimeSpan requestTimeout,
    ILogger<TelegramOutboxSender> logger) : BackgroundService
{
    private static readonly TimeSpan[] Backoff =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromMinutes(5)
    ];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(adminChatId))
            throw new InvalidOperationException("Telegram sender requires a configured AdminChatId.");
        ArgumentNullException.ThrowIfNull(botClient);
        if (requestTimeout < TimeSpan.FromSeconds(1) || requestTimeout > TimeSpan.FromSeconds(60))
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));

        while (!stoppingToken.IsCancellationRequested)
        {
            OutboxRecord? record;
            try
            {
                record = await outbox.ReadOldestAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError("Outbox read failed ({FailureType}); delivery will retry.", exception.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
                continue;
            }

            if (record is null)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
                continue;
            }

            var delivered = false;
            var attempt = 0;
            while (!delivered && !stoppingToken.IsCancellationRequested)
            {
                attempt++;
                var result = await TrySendAsync(record.Event, stoppingToken).ConfigureAwait(false);
                if (result.Success)
                {
                    try
                    {
                        await outbox.AcknowledgeDeliveredAsync(record.FileName, stoppingToken).ConfigureAwait(false);
                        delivered = true;
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        logger.LogError("Telegram accepted an event but its outbox acknowledgement failed ({FailureType}); duplicate delivery may occur.",
                            exception.GetType().Name);
                        await Task.Delay(GetBackoff(attempt), stoppingToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    var delay = result.RetryAfter ?? GetBackoff(attempt);
                    logger.LogWarning("Telegram delivery failed ({FailureKind}); retrying after {DelaySeconds} seconds.",
                        result.FailureKind, delay.TotalSeconds);
                    await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task<SendResult> TrySendAsync(OrchestratorEvent item, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(requestTimeout);

        try
        {
            await botClient.SendMessage(
                adminChatId,
                BuildMessage(item),
                cancellationToken: timeout.Token).ConfigureAwait(false);
            return SendResult.Delivered;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return SendResult.Failed("RequestTimeout");
        }
        catch (ApiRequestException exception)
        {
            var retryAfter = exception.ErrorCode == 429 ? exception.Parameters?.RetryAfter : null;
            if (retryAfter is > 0)
                return SendResult.RateLimited(TimeSpan.FromSeconds(retryAfter.Value));
            return SendResult.Failed($"Api{exception.ErrorCode}");
        }
        catch (RequestException exception)
        {
            return SendResult.Failed($"Request{exception.GetType().Name}");
        }
        catch (HttpRequestException)
        {
            return SendResult.Failed("NetworkError");
        }
    }

    private static string BuildMessage(OrchestratorEvent item)
    {
        var severity = item.Severity.ToString().ToUpperInvariant();
        var reason = DiagnosticSecretRedactor.Redact(item.Reason);
        var localTime = item.OccurredAtUtc.ToLocalTime()
            .ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
        var message = $"[{severity}] {item.EventCode}\nComponent: {item.ComponentId}\nState: {item.State}\nUTC: {item.OccurredAtUtc:O}\nLOCAL: {localTime}\n{reason}";
        return message.Length <= 4000 ? message : message[..3997] + "...";
    }

    private static TimeSpan GetBackoff(int attempt) => Backoff[Math.Min(attempt - 1, Backoff.Length - 1)];

    private sealed record SendResult(bool Success, TimeSpan? RetryAfter, string FailureKind)
    {
        public static SendResult Delivered { get; } = new(true, null, "Success");
        public static SendResult Failed(string kind) => new(false, null, kind);
        public static SendResult RateLimited(TimeSpan delay) => new(false, delay, "RateLimited");
    }
}
