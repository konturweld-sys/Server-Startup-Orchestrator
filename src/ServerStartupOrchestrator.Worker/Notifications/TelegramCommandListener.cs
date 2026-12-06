using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ServerStartupOrchestrator.Core.Commands;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ServerStartupOrchestrator.Worker.Notifications;

/// <summary>
/// Long-polling adapter for interactive commands. Notification delivery remains
/// owned by TelegramOutboxSender; command replies are sent directly and are never
/// placed in the durable notification Outbox.
/// </summary>
public sealed class TelegramCommandListener(
    ITelegramBotClient? botClient,
    IBotCommandHandler? commandHandler,
    bool enabled,
    TimeSpan responseTimeout,
    Action<string>? pollingErrorSink,
    ILogger<TelegramCommandListener> logger) : BackgroundService
{
    private static readonly TimeSpan PollingLogInterval = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<Type, DateTimeOffset> _lastPollingLogByException = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!enabled || botClient is null || commandHandler is null)
        {
            logger.LogInformation("Interactive Telegram commands are disabled; listener will not start.");
            return;
        }

        if (responseTimeout < TimeSpan.FromSeconds(1) || responseTimeout > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(responseTimeout));

        try
        {
            await botClient.SetMyCommands(
            [
                new BotCommand { Command = "status", Description = "Сводка состояния сервера" },
                new BotCommand { Command = "incident", Description = "Карточка инцидента по ID" },
                new BotCommand { Command = "plan_reboot", Description = "Запланировать перезагрузку ОС" },
                new BotCommand { Command = "cancel_reboot", Description = "Отменить маркер перезагрузки" },
                new BotCommand { Command = "maintenance", Description = "Управление режимом обслуживания" },
                new BotCommand { Command = "help", Description = "Справка по командам" }
            ], cancellationToken: stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            logger.LogWarning("Telegram command menu registration failed ({FailureType}); polling will continue.",
                exception.GetType().Name);
            WritePollingEvent($"Telegram command menu registration failed ({exception.GetType().Name}).");
        }

        botClient.StartReceiving(
            HandleUpdateAsync,
            HandlePollingErrorAsync,
            new ReceiverOptions
            {
                AllowedUpdates = [UpdateType.Message],
                DropPendingUpdates = true
            },
            stoppingToken);

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal hosted-service shutdown.
        }
    }

    private async Task HandleUpdateAsync(
        ITelegramBotClient client,
        Update update,
        CancellationToken cancellationToken)
    {
        if (update.Message is not { Text: { Length: > 0 } text } message)
            return;

        var sentAtUtc = new DateTimeOffset(DateTime.SpecifyKind(message.Date, DateTimeKind.Utc));
        var command = new IncomingBotCommand(
            message.Chat.Id,
            message.From?.Id,
            text,
            sentAtUtc);

        var response = await commandHandler!.HandleAsync(command, cancellationToken).ConfigureAwait(false);
        if (!response.ShouldReply)
            return;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(responseTimeout);
        try
        {
            await client.SendMessage(
                message.Chat.Id,
                response.ReplyText,
                parseMode: ParseMode.Html,
                cancellationToken: timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning("Interactive Telegram response failed ({FailureType}).",
                exception.GetType().Name);
        }
    }

    private Task HandlePollingErrorAsync(
        ITelegramBotClient client,
        Exception exception,
        HandleErrorSource source,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.CompletedTask;

        var now = DateTimeOffset.UtcNow;
        var exceptionType = exception.GetType();
        if (!ShouldWritePollingError(exceptionType, now))
            return Task.CompletedTask;

        var message = $"Telegram long polling error ({exceptionType.Name}, source {source}); retry is handled by Telegram.Bot.";
        logger.LogWarning("{PollingError}", message);
        WritePollingEvent(message);
        return Task.CompletedTask;
    }

    private bool ShouldWritePollingError(Type exceptionType, DateTimeOffset now)
    {
        while (true)
        {
            if (_lastPollingLogByException.TryGetValue(exceptionType, out var previous))
            {
                if (now - previous < PollingLogInterval)
                    return false;
                if (_lastPollingLogByException.TryUpdate(exceptionType, now, previous))
                    return true;
            }
            else if (_lastPollingLogByException.TryAdd(exceptionType, now))
            {
                return true;
            }
        }
    }

    private void WritePollingEvent(string message)
    {
        try { pollingErrorSink?.Invoke(message); }
        catch (Exception exception)
        {
            logger.LogWarning("Telegram polling Event Log sink failed ({FailureType}).",
                exception.GetType().Name);
        }
    }
}
