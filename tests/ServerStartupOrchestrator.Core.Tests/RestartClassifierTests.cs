using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Tests;

internal static class RestartClassifierTests
{
    public static IReadOnlyList<(string Name, Action Run)> All =>
    [
        ("Same boot ID and time classify as orchestrator-only restart", SameBootIsOrchestratorRestart),
        ("Changed boot with valid marker classifies as planned reboot", ValidMarkerClassifiesAsPlanned),
        ("Changed boot without marker classifies as unexpected reboot", MissingMarkerClassifiesAsUnexpected),
        ("Expired or mismatched marker cannot classify a planned reboot", InvalidMarkerClassifiesAsUnexpected),
        ("Missing baseline establishes initial state without allowing immediate actions", InitialBaselineBlocksImmediateActions),
        ("Marker created before baseline is rejected", OldMarkerIsRejected),
        ("Missing baseline or unreliable snapshot blocks automatic actions", IndeterminateBlocksActions)
    ];

    private static void SameBootIsOrchestratorRestart()
    {
        var result = Classifier().Classify(Current("boot-A", BootTime), Baseline(), ValidMarker());
        Check(result.Kind == RestartKind.OrchestratorRestartOnly, "Same OS boot was not recognized.");
        Check(!result.ShouldConsumeMarker, "Marker must not be consumed without an OS reboot.");
        Check(result.AllowAutomaticRecoveryActions, "Reliable same-boot restart should allow normal recovery.");
    }

    private static void ValidMarkerClassifiesAsPlanned()
    {
        var result = Classifier().Classify(Current("boot-B", BootTime.AddHours(4)), Baseline(), ValidMarker());
        Check(result.Kind == RestartKind.PlannedWindowsReboot, "Valid marker did not classify reboot as planned.");
        Check(result.ShouldConsumeMarker, "Verified one-time marker must be consumed.");
        Check(result.AllowAutomaticRecoveryActions, "Verified planned reboot should allow reconciliation actions.");
    }

    private static void MissingMarkerClassifiesAsUnexpected()
    {
        var result = Classifier().Classify(Current("boot-B", BootTime.AddHours(4)), Baseline(), null);
        Check(result.Kind == RestartKind.UnexpectedWindowsReboot, "Unmarked OS reboot was not classified as unexpected.");
        Check(!result.ShouldConsumeMarker, "No marker exists to consume.");
        Check(result.AllowAutomaticRecoveryActions, "Unexpected reboot should permit policy-governed recovery after reconciliation.");
    }

    private static void InvalidMarkerClassifiesAsUnexpected()
    {
        var current = Current("boot-B", BootTime.AddHours(4));
        var expired = ValidMarker() with { ExpiresAtUtc = Now.AddMinutes(-1) };
        var mismatched = ValidMarker() with { ExpectedPreviousBootId = "boot-older" };

        var expiredResult = Classifier().Classify(current, Baseline(), expired);
        var mismatchedResult = Classifier().Classify(current, Baseline(), mismatched);

        Check(expiredResult.Kind == RestartKind.UnexpectedWindowsReboot, "Expired marker masked an unexpected reboot.");
        Check(expiredResult.ShouldConsumeMarker, "Expired marker was not scheduled for consumption.");
        Check(mismatchedResult.Kind == RestartKind.UnexpectedWindowsReboot, "Marker from another boot session was accepted.");
        Check(mismatchedResult.ShouldConsumeMarker, "Mismatched marker was not scheduled for consumption.");
    }

    private static void InitialBaselineBlocksImmediateActions()\n    {\n        var result = Classifier().Classify(Current("boot-A", BootTime), null, null);\n        Check(result.Kind == RestartKind.InitialBaselineEstablished, "Missing baseline did not establish initial boot state.");\n        Check(!result.AllowAutomaticRecoveryActions, "Initial baseline unexpectedly allowed immediate actions.");\n    }\n\n    private static void OldMarkerIsRejected()\n    {\n        var old = ValidMarker() with { CreatedAtUtc = Now.AddMinutes(-2) };\n        var result = Classifier().Classify(Current("boot-B", BootTime.AddHours(4)), Baseline(), old);\n        Check(result.Kind == RestartKind.UnexpectedWindowsReboot, "Marker created before baseline was accepted.");\n    }\n\n    private static void IndeterminateBlocksActions()
    {
        var classifier = Classifier();
        var missingBaseline = classifier.Classify(Current("boot-A", BootTime), null, ValidMarker());
        var unreliable = classifier.Classify(Current("boot-A", BootTime) with { IsReliable = false }, Baseline(), null);
        var invalidTime = classifier.Classify(Current("boot-A", BootTime) with
        {
            CurrentBootTimeUtc = Now.AddMinutes(1)
        }, Baseline(), null);

        foreach (var result in new[] { missingBaseline, unreliable, invalidTime })
        {
            Check(result.Kind == RestartKind.Indeterminate, "Invalid evidence was classified as a known restart.");
            Check(!result.AllowAutomaticRecoveryActions, "Indeterminate evidence allowed automatic actions.");
            Check(!result.ShouldConsumeMarker, "Marker must be retained when evidence is indeterminate.");
        }
    }

    private static RestartClassifier Classifier() => new();

    private static readonly DateTimeOffset Now =
        DateTimeOffset.Parse("2026-12-04T12:00:00+00:00");

    private static readonly DateTimeOffset BootTime = Now.AddHours(-4);

    private static SystemBootSnapshot Current(string bootId, DateTimeOffset bootTime) =>
        new(true, bootId, bootTime, Now);

    private static BootBaselineState Baseline() =>
        new("boot-A", BootTime, Now.AddMinutes(-1), 7);

    private static PlannedRebootMarker ValidMarker() =>
        new(Guid.Parse("3e0d2ef0-447f-4d82-a6c7-b7c3916a6c4a"),
            "boot-A", Now.AddSeconds(-30), Now.AddHours(1), "обслуживание");

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
