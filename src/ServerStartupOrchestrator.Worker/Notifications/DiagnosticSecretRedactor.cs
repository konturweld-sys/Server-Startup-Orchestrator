using System.Text.RegularExpressions;

namespace ServerStartupOrchestrator.Worker.Notifications;

/// <summary>Redacts credential-like values before diagnostics reach disk or external sinks.</summary>
public static partial class DiagnosticSecretRedactor
{
    [GeneratedRegex(@"(?i)\b(password|pwd|bottoken|bot_token|encryptedbottoken)\s*=\s*(\{(?:[^}]|}})*\}|""(?:[^""]|"""")*""|'(?:[^']|'')*'|[^;\r\n]+)", RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(@"(?i)(""?(?:bot_?token|encryptedbottoken)""?\s*:\s*"")([^""]*)("")", RegexOptions.CultureInvariant)]
    private static partial Regex JsonTokenRegex();

    [GeneratedRegex(@"\b\d{6,}:[A-Za-z0-9_-]{20,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex TelegramTokenRegex();

    public static string Redact(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var redacted = KeyValueSecretRegex().Replace(value, "$1=[REDACTED]");
        redacted = JsonTokenRegex().Replace(redacted, "$1[REDACTED]$3");
        return TelegramTokenRegex().Replace(redacted, "[REDACTED_TELEGRAM_TOKEN]");
    }
}
