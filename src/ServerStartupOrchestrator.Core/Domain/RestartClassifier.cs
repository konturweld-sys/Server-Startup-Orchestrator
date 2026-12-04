namespace ServerStartupOrchestrator.Core.Domain;

public enum RestartKind
{
    InitialBaselineEstablished,
    BaselineEstablishedAfterMigration,
    OrchestratorRestartOnly,
    PlannedWindowsReboot,
    UnexpectedWindowsReboot,
    Indeterminate
}

public sealed record PlannedRebootMarker(
    Guid MarkerId,
    string ExpectedPreviousBootId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string Reason);

public sealed record SystemBootSnapshot(
    bool IsReliable,
    string? CurrentBootId,
    DateTimeOffset? CurrentBootTimeUtc,
    DateTimeOffset CurrentUtcNow);

public sealed record OsBootSessionState(
    RestartKind RestartKind,
    DateTimeOffset RecordedAtUtc,
    string DiagnosticReason);

public sealed record BootBaselineState(
    string LastKnownBootId,
    DateTimeOffset LastKnownBootTimeUtc,
    DateTimeOffset RecordedAtUtc,
    long Generation);

public sealed record RestartClassificationResult(
    RestartKind Kind,
    string DiagnosticReason,
    bool ShouldConsumeMarker,
    bool AllowAutomaticRecoveryActions);

public sealed class RestartClassifier
{
    private static readonly TimeSpan BootTimeDriftTolerance = TimeSpan.FromSeconds(5);

    public RestartClassificationResult Classify(
        SystemBootSnapshot current,
        BootBaselineState? previousBaseline,
        PlannedRebootMarker? marker)
    {
        ArgumentNullException.ThrowIfNull(current);

        if (!current.IsReliable ||
            string.IsNullOrWhiteSpace(current.CurrentBootId) ||
            current.CurrentBootTimeUtc is null ||
            !IsUtc(current.CurrentUtcNow) ||
            !IsUtc(current.CurrentBootTimeUtc.Value) ||
            current.CurrentBootTimeUtc.Value > current.CurrentUtcNow ||
            previousBaseline is not null && string.IsNullOrWhiteSpace(previousBaseline.LastKnownBootId) ||
            previousBaseline is not null && (!IsUtc(previousBaseline.LastKnownBootTimeUtc) ||
            !IsUtc(previousBaseline.RecordedAtUtc) ||
            previousBaseline.Generation < 0 ||
            previousBaseline.LastKnownBootTimeUtc > previousBaseline.RecordedAtUtc ||
            previousBaseline.RecordedAtUtc > current.CurrentUtcNow))
        {
            return Indeterminate(
                "Отсутствуют достоверные или согласованные сведения о текущей либо предыдущей загрузке ОС.");
        }

        if (previousBaseline is null)\n            return new RestartClassificationResult(RestartKind.InitialBaselineEstablished,\n                "Первичная загрузочная база достоверно установлена.", false, false);\n\n        var sameBootId = string.Equals(
            current.CurrentBootId.Trim(),
            previousBaseline.LastKnownBootId.Trim(),
            StringComparison.OrdinalIgnoreCase);

        var bootTimeDrift = (current.CurrentBootTimeUtc.Value -
            previousBaseline.LastKnownBootTimeUtc).Duration();

        if (sameBootId && bootTimeDrift <= BootTimeDriftTolerance)
        {
            return new RestartClassificationResult(
                RestartKind.OrchestratorRestartOnly,
                "Идентификатор и время загрузки ОС не изменились. Перезапущена только служба оркестратора.",
                ShouldConsumeMarker: false,
                AllowAutomaticRecoveryActions: true);
        }

        var markerIsValid =
            marker is not null &&
            marker.MarkerId != Guid.Empty &&
            !string.IsNullOrWhiteSpace(marker.ExpectedPreviousBootId) &&
            string.Equals(
                marker.ExpectedPreviousBootId.Trim(),
                previousBaseline.LastKnownBootId.Trim(),
                StringComparison.OrdinalIgnoreCase) &&
            IsUtc(marker.CreatedAtUtc) &&
            IsUtc(marker.ExpiresAtUtc) &&
            marker.CreatedAtUtc >= previousBaseline.RecordedAtUtc &&\n            current.CurrentUtcNow >= marker.CreatedAtUtc &&
            marker.ExpiresAtUtc > marker.CreatedAtUtc &&
            current.CurrentUtcNow <= marker.ExpiresAtUtc;

        if (markerIsValid)
        {
            var reason = string.IsNullOrWhiteSpace(marker!.Reason)
                ? "причина не указана"
                : marker.Reason.Trim();

            return new RestartClassificationResult(
                RestartKind.PlannedWindowsReboot,
                $"Обнаружена плановая перезагрузка Windows (маркер {marker.MarkerId}, причина: {reason}).",
                ShouldConsumeMarker: true,
                AllowAutomaticRecoveryActions: true);
        }

        var diagnostic = marker is null
            ? "Перезагрузка Windows без маркера планового перезапуска."
            : "Перезагрузка Windows: найденный маркер недействителен, просрочен или относится к другой сессии ОС.";

        return new RestartClassificationResult(
            RestartKind.UnexpectedWindowsReboot,
            diagnostic,
            ShouldConsumeMarker: marker is not null,
            AllowAutomaticRecoveryActions: true);
    }

    private static RestartClassificationResult Indeterminate(string reason) =>
        new(
            RestartKind.Indeterminate,
            reason,
            ShouldConsumeMarker: false,
            AllowAutomaticRecoveryActions: false);

    private static bool IsUtc(DateTimeOffset value) => value.Offset == TimeSpan.Zero;
}
