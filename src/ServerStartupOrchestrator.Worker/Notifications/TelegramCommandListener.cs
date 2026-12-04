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
/// Long-polling adapter. It shares the sender's ITelegramBotClient instance;
/// command replies bypass the durable event Outbox by design.
/// </summary>
public sealed class TelegramCommandListener(
    ITelegramBotClient botClient,
    IBotCommandHandler commandHandler,
    long adminChatId,
    TimeSpan requestTimeout,
    ILogger<TelegramCommandListener> logger) : BackgroundService
{
    private static readonly TimeSpan PollingLogCooldown = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<Type, DateTimeOffset> _lastPollingLogByException = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ArgumentNullException.ThrowIfNull(botClient);
        ArgumentNullException.ThrowIfNull(commandHandler);
        if (adminChatId == 0)
            throw new ArgumentOutOfRangeException(nameof(adminChatId));
        if (requestTimeout < TimeSpan.FromSeconds(1) || requestTimeout > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));

        using var startupTimeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        startupTimeout.CancelAfter(requestTimeout);
        try
        {
            await botClient.SetMyCommands(
            [
                new BotCommand { Command = "status", Description = "Состояние оркестратора" },
                new BotCommand { Command = "incident", Description = "Карточка активного инцидента" },
                new BotCommand { Command = "plan-reboot", Description = "Отметить плановую перезагрузку" },
                new BotCommand { Command = "cancel-reboot", Description = "Отменить маркер перезагрузки" },
                new BotCommand { Command = "help", Description = "Справка по командам" }
            ], cancellationToken: startupTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            logger.LogWarning("Telegram command menu registration failed ({FailureType}); polling will continue.",
                exception.GetType().Name);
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

        logger.LogInformation("Telegram interactive command polling started.");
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
        var message = update.Message;
        if (message is null || string.IsNullOrWhiteSpace(message.Text))
            return;

        var sentAt = message.Date.Kind switch
        {
            DateTimeKind.Utc => new DateTimeOffset(message.Date),
            DateTimeKind.Local => new DateTimeOffset(message.Date.ToUniversalTime()),
            _ => new DateTimeOffset(DateTime.SpecifyKind(message.Date, DateTimeKind.Utc))
        };
        var incoming = new IncomingBotCommand(
            message.Chat.Id,
            message.From?.Id,
            message.Text,
            sentAt);

        BotCommandResponse response;
        try
        {
            response = await commandHandler.HandleAsync(incoming, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            logger.LogError("Telegram command processing failed ({FailureType}).", exception.GetType().Name);
            return;
        }

        if (!response.ShouldReply || string.IsNullOrWhiteSpace(response.ReplyText))
            return;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(requestTimeout);
        try
        {
            await client.SendMessage(
                chatId: message.Chat.Id,
                text: response.ReplyText,
                parseMode: ParseMode.Html,
                cancellationToken: timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning("Interactive Telegram reply failed ({FailureType}).",
                exception.GetType().Name);
        }
    }

    private Task HandlePollingErrorAsync(
        ITelegramBotClient client,
        Exception exception,
        HandleErrorSource source,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var type = exception.GetType();
        while (true)
        {
            if (_lastPollingLogByException.TryGetValue(type, out var previous))
            {
                if (now - previous < PollingLogCooldown)
                    return Task.CompletedTask;
                if (_lastPollingLogByException.TryUpdate(type, now, previous))
                    break;
            }
            else if (_lastPollingLogByException.TryAdd(type, now))
            {
                break;
            }
        }

        logger.LogWarning(
            "Telegram polling encountered {FailureType} from {ErrorSource}; polling remains active.",
            type.Name, source);
        return Task.CompletedTask;
    }
}
