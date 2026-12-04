using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Persistence;

namespace ServerStartupOrchestrator.Core.Commands;

public sealed record RebootMarkerOperationResult(
    bool Succeeded,
    string Message,
    long? Generation,
    PlannedRebootMarker? Marker);

/// <summary>
/// Commits planned-reboot marker changes through the existing durable snapshot CAS.
/// It never invokes Windows service control or initiates an OS reboot.
/// </summary>
public sealed class RebootMarkerCoordinator(
    IRecoveryStateStore store,
    int maximumMinutes = 120,
    TimeProvider? timeProvider = null)
{
    private readonly IRecoveryStateStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async ValueTask<RebootMarkerOperationResult> ScheduleAsync(
        int minutes,
        string? reason,
        CancellationToken cancellationToken)
    {
        if (minutes < 1 || minutes > maximumMinutes)
            return Failure($"Допустимый интервал плановой перезагрузки: от 1 до {maximumMinutes} минут.");

        var normalizedReason = string.IsNullOrWhiteSpace(reason) ? "Причина не указана" : reason.Trim();
        if (normalizedReason.Length > 256)
            return Failure("Причина не должна превышать 256 символов.");

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var loaded = await _store.LoadStateAsync(cancellationToken).ConfigureAwait(false);
            if (loaded.Status != StateLoadStatus.Found || loaded.Snapshot is null)
                return Failure(LoadFailureMessage(loaded));

            var current = loaded.Snapshot;
            var validation = RecoveryStateSnapshotValidator.Validate(current);
            if (!validation.IsValid)
                return Failure("Состояние восстановления не прошло проверку целостности; изменение отклонено.");

            var baseline = current.BootBaseline;
            if (baseline is null ||
                string.IsNullOrWhiteSpace(baseline.LastKnownBootId) ||
                current.LastBootSession is null ||
                current.LastBootSession.RestartKind == RestartKind.Indeterminate)
                return Failure("BootBaseline отсутствует или результат классификации загрузки недостоверен (Indeterminate). Маркер плановой перезагрузки не создан.");

            var now = _timeProvider.GetUtcNow().ToUniversalTime();
            if (now < current.SavedAtUtc) now = current.SavedAtUtc;
            if (now < baseline.RecordedAtUtc) now = baseline.RecordedAtUtc;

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
                return Failure("Новый маркер не прошёл проверку целостности: " + string.Join(" ", nextValidation.Errors));

            try
            {
                await _store.SaveAsync(next, current.Generation, cancellationToken).ConfigureAwait(false);
                return new RebootMarkerOperationResult(
                    true,
                    $"Плановая перезагрузка зарегистрирована на {minutes} мин. Причина: {normalizedReason}.",
                    next.Generation,
                    marker);
            }
            catch (RecoveryStateConcurrencyException) when (attempt == 0)
            {
                // Re-read and rebuild against the winning generation; never replay a stale snapshot.
            }
            catch (RecoveryStateConcurrencyException exception)
            {
                return Failure("Состояние одновременно изменилось другим процессом. Повторите команду. " + exception.Message);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return Failure("Не удалось атомарно сохранить маркер: " + exception.Message);
            }
        }

        return Failure("Не удалось согласовать поколение состояния.");
    }

    public async ValueTask<RebootMarkerOperationResult> CancelAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var loaded = await _store.LoadStateAsync(cancellationToken).ConfigureAwait(false);
            if (loaded.Status != StateLoadStatus.Found || loaded.Snapshot is null)
                return Failure(LoadFailureMessage(loaded));

            var current = loaded.Snapshot;
            var validation = RecoveryStateSnapshotValidator.Validate(current);
            if (!validation.IsValid)
                return Failure("Состояние восстановления не прошло проверку целостности; изменение отклонено.");

            if (current.ActiveRebootMarker is null)
                return new RebootMarkerOperationResult(
                    true, "Активный маркер плановой перезагрузки отсутствует.", current.Generation, null);

            var now = _timeProvider.GetUtcNow().ToUniversalTime();
            if (now < current.SavedAtUtc) now = current.SavedAtUtc;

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
                    true, "Маркер плановой перезагрузки отменён.", next.Generation, null);
            }
            catch (RecoveryStateConcurrencyException) when (attempt == 0)
            {
                // Re-read and retry once against the latest generation.
            }
            catch (RecoveryStateConcurrencyException exception)
            {
                return Failure("Состояние одновременно изменилось другим процессом. Повторите команду. " + exception.Message);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return Failure("Не удалось атомарно отменить маркер: " + exception.Message);
            }
        }

        return Failure("Не удалось согласовать поколение состояния.");
    }

    private static string LoadFailureMessage(StateLoadResult loaded) => loaded.Status switch
    {
        StateLoadStatus.NotFound => "Хранилище состояния ещё не инициализировано. Изменение отклонено.",
        StateLoadStatus.Corrupted => "Хранилище состояния повреждено. Изменение отклонено.",
        StateLoadStatus.StorageError => "Хранилище состояния недоступно. Изменение отклонено.",
        _ => "Не удалось прочитать актуальное состояние восстановления."
    };

    private static RebootMarkerOperationResult Failure(string message) =>
        new(false, message, null, null);
}
