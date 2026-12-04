using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using ServerStartupOrchestrator.Core.Configuration;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Persistence;
using ServerStartupOrchestrator.Core.Runtime;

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
        CancellationToken cancellationToken);
}

public sealed record BotCommandRouterOptions(
    long AdminChatId,
    IReadOnlySet<long> AllowedUserIds,
    int CommandRateLimitSeconds = 3,
    int MaxCommandAgeSeconds = 60,
    int MaxRebootMarkerMinutes = 120);

public sealed record RebootMarkerOperationResult(
    bool Succeeded,
    string Message,
    RecoveryStateSnapshot? Snapshot);

/// <summary>
/// The only command-facing writer for the one-time reboot marker. It uses the
/// same IRecoveryStateStore CAS generation as the watchdog and never writes a
/// missing, corrupt, or otherwise unvalidated state file.
/// </summary>
public sealed class RebootMarkerCoordinator(
    IRecoveryStateStore store,
    Func<DateTimeOffset>? utcNow = null)
{
    private readonly IRecoveryStateStore _store =
        store ?? throw new ArgumentNullException(nameof(store));
    private readonly Func<DateTimeOffset> _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);

    public async ValueTask<RebootMarkerOperationResult> ScheduleAsync(
        int minutes,
        int maximumMinutes,
        string? reason,
        CancellationToken cancellationToken)
    {
        if (minutes < 1 || minutes > maximumMinutes)
            return Failure($"Укажите срок от 1 до {maximumMinutes} минут.");
        if (maximumMinutes < 1 || maximumMinutes > 1440)
            throw new ArgumentOutOfRangeException(nameof(maximumMinutes));

        var normalizedReason = string.IsNullOrWhiteSpace(reason)
            ? "Причина не указана"
            : reason.Trim();
        if (normalizedReason.Length > 300 || normalizedReason.Any(char.IsControl))
            return Failure("Причина должна содержать не более 300 символов без управляющих символов.");

        for (var attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var loaded = await _store.LoadStateAsync(cancellationToken).ConfigureAwait(false);
            if (loaded.Status != StateLoadStatus.Found || loaded.Snapshot is null)
                return Failure(LoadFailureMessage(loaded));

            var current = loaded.Snapshot;
            var validation = RecoveryStateSnapshotValidator.Validate(current);
            if (!validation.IsValid)
                return Failure("Хранилище состояния не прошло проверку целостности; маркер не создан.");

            var baseline = current.BootBaseline;
            if (baseline is null || string.IsNullOrWhiteSpace(baseline.LastKnownBootId) ||
                current.LastBootSession?.RestartKind == RestartKind.Indeterminate)
                return Failure("Нельзя создать маркер: базовая сессия загрузки ОС недостоверна.");

            var now = _utcNow().ToUniversalTime();
            if (now < current.SavedAtUtc || now < baseline.RecordedAtUtc)
                return Failure("Часы системы отстают от времени сохранённого состояния; маркер не создан.");

            var marker = new PlannedRebootMarker(
                Guid.NewGuid(),
                baseline.LastKnownBootId,
                now,
                now.AddMinutes(minutes),
                normalizedReason);
            var next = new RecoveryStateSnapshot(
                RecoveryStateSnapshot.CurrentSchemaVersion,
                checked(current.Generation + 1),
                now,
                current.Incidents,
                current.PendingActions,
                baseline,
                marker,
                current.LastBootSession);

            var nextValidation = RecoveryStateSnapshotValidator.Validate(next);
            if (!nextValidation.IsValid)
                return Failure("Новый маркер не прошёл проверку целостности; состояние не изменено.");

            try
            {
                await _store.SaveAsync(next, current.Generation, cancellationToken).ConfigureAwait(false);
                return new RebootMarkerOperationResult(
                    true,
                    $"Плановая перезагрузка отмечена на {minutes} мин. Маркер действует до {marker.ExpiresAtUtc:O}. Поколение: {next.Generation}.",
                    next);
            }
            catch (RecoveryStateConcurrencyException) when (attempt < 2)
            {
                // Re-read and rebuild against the winning generation. Never replay
                // a stale snapshot or reuse the old expected generation.
            }
            catch (RecoveryStateConcurrencyException)
            {
                return Failure("Состояние одновременно изменилось в другом процессе. Повторите команду.");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Failure("Не удалось надёжно записать маркер: " + exception.Message);
            }
        }

        return Failure("Не удалось согласовать поколение состояния.");
    }

    public async ValueTask<RebootMarkerOperationResult> CancelAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var loaded = await _store.LoadStateAsync(cancellationToken).ConfigureAwait(false);
            if (loaded.Status != StateLoadStatus.Found || loaded.Snapshot is null)
                return Failure(LoadFailureMessage(loaded));

            var current = loaded.Snapshot;
            var validation = RecoveryStateSnapshotValidator.Validate(current);
            if (!validation.IsValid)
                return Failure("Хранилище состояния не прошло проверку целостности; состояние не изменено.");
            if (current.ActiveRebootMarker is null)
                return new RebootMarkerOperationResult(
                    true, "Активный маркер плановой перезагрузки отсутствует.", current);

            var now = _utcNow().ToUniversalTime();
            if (now < current.SavedAtUtc)
                return Failure("Часы системы отстают от времени сохранённого состояния; маркер не отменён.");

            var next = new RecoveryStateSnapshot(
                RecoveryStateSnapshot.CurrentSchemaVersion,
                checked(current.Generation + 1),
                now,
                current.Incidents,
                current.PendingActions,
                current.BootBaseline,
                activeRebootMarker: null,
                current.LastBootSession);
            try
            {
                await _store.SaveAsync(next, current.Generation, cancellationToken).ConfigureAwait(false);
                return new RebootMarkerOperationResult(
                    true, $"Маркер плановой перезагрузки отменён. Поколение: {next.Generation}.", next);
            }
            catch (RecoveryStateConcurrencyException) when (attempt < 2)
            {
                // Re-read before retry.
            }
            catch (RecoveryStateConcurrencyException)
            {
                return Failure("Состояние одновременно изменилось в другом процессе. Повторите команду.");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Failure("Не удалось отменить маркер: " + exception.Message);
            }
        }

        return Failure("Не удалось согласовать поколение состояния.");
    }

    private static string LoadFailureMessage(StateLoadResult loaded) => loaded.Status switch
    {
        StateLoadStatus.NotFound => "Хранилище состояния ещё не инициализировано; команда отклонена.",
        StateLoadStatus.Corrupted => "Хранилище состояния повреждено; команда отклонена.",
        StateLoadStatus.StorageError => "Хранилище состояния недоступно; команда отклонена.",
        _ => "Не удалось прочитать актуальное состояние."
    };

    private static RebootMarkerOperationResult Failure(string message) =>
        new(false, message, null);
}

