using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Persistence;
using ServerStartupOrchestrator.Core.Runtime;
using ServerStartupOrchestrator.Core.Scheduling;

namespace ServerStartupOrchestrator.Core.Commands;

public sealed record IncomingBotCommand(
    long ChatId,
    long? UserId,
    string RawText,
    DateTimeOffset MessageSentAtUtc);

public sealed record BotCommandResponse(
    bool ShouldReply,
    string ReplyText,
    bool IsError = false);

public interface IBotCommandHandler
{
    ValueTask<BotCommandResponse> HandleAsync(
        IncomingBotCommand command,
        CancellationToken cancellationToken = default);
}

public sealed record BotCommandOptions(
    long AdminChatId,
    IReadOnlySet<long> AllowedUserIds,
    int CommandRateLimitSeconds = 3,
    int MaxCommandAgeSeconds = 60,
    int MaxRebootMarkerMinutes = 120,
    bool DryRun = true,
    bool ActionsEnabled = false);

/// <summary>
/// Telegram-independent command policy and routing. Unauthorized chats/users are silent.
/// All diagnostic values are HTML-encoded before a Worker may send ParseMode.Html.
/// </summary>
public sealed class BotCommandRouter : IBotCommandHandler
{
    private readonly BotCommandOptions _options;
    private readonly IRuntimeStatusProvider _statusProvider;
    private readonly RebootMarkerCoordinator _rebootMarkers;
    private readonly IRecoveryStateStore _stateStore;
    private readonly DateTimeOffset _orchestratorStartedAtUtc;
    private readonly TimeProvider _timeProvider;
    private readonly MaintenanceManager? _maintenanceManager;
    private readonly ConcurrentDictionary<long, DateTimeOffset> _lastCommandByChat = new();

    public BotCommandRouter(
        BotCommandOptions options,
        IRuntimeStatusProvider statusProvider,
        RebootMarkerCoordinator rebootMarkers,
        IRecoveryStateStore stateStore,
        DateTimeOffset orchestratorStartedAtUtc,
        TimeProvider? timeProvider = null,
        MaintenanceManager? maintenanceManager = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _statusProvider = statusProvider ?? throw new ArgumentNullException(nameof(statusProvider));
        _rebootMarkers = rebootMarkers ?? throw new ArgumentNullException(nameof(rebootMarkers));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        if (orchestratorStartedAtUtc.Offset != TimeSpan.Zero)
            throw new ArgumentException("Orchestrator start time must be UTC.", nameof(orchestratorStartedAtUtc));
        if (_options.CommandRateLimitSeconds < 1 || _options.MaxCommandAgeSeconds < 1 ||
            _options.MaxRebootMarkerMinutes < 1)
            throw new ArgumentOutOfRangeException(nameof(options));
        _orchestratorStartedAtUtc = orchestratorStartedAtUtc;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maintenanceManager = maintenanceManager;
    }

    public async ValueTask<BotCommandResponse> HandleAsync(
        IncomingBotCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.ChatId != _options.AdminChatId ||
            _options.AllowedUserIds.Count > 0 &&
            (command.UserId is null || !_options.AllowedUserIds.Contains(command.UserId.Value)))
            return Ignore();

        var rawText = command.RawText?.Trim() ?? string.Empty;
        if (rawText.Length == 0 || rawText[0] != '/')
            return Ignore();

        var now = _timeProvider.GetUtcNow().ToUniversalTime();
        var messageTime = command.MessageSentAtUtc.ToUniversalTime();
        if (messageTime < _orchestratorStartedAtUtc.AddSeconds(-_options.MaxCommandAgeSeconds) ||
            messageTime > now.AddMinutes(1))
        {
            return Error("Команда отклонена: сообщение устарело или содержит недостоверное время.");
        }

        if (!TryAcquireRateLimit(command.ChatId, now))
            return Ignore();

