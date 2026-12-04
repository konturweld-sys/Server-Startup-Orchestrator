using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ServerStartupOrchestrator.Core.Notifications;

namespace ServerStartupOrchestrator.Worker.Notifications;

/// <summary>Delivers the oldest durable event and acknowledges it only after Telegram confirms success.</summary>
public sealed class TelegramOutboxSender(
    FileSystemOutboxStore outbox,
    HttpClient httpClient,
    string botToken,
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
        if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(adminChatId))
            throw new InvalidOperationException("Telegram sender requires a configured token and AdminChatId.");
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
            var message = BuildMessage(item);
            var endpoint = new Uri($"https://api.telegram.org/bot{botToken}/sendMessage");
            using var response = await httpClient.PostAsJsonAsync(endpoint,
                new TelegramSendRequest(adminChatId, message), timeout.Token).ConfigureAwait(false);

            TelegramApiResponse? api;
            try
            {
                api = await response.Content.ReadFromJsonAsync<TelegramApiResponse>(
                    cancellationToken: timeout.Token).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return SendResult.Failed(response.StatusCode == (HttpStatusCode)429 ? "RateLimitedInvalidBody" : "InvalidResponse");
            }

            if (response.IsSuccessStatusCode && api?.Ok == true)
                return SendResult.Delivered;

            var retryAfterSeconds = api?.Parameters?.RetryAfter;
            if (response.StatusCode == (HttpStatusCode)429 &&
                retryAfterSeconds.HasValue && retryAfterSeconds.Value > 0)
                return SendResult.RateLimited(TimeSpan.FromSeconds(retryAfterSeconds.Value));

            return SendResult.Failed($"Http{(int)response.StatusCode}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return SendResult.Failed("RequestTimeout");
        }
        catch (HttpRequestException)
        {
            return SendResult.Failed("NetworkError");
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            return SendResult.Failed("TransportError");
        }
    }

    private static string BuildMessage(OrchestratorEvent item)
    {
        var severity = item.Severity.ToString().ToUpperInvariant();
        var reason = DiagnosticSecretRedactor.Redact(item.Reason);
        var message = $"[{severity}] {item.EventCode}\nComponent: {item.ComponentId}\nState: {item.State}\nUTC: {item.OccurredAtUtc:O}\n{reason}";
        return message.Length <= 4000 ? message : message[..3997] + "...";
    }

    private static TimeSpan GetBackoff(int attempt) => Backoff[Math.Min(attempt - 1, Backoff.Length - 1)];

    private sealed record TelegramSendRequest(
        [property: JsonPropertyName("chat_id")] string ChatId,
        [property: JsonPropertyName("text")] string Text);

    private sealed record TelegramApiResponse(bool Ok, TelegramResponseParameters? Parameters);
    private sealed record TelegramResponseParameters(int? RetryAfter);

    private sealed record SendResult(bool Success, TimeSpan? RetryAfter, string FailureKind)
    {
        public static SendResult Delivered { get; } = new(true, null, "Success");
        public static SendResult Failed(string kind) => new(false, null, kind);
        public static SendResult RateLimited(TimeSpan delay) => new(false, delay, "RateLimited");
    }
}