public sealed class BotCommandRouter(
    BotCommandRouterOptions options,
    IRuntimeStatusProvider statusProvider,
    IRecoveryStateStore stateStore,
    RebootMarkerCoordinator rebootMarkers,
    DateTimeOffset orchestratorStartedAtUtc,
    Func<DateTimeOffset>? utcNow = null) : IBotCommandHandler
{
    private readonly BotCommandRouterOptions _options = ValidateOptions(options);
    private readonly IRuntimeStatusProvider _statusProvider =
        statusProvider ?? throw new ArgumentNullException(nameof(statusProvider));
    private readonly IRecoveryStateStore _stateStore =
        stateStore ?? throw new ArgumentNullException(nameof(stateStore));
    private readonly RebootMarkerCoordinator _rebootMarkers =
        rebootMarkers ?? throw new ArgumentNullException(nameof(rebootMarkers));
    private readonly DateTimeOffset _startedAtUtc = RequireUtc(orchestratorStartedAtUtc);
    private readonly Func<DateTimeOffset> _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<long, DateTimeOffset> _lastAcceptedByChat = new();

    public async ValueTask<BotCommandResponse> HandleAsync(
        IncomingBotCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.ChatId != _options.AdminChatId)
            return Ignore();
        if (_options.AllowedUserIds.Count > 0 &&
            (command.UserId is null || !_options.AllowedUserIds.Contains(command.UserId.Value)))
            return Ignore();

        var tokens = (command.RawText ?? string.Empty)
            .Trim()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0 || !tokens[0].StartsWith('/'))
            return Ignore();

        if (command.MessageSentAtUtc.Offset != TimeSpan.Zero ||
            command.MessageSentAtUtc < _startedAtUtc.AddSeconds(-_options.MaxCommandAgeSeconds) ||
            command.MessageSentAtUtc > _utcNow().ToUniversalTime().AddMinutes(1))
            return Reply("Команда отклонена: сообщение устарело или имеет недостоверное время.", true);

        if (!TryAcquireRateLimit(command.ChatId))
            return Reply("Слишком часто. Повторите команду через несколько секунд.", true);

        var commandName = tokens[0].Split('@', 2)[0].ToLowerInvariant();
        switch (commandName)
        {
            case "/status":
                return Reply(FormatStatus(_statusProvider.GetCurrentSnapshot()));
            case "/help":
                return Reply(FormatHelp());
            case "/incident":
                return await HandleIncidentAsync(tokens, cancellationToken).ConfigureAwait(false);
            case "/plan-reboot":
                return await HandlePlanRebootAsync(tokens, cancellationToken).ConfigureAwait(false);
            case "/cancel-reboot":
                if (tokens.Length != 1)
                    return Reply("Синтаксис: /cancel-reboot", true);
                var cancelled = await _rebootMarkers.CancelAsync(cancellationToken).ConfigureAwait(false);
                return Reply(WebUtility.HtmlEncode(cancelled.Message), !cancelled.Succeeded);
            default:
                return Reply("Неизвестная команда. Используйте /help.");
        }
    }

    private async ValueTask<BotCommandResponse> HandlePlanRebootAsync(
        string[] tokens, CancellationToken cancellationToken)
    {
        if (tokens.Length < 2 || !int.TryParse(tokens[1], NumberStyles.None,
                CultureInfo.InvariantCulture, out var minutes))
            return Reply("Синтаксис: /plan-reboot &lt;минуты&gt; [причина]", true);

        var reason = tokens.Length > 2 ? string.Join(' ', tokens.Skip(2)) : null;
        var result = await _rebootMarkers.ScheduleAsync(
            minutes, _options.MaxRebootMarkerMinutes, reason, cancellationToken).ConfigureAwait(false);
        return Reply(WebUtility.HtmlEncode(result.Message), !result.Succeeded);
    }

    private async ValueTask<BotCommandResponse> HandleIncidentAsync(
        string[] tokens, CancellationToken cancellationToken)
    {
        if (tokens.Length != 2)
            return Reply("Синтаксис: /incident &lt;ComponentId или IncidentId&gt;", true);

        var loaded = await _stateStore.LoadStateAsync(cancellationToken).ConfigureAwait(false);
        if (loaded.Status != StateLoadStatus.Found || loaded.Snapshot is null)
            return Reply("Состояние инцидентов сейчас недоступно.", true);

        var snapshot = loaded.Snapshot;
        if (!RecoveryStateSnapshotValidator.Validate(snapshot).IsValid)
            return Reply("Состояние инцидентов не прошло проверку целостности.", true);

        var entry = snapshot.Incidents.FirstOrDefault(pair =>
            pair.Key.Equals(tokens[1], StringComparison.OrdinalIgnoreCase) ||
            pair.Value.IncidentId.ToString("D").Equals(tokens[1], StringComparison.OrdinalIgnoreCase));
        if (entry.Value is null || !entry.Value.IsOpen)
            return Reply("Активный инцидент не найден.");

        snapshot.PendingActions.TryGetValue(entry.Key, out var pending);
        var incident = entry.Value;
        var currentComponent = _statusProvider.GetCurrentSnapshot()?.Components.FirstOrDefault(item =>
            item.ComponentId.Equals(entry.Key, StringComparison.OrdinalIgnoreCase));
        var diagnostic = string.IsNullOrWhiteSpace(currentComponent?.DiagnosticReason)
            ? "нет актуальной диагностики"
            : WebUtility.HtmlEncode(currentComponent.DiagnosticReason);
        var text = $"<b>Инцидент {WebUtility.HtmlEncode(entry.Key)}</b>\\n" +
            $"ID: <code>{incident.IncidentId:D}</code>\\n" +
            $"Начало UTC: {incident.StartedAtUtc:O}\\n" +
            $"Generation: {snapshot.Generation}\\n" +
            $"Issued: {incident.AttemptsIssued}\\n" +
            $"Critical: {incident.IsCritical}\\n" +
            $"Действие: {WebUtility.HtmlEncode(pending?.Phase.ToString() ?? "нет")}\\n" +
            $"Последний исход: {WebUtility.HtmlEncode(incident.LastActionResolution?.ToString() ?? "нет")}\\n" +
            $"Диагностика: {diagnostic}";
        return Reply(text);
    }

    private string FormatHelp()
    {
        var snapshot = _statusProvider.GetCurrentSnapshot();
        var dryRun = snapshot is null ? "unknown" : snapshot.DryRun.ToString().ToLowerInvariant();
        var actionsEnabled = snapshot is null ? "unknown" : snapshot.ActionsEnabled.ToString().ToLowerInvariant();
        return "<b>Команды оркестратора</b>\n" +
            "/status — состояние последнего такта\n" +
            "/incident &lt;ComponentId или IncidentId&gt; — активный инцидент\n" +
            "/plan-reboot &lt;минуты&gt; [причина] — отметить плановую перезагрузку\n" +
            "/cancel-reboot — отменить маркер перезагрузки\n" +
            "/help — эта справка\n\n" +
            $"DryRun: <b>{dryRun}</b>\n" +
            $"ActionsEnabled: <b>{actionsEnabled}</b>\n" +
            $"Лимит: {_options.CommandRateLimitSeconds} сек.; срок маркера: до {_options.MaxRebootMarkerMinutes} мин.";
    }

    private static string FormatStatus(RuntimeStatusSnapshot? snapshot)
    {
        if (snapshot is null)
            return "Оркестратор запускается, первый такт наблюдения ещё не завершён.";

        var currentLoad = snapshot.CurrentLoad;
        var load = currentLoad is { IsKnown: true }
            ? $"CPU {currentLoad.CpuUtilityPercent!.Value.ToString("0.0", CultureInfo.InvariantCulture)}%, " +
              $"очередь диска {currentLoad.DiskQueueLength!.Value.ToString("0.00", CultureInfo.InvariantCulture)}"
            : "CPU Unknown, очередь диска Unknown";
        var gate = snapshot.GateState.CanExecuteScmCommands ? "OPEN" : "CLOSED";
        var lines = new List<string>
        {
            $"<b>Статус оркестратора</b>",
            $"Такт: {snapshot.TickNumber}; UTC: {snapshot.UpdatedAtUtc:O}",
            $"Загрузка: {load}",
            $"Загрузка ОС: {WebUtility.HtmlEncode(snapshot.GateState.RestartKind.ToString())}",
            $"SCM-gate: <b>{gate}</b> — {WebUtility.HtmlEncode(snapshot.GateState.SummaryReason)}",
            $"DryRun: {snapshot.DryRun}; ActionsEnabled: {snapshot.ActionsEnabled}"
        };

        foreach (var component in snapshot.Components)
        {
            lines.Add($"\n<b>{WebUtility.HtmlEncode(component.ComponentId)}</b> " +
                $"[{WebUtility.HtmlEncode(component.ManagementPolicy.ToString())}] " +
                $"SCM: {WebUtility.HtmlEncode(component.ServiceStatus.ToString())}; " +
                $"Ready: {WebUtility.HtmlEncode(component.ReadinessStatus.ToString())}; " +
                $"State: {WebUtility.HtmlEncode(component.OrchestrationState.ToString())}; " +
                $"Issued: {component.AttemptCount}/{component.MaxAttempts}" +
                (component.ActiveIncidentId is { } id ? $"; Incident: <code>{id:D}</code>" : string.Empty) +
                (string.IsNullOrWhiteSpace(component.DiagnosticReason) ? string.Empty :
                    $"\n{WebUtility.HtmlEncode(component.DiagnosticReason)}"));
        }

        if (snapshot.ActiveRebootMarker is { } marker)
            lines.Add($"\nПлановая перезагрузка: до {marker.ExpiresAtUtc:O}; причина: {WebUtility.HtmlEncode(marker.Reason)}");
        var output = new System.Text.StringBuilder();
        foreach (var line in lines)
        {
            if (output.Length + line.Length + 1 > 3800)
            {
                output.Append("\n...");
                break;
            }
            if (output.Length > 0)
                output.Append('\n');
            output.Append(line);
        }
        return output.ToString();
    }

    private bool TryAcquireRateLimit(long chatId)
    {
        var now = _utcNow().ToUniversalTime();
        while (true)
        {
            if (!_lastAcceptedByChat.TryGetValue(chatId, out var previous))
            {
                if (_lastAcceptedByChat.TryAdd(chatId, now))
                    return true;
                continue;
            }

            if (now < previous || now - previous < TimeSpan.FromSeconds(_options.CommandRateLimitSeconds))
                return false;
            if (_lastAcceptedByChat.TryUpdate(chatId, now, previous))
                return true;
        }
    }

    private static BotCommandRouterOptions ValidateOptions(BotCommandRouterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.AdminChatId == 0)
            throw new ArgumentOutOfRangeException(nameof(options.AdminChatId));
        if (options.CommandRateLimitSeconds is < 1 or > 3600)
            throw new ArgumentOutOfRangeException(nameof(options.CommandRateLimitSeconds));
        if (options.MaxCommandAgeSeconds is < 1 or > 3600)
            throw new ArgumentOutOfRangeException(nameof(options.MaxCommandAgeSeconds));
        if (options.MaxRebootMarkerMinutes is < 1 or > 1440)
            throw new ArgumentOutOfRangeException(nameof(options.MaxRebootMarkerMinutes));
        ArgumentNullException.ThrowIfNull(options.AllowedUserIds);
        return options with { AllowedUserIds = options.AllowedUserIds.ToFrozenSet() };
    }

    private static DateTimeOffset RequireUtc(DateTimeOffset value) =>
        value.Offset == TimeSpan.Zero ? value :
            throw new ArgumentException("Orchestrator start timestamp must be UTC.");

    private static BotCommandResponse Ignore() => new(false, string.Empty);
    private static BotCommandResponse Reply(string text, bool isError = false) => new(true, text, isError);
}