        var separator = rawText.IndexOfAny([' ', '\t', '\r', '\n']);
        var token = separator < 0 ? rawText : rawText[..separator];
        var arguments = separator < 0 ? string.Empty : rawText[(separator + 1)..].Trim();
        var at = token.IndexOf('@');
        if (at >= 0) token = token[..at];
        var name = token.ToLowerInvariant().Replace('_', '-');

        return name switch
        {
            "/status" when arguments.Length == 0 => Status(),
            "/status" => Error("Использование: /status"),
            "/help" when arguments.Length == 0 => Help(),
            "/help" => Error("Использование: /help"),
            "/incident" => await IncidentAsync(arguments, cancellationToken).ConfigureAwait(false),
            "/plan-reboot" => await PlanRebootAsync(arguments, cancellationToken).ConfigureAwait(false),
            "/cancel-reboot" when arguments.Length == 0 =>
                FromOperation(await _rebootMarkers.CancelAsync(cancellationToken).ConfigureAwait(false)),
            "/cancel-reboot" => Error("Использование: /cancel-reboot"),
            "/maintenance" => await MaintenanceAsync(arguments, cancellationToken).ConfigureAwait(false),
            _ => Error("Неизвестная команда. Используйте /help.")
        };
    }

    private BotCommandResponse Status()
    {
        var snapshot = _statusProvider.GetCurrentSnapshot();
        if (snapshot is null)
            return Reply("Оркестратор запускается, первый такт наблюдения ещё не завершён.");

        var load = snapshot.CurrentLoad.IsKnown
            ? $"CPU {snapshot.CurrentLoad.CpuUtilityPercent!.Value.ToString("0.0", CultureInfo.InvariantCulture)}%, " +
              $"очередь диска {snapshot.CurrentLoad.DiskQueueLength!.Value.ToString("0.00", CultureInfo.InvariantCulture)}"
            : "Unknown";

        var gate = snapshot.GateState.CanExecuteScmCommands ? "OPEN" : "CLOSED";
        var lines = new List<string>
        {
            "<b>Статус оркестратора</b>",
            $"Такт: {snapshot.TickNumber}",
            $"Обновлён UTC: {Encode(snapshot.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture))}",
            $"Обновлён LOCAL: {Encode(FormatLocal(snapshot.UpdatedAtUtc))}",
            $"Запущен UTC: {Encode(snapshot.StartedAtUtc.ToString("O", CultureInfo.InvariantCulture))}",
            $"Запущен LOCAL: {Encode(FormatLocal(snapshot.StartedAtUtc))}",
            $"Нагрузка: {Encode(load)}",
            $"SCM gate: {gate}; перезапуск ОС: {Encode(snapshot.GateState.RestartKind.ToString())}",
            $"Причина gate: {Encode(snapshot.GateState.SummaryReason)}",
            $"Не разрешены: {Encode(string.Join(", ", snapshot.GateState.UnresolvedComponentIds))}",
            $"Режим: DryRun={snapshot.DryRun}; ActionsEnabled={snapshot.ActionsEnabled}",
            $"BootBaseline: {Encode(snapshot.BootBaseline?.LastKnownBootId ?? "Unknown")}",
            $"Маркер перезагрузки: {(snapshot.ActiveRebootMarker is null ? "нет" : $"до {snapshot.ActiveRebootMarker.ExpiresAtUtc:O}; причина: {Encode(snapshot.ActiveRebootMarker.Reason)}")}",
            "<b>Компоненты</b>"
        };

        foreach (var component in snapshot.Components)
        {
            var incident = component.ActiveIncidentId is null
                ? "нет"
                : $"инцидент {component.ActiveIncidentId}; попытки {component.AttemptCount}/{component.MaxAttempts}";
            lines.Add(
                $"• <b>{Encode(component.Id)}</b> [{Encode(component.ActionPolicy.ToString())}] " +
                $"Service={Encode(component.ServiceStatus.ToString())}, " +
                $"Ready={Encode(component.ReadinessStatus.ToString())}, " +
                $"State={Encode(component.OrchestrationState.ToString())}, " +
                $"{Encode(incident)} — {Encode(component.DiagnosticReason)}");
        }

        return Reply(string.Join("\n", lines));
    }

    private async ValueTask<BotCommandResponse> IncidentAsync(
        string argument,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(argument) || argument.Contains(' '))
            return Error("Использование: /incident <IncidentId или ComponentId>");

        var loaded = await _stateStore.LoadStateAsync(cancellationToken).ConfigureAwait(false);
        if (loaded.Status != StateLoadStatus.Found || loaded.Snapshot is null)
            return Error("Не удалось прочитать состояние инцидентов: " + Encode(loaded.ErrorDiagnostic ?? loaded.Status.ToString()));

        var state = loaded.Snapshot;
        KeyValuePair<string, RecoveryIncidentState>? match = null;
        if (Guid.TryParse(argument, out var incidentId))
        {
            match = state.Incidents.FirstOrDefault(pair => pair.Value.IncidentId == incidentId);
            if (match.Value.Value is null) match = null;
        }
        else if (state.Incidents.TryGetValue(argument, out var byComponent))
        {
            match = new KeyValuePair<string, RecoveryIncidentState>(argument, byComponent);
        }

        if (match is null)
            return Reply("Инцидент не найден в сохранённом состоянии.");

        var (componentId, incident) = match.Value;
        var pending = state.PendingActions.TryGetValue(componentId, out var action)
            ? action.Phase.ToString()
            : "нет";
        var outcome = incident.LastActionResolution?.ToString() ?? "нет данных";
        var active = incident.IsOpen ? "открыт" : "закрыт";
        var runtimeComponent = _statusProvider.GetCurrentSnapshot()?.Components.FirstOrDefault(
            item => string.Equals(item.Id, componentId, StringComparison.OrdinalIgnoreCase));
        var diagnostic = runtimeComponent?.DiagnosticReason ?? "Нет свежей диагностики рантайма.";
        var lastAttempt = incident.LastAttemptUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "нет";
        var text = string.Join("\n",
            "<b>Карточка инцидента</b>",
            $"Компонент: {Encode(componentId)}",
            $"IncidentId: {Encode(incident.IncidentId.ToString())}",
            $"Состояние: {active}; Critical={incident.IsCritical}",
            $"Начало UTC: {Encode(incident.StartedAtUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "неизвестно")}",
            $"Generation: {state.Generation}",
            $"Попыток Issued: {incident.AttemptsIssued}",
            $"Последняя попытка UTC: {Encode(lastAttempt)}",
            $"Последний исход сверки: {Encode(outcome)}",
            $"Pending action: {Encode(pending)}",
            $"Причина блокировки/задержки: {Encode(diagnostic)}");
        return Reply(text);
    }

    private async ValueTask<BotCommandResponse> PlanRebootAsync(
        string arguments,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(arguments))
            return Error("Использование: /plan-reboot <минуты> [причина]");

        var separator = arguments.IndexOfAny([' ', '\t', '\r', '\n']);
        var minutesText = separator < 0 ? arguments : arguments[..separator];
        var reason = separator < 0 ? null : arguments[(separator + 1)..].Trim();
        if (!int.TryParse(minutesText, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
            return Error("Количество минут должно быть целым положительным числом.");

        return FromOperation(await _rebootMarkers.ScheduleAsync(minutes, reason, cancellationToken).ConfigureAwait(false));
    }

    private async ValueTask<BotCommandResponse> MaintenanceAsync(
        string arguments,
        CancellationToken cancellationToken)
    {
        if (_maintenanceManager is null)
            return Error("Управление обслуживанием не инициализировано.");

        if (string.IsNullOrWhiteSpace(arguments) ||
            arguments.Equals("list", StringComparison.OrdinalIgnoreCase))
            return MaintenanceStatus();

        var parts = arguments.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3 && parts[0].Equals("on", StringComparison.OrdinalIgnoreCase))
        {
            if (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
                return Error("Продолжительность должна быть целым числом минут.");
            var ids = ResolveMaintenanceTarget(parts[1]);
            if (ids.Count == 0)
                return Error("Неизвестный компонент. Используйте /maintenance list.");
            return FromMaintenance(await _maintenanceManager.EnableAsync(ids, minutes, cancellationToken)
                .ConfigureAwait(false));
        }

        if (parts.Length == 2 && parts[0].Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            var ids = ResolveMaintenanceTarget(parts[1]);
            if (ids.Count == 0)
                return Error("Неизвестный компонент. Используйте /maintenance list.");
            return FromMaintenance(await _maintenanceManager.DisableAsync(ids, cancellationToken)
                .ConfigureAwait(false));
        }

        return Error(string.Join("\n",
            "Использование:",
            "/maintenance",
            "/maintenance list",
            "/maintenance on all &lt;минуты&gt;",
            "/maintenance off all",
            "/maintenance on &lt;компонент&gt; &lt;минуты&gt;",
            "/maintenance off &lt;компонент&gt;"));
    }

    private IReadOnlyList<string> ResolveMaintenanceTarget(string target)
    {
        var all = _maintenanceManager!.GetAllComponentIds();
        return target.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? all
            : all.Where(id => id.Equals(target, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private BotCommandResponse MaintenanceStatus()
    {
        var manager = _maintenanceManager!;
        var active = manager.GetActiveEntries().ToDictionary(
            entry => entry.ComponentId, StringComparer.OrdinalIgnoreCase);
        var lines = new List<string> { "<b>Режим обслуживания</b>" };
        foreach (var id in manager.GetAllComponentIds())
        {
            if (active.TryGetValue(id, out var entry))
                lines.Add($"• <b>{Encode(id)}</b> — включён до {Encode(entry.ExpiresAtUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture))}");
            else
                lines.Add($"• <b>{Encode(id)}</b> — выключен");
        }
        return Reply(string.Join("\n", lines));
    }

    private static BotCommandResponse FromMaintenance(MaintenanceOperationResult result) =>
        result.Succeeded ? Reply(Encode(result.Message)) : Error(Encode(result.Message));

    private BotCommandResponse Help() => Reply(string.Join("\n",
        "<b>Команды администратора</b>",
        "/maintenance [list|on &lt;компонент|all&gt; &lt;минуты&gt;|off &lt;компонент|all&gt;] — обслуживание",
        "/status — сводка последнего такта",
        "/incident &lt;id&gt; — карточка инцидента",
        "/plan-reboot &lt;минуты&gt; [причина] (меню: /plan_reboot) — зарегистрировать маркер",
        "/cancel-reboot (меню: /cancel_reboot) — отменить маркер перезагрузки",
        "/help — эта справка",
        $"Режим: DryRun={_options.DryRun}; ActionsEnabled={_options.ActionsEnabled}",
        $"Ограничение: 1 команда за {_options.CommandRateLimitSeconds} сек.; возраст сообщения не более {_options.MaxCommandAgeSeconds} сек.",
        $"Максимальный маркер перезагрузки: {_options.MaxRebootMarkerMinutes} мин."));

    private bool TryAcquireRateLimit(long chatId, DateTimeOffset now)
    {
        var interval = TimeSpan.FromSeconds(_options.CommandRateLimitSeconds);
        while (true)
        {
            if (_lastCommandByChat.TryGetValue(chatId, out var previous))
            {
                if (now - previous < interval) return false;
                if (_lastCommandByChat.TryUpdate(chatId, now, previous)) return true;
            }
            else if (_lastCommandByChat.TryAdd(chatId, now))
            {
                return true;
            }
        }
    }

    private static BotCommandResponse FromOperation(RebootMarkerOperationResult result) =>
        result.Succeeded ? Reply(Encode(result.Message)) : Error(Encode(result.Message));

    private string FormatLocal(DateTimeOffset utc) =>
        TimeZoneInfo.ConvertTime(utc, _timeProvider.LocalTimeZone)
            .ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);

    private static string Encode(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);
    private static BotCommandResponse Ignore() => new(false, string.Empty);
    private static BotCommandResponse Reply(string text) => new(true, text);
    private static BotCommandResponse Error(string text) => new(true, text, true);
}
