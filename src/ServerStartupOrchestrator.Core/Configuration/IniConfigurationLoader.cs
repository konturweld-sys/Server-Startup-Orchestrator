using System.Globalization;

namespace ServerStartupOrchestrator.Core.Configuration;

/// <summary>
/// Performs semantic validation of all INI sections and creates an immutable
/// configuration snapshot only when every global setting and component is valid.
/// </summary>
public static class IniConfigurationLoader
{
    private static readonly IReadOnlyDictionary<string, string[]> SectionKeys =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["General"] =
            [
                "Enabled", "DryRun", "ActionsEnabled", "MonitoringIntervalSeconds",
                "InitialStabilizationSeconds", "LoadSampleIntervalSeconds",
                "LoadStabilityWindowSeconds", "MaxLoadWaitSeconds", "CpuThresholdPercent",
                "DiskQueueThreshold", "ServiceStartTimeoutSeconds", "ReadinessTimeoutSeconds",
                "MaxStartAttempts", "RecoveryDelaySeconds", "StateDirectory"
            ],
            ["Maintenance"] = ["Enabled", "Scope", "ComponentIds"],
            ["Telegram"] =
            [
                "Enabled", "NotifyOnLoadDeferral", "EncryptedBotToken", "AdminChatId",
                "RequestTimeoutSeconds", "DeliveryAttempts", "RetryIntervalSeconds", "QueueDirectory",
                "RepeatNotificationCooldownMinutes", "NotificationQueueCapacity", "EnableInteractiveCommands",
                "AllowedUserIds", "CommandRateLimitSeconds", "MaxCommandAgeSeconds", "MaxRebootMarkerMinutes"
            ],
            ["Logging"] =
            [
                "WindowsEventLogEnabled", "FileLogEnabled", "LogDirectory",
                "MinimumLevel", "MaxFileSizeMB", "RetainedFileCount"
            ]
        };

    public static ConfigurationLoadResult Load(string content)
    {
        try
        {
            return Load(IniDocumentParser.Parse(content));
        }
        catch (IniParseException exception)
        {
            return new ConfigurationLoadResult(false, null, [exception.Message]);
        }
        catch (ArgumentNullException exception)
        {
            return new ConfigurationLoadResult(false, null, [exception.Message]);
        }
    }

    public static ConfigurationLoadResult Load(IniDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var errors = new List<string>();

        foreach (var sectionName in SectionKeys.Keys)
        {
            if (!document.Sections.ContainsKey(sectionName))
                errors.Add($"Required section '[{sectionName}]' is missing.");
        }

        foreach (var section in document.Sections.Values)
        {
            if (section.Name.StartsWith("Component.", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!SectionKeys.TryGetValue(section.Name, out var allowedKeys))
            {
                errors.Add($"Unknown section '[{section.Name}]'.");
                continue;
            }

            var allowed = new HashSet<string>(allowedKeys, StringComparer.OrdinalIgnoreCase);
            foreach (var key in section.Values.Keys)
            {
                if (!allowed.Contains(key))
                    errors.Add($"[{section.Name}] contains unknown key '{key}'.");
            }
        }

        var generalSection = GetSection(document, "General");
        var maintenanceSection = GetSection(document, "Maintenance");
        var telegramSection = GetSection(document, "Telegram");
        var loggingSection = GetSection(document, "Logging");

        var general = ReadGeneral(generalSection, errors);
        var maintenance = ReadMaintenance(maintenanceSection, errors);
        var telegram = ReadTelegram(telegramSection, errors);
        var logging = ReadLogging(loggingSection, errors);
        var registry = ComponentRegistryLoader.Load(document);
        errors.AddRange(registry.Errors);

        if (maintenance is not null && registry.Components.Count > 0)
        {
            var knownIds = new HashSet<string>(
                registry.Components.Select(component => component.Id),
                StringComparer.OrdinalIgnoreCase);

            foreach (var id in maintenance.ComponentIds)
            {
                if (!knownIds.Contains(id))
                    errors.Add($"[Maintenance] references unknown component ID '{id}'.");
            }

            if (maintenance.Scope.Equals("Selected", StringComparison.OrdinalIgnoreCase) &&
                maintenance.ComponentIds.Count == 0)
            {
                errors.Add("[Maintenance] Scope=Selected requires at least one ComponentIds entry.");
            }
        }

        if (errors.Count > 0 || general is null || maintenance is null ||
            telegram is null || logging is null || !registry.IsValid)
        {
            return new ConfigurationLoadResult(false, null, errors.AsReadOnly());
        }

        var configuration = new OrchestratorConfiguration(
            general,
            maintenance,
            telegram,
            logging,
            registry.Components,
            registry.TopologicalOrder);

        return new ConfigurationLoadResult(true, configuration, Array.Empty<string>());
    }

    private static GeneralConfiguration? ReadGeneral(IniSection? section, List<string> errors)
    {
        if (section is null)
            return null;

        var enabled = Boolean(section, "Enabled", true, errors);
        var dryRun = Boolean(section, "DryRun", true, errors);
        var actionsEnabled = Boolean(section, "ActionsEnabled", false, errors);
        var monitoring = Integer(section, "MonitoringIntervalSeconds", 30, 10, 300, errors);
        var stabilization = Integer(section, "InitialStabilizationSeconds", 30, 0, 600, errors);
        var sampleInterval = Integer(section, "LoadSampleIntervalSeconds", 1, 1, 10, errors);
        var stableWindow = Integer(section, "LoadStabilityWindowSeconds", 10, 3, 60, errors);
        var maxLoadWait = Integer(section, "MaxLoadWaitSeconds", 180, 10, 1800, errors);
        var cpu = Decimal(section, "CpuThresholdPercent", 45, 1, 100, errors);
        var disk = Decimal(section, "DiskQueueThreshold", 2, 0.01, 100, errors);
        var serviceTimeout = Integer(section, "ServiceStartTimeoutSeconds", 120, 5, 300, errors);
        var readinessTimeout = Integer(section, "ReadinessTimeoutSeconds", 120, 5, 900, errors);
        var attempts = Integer(section, "MaxStartAttempts", 3, 1, 5, errors);
        var recoveryDelay = Integer(section, "RecoveryDelaySeconds", 30, 5, 600, errors);
        var stateDirectory = Text(section, "StateDirectory",
            @"C:\ProgramData\ServerStartupOrchestrator\State", errors);

        if (sampleInterval.HasValue && stableWindow.HasValue &&
            stableWindow.Value < sampleInterval.Value * 2)
        {
            errors.Add("[General] LoadStabilityWindowSeconds must span at least two sample intervals.");
        }

        if (enabled is null || dryRun is null || actionsEnabled is null ||
            monitoring is null || stabilization is null || sampleInterval is null ||
            stableWindow is null || maxLoadWait is null || cpu is null || disk is null ||
            serviceTimeout is null || readinessTimeout is null || attempts is null ||
            recoveryDelay is null || stateDirectory is null)
            return null;

        return new GeneralConfiguration(
            enabled.Value, dryRun.Value, actionsEnabled.Value, monitoring.Value,
            stabilization.Value, sampleInterval.Value, stableWindow.Value, maxLoadWait.Value,
            cpu.Value, disk.Value, serviceTimeout.Value, readinessTimeout.Value,
            attempts.Value, recoveryDelay.Value, stateDirectory);
    }

    private static MaintenanceConfiguration? ReadMaintenance(IniSection? section, List<string> errors)
    {
        if (section is null)
            return null;

        var enabled = Boolean(section, "Enabled", false, errors);
        var scope = Text(section, "Scope", "All", errors);
        var ids = List(section, "ComponentIds", errors);

        if (scope is not null &&
            !scope.Equals("All", StringComparison.OrdinalIgnoreCase) &&
            !scope.Equals("Selected", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("[Maintenance] Scope must be All or Selected.");
        }

        if (enabled is null || scope is null)
            return null;

        return new MaintenanceConfiguration(enabled.Value, scope, ids);
    }

    private static TelegramConfiguration? ReadTelegram(IniSection? section, List<string> errors)
    {
        if (section is null)
            return null;

        var enabled = Boolean(section, "Enabled", false, errors);
        var notifyLoad = Boolean(section, "NotifyOnLoadDeferral", true, errors);
        var token = OptionalText(section, "EncryptedBotToken");
        var chatId = OptionalText(section, "AdminChatId");
        var timeout = Integer(section, "RequestTimeoutSeconds", 8, 2, 30, errors);
        var attempts = Integer(section, "DeliveryAttempts", 3, 1, 10, errors);
        var retry = Integer(section, "RetryIntervalSeconds", 60, 10, 3600, errors);
        var repeatCooldown = Integer(section, "RepeatNotificationCooldownMinutes", 60, 0, 10080, errors);
        var queueCapacity = Integer(section, "NotificationQueueCapacity", 256, 16, 10000, errors);
        var queue = Text(section, "QueueDirectory",
            @"C:\ProgramData\ServerStartupOrchestrator\Notifications", errors);
        var interactive = Boolean(section, "EnableInteractiveCommands", false, errors);
        var allowedUserIds = ParseLongList(section, "AllowedUserIds", errors);
        var commandRateLimit = Integer(section, "CommandRateLimitSeconds", 3, 1, 3600, errors);
        var maxCommandAge = Integer(section, "MaxCommandAgeSeconds", 60, 1, 3600, errors);
        var maxRebootMinutes = Integer(section, "MaxRebootMarkerMinutes", 120, 1, 1440, errors);

        if (enabled == true && string.IsNullOrWhiteSpace(token))
            errors.Add("[Telegram] EncryptedBotToken is required when Telegram is enabled.");
        if (enabled == true && string.IsNullOrWhiteSpace(chatId))
            errors.Add("[Telegram] AdminChatId is required when Telegram is enabled.");
        if ((enabled == true || interactive == true) &&
            (!long.TryParse(chatId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var adminChatId) ||
             adminChatId == 0))
            errors.Add("[Telegram] AdminChatId must be a non-zero numeric chat identifier.");
        if (interactive == true && enabled != true)
            errors.Add("[Telegram] EnableInteractiveCommands requires Enabled=true.");
        if (interactive == true && string.IsNullOrWhiteSpace(token))
            errors.Add("[Telegram] EncryptedBotToken is required when interactive commands are enabled.");
        if (interactive == true && string.IsNullOrWhiteSpace(chatId))
            errors.Add("[Telegram] AdminChatId is required when interactive commands are enabled.");

        if (enabled is null || notifyLoad is null || timeout is null ||
            attempts is null || retry is null || repeatCooldown is null ||
            queueCapacity is null || queue is null || interactive is null || allowedUserIds is null ||
            commandRateLimit is null || maxCommandAge is null || maxRebootMinutes is null)
            return null;

        return new TelegramConfiguration(
            enabled.Value, notifyLoad.Value, token, chatId,
            timeout.Value, attempts.Value, retry.Value, queue)
        {
            RepeatNotificationCooldownMinutes = repeatCooldown.Value,
            NotificationQueueCapacity = queueCapacity.Value,
            EnableInteractiveCommands = interactive.Value,
            AllowedUserIds = new HashSet<long>(allowedUserIds),
            CommandRateLimitSeconds = commandRateLimit.Value,
            MaxCommandAgeSeconds = maxCommandAge.Value,
            MaxRebootMarkerMinutes = maxRebootMinutes.Value
        };
    }

    private static IReadOnlyList<long>? ParseLongList(
        IniSection section, string key, List<string> errors)
    {
        var values = List(section, key, errors);
        var parsed = new List<long>();
        foreach (var value in values)
        {
            if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id <= 0)
            {
                errors.Add($"[Telegram] {key} contains an invalid numeric identifier.");
                return null;
            }
            if (parsed.Contains(id))
            {
                errors.Add($"[Telegram] {key} contains duplicate identifiers.");
                return null;
            }
            parsed.Add(id);
        }
        return parsed.AsReadOnly();
    }

    private static LoggingConfiguration? ReadLogging(IniSection? section, List<string> errors)
    {
        if (section is null)
            return null;

        var eventLog = Boolean(section, "WindowsEventLogEnabled", true, errors);
        var fileLog = Boolean(section, "FileLogEnabled", true, errors);
        var directory = Text(section, "LogDirectory",
            @"C:\ProgramData\ServerStartupOrchestrator\Logs", errors);
        var level = Text(section, "MinimumLevel", "Information", errors);
        var maxSize = Integer(section, "MaxFileSizeMB", 20, 1, 512, errors);
        var retained = Integer(section, "RetainedFileCount", 10, 1, 100, errors);

        string[] levels = ["Trace", "Debug", "Information", "Warning", "Error", "Critical"];
        if (level is not null && !levels.Contains(level, StringComparer.OrdinalIgnoreCase))
            errors.Add("[Logging] MinimumLevel has an unsupported value.");

        if (eventLog is null || fileLog is null || directory is null ||
            level is null || maxSize is null || retained is null)
            return null;

        return new LoggingConfiguration(
            eventLog.Value, fileLog.Value, directory, level,
            maxSize.Value, retained.Value);
    }

    private static IniSection? GetSection(IniDocument document, string name) =>
        document.TryGetSection(name, out var section) ? section : null;

    private static bool? Boolean(IniSection section, string key, bool defaultValue, List<string> errors)
    {
        if (!section.Values.TryGetValue(key, out var raw))
            return defaultValue;

        if (bool.TryParse(raw, out var value))
            return value;

        errors.Add($"[{section.Name}] {key} must be true or false.");
        return null;
    }

    private static int? Integer(
        IniSection section, string key, int defaultValue,
        int minimum, int maximum, List<string> errors)
    {
        if (!section.Values.TryGetValue(key, out var raw))
            return defaultValue;

        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) &&
            value >= minimum && value <= maximum)
            return value;

        errors.Add($"[{section.Name}] {key} must be an integer from {minimum} through {maximum}.");
        return null;
    }

    private static double? Decimal(
        IniSection section, string key, double defaultValue,
        double minimum, double maximum, List<string> errors)
    {
        if (!section.Values.TryGetValue(key, out var raw))
            return defaultValue;

        if (double.TryParse(raw, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) &&
            double.IsFinite(value) && value >= minimum && value <= maximum)
            return value;

        errors.Add($"[{section.Name}] {key} must be a decimal value from {minimum} through {maximum} using invariant culture.");
        return null;
    }

    private static string? Text(IniSection section, string key, string defaultValue, List<string> errors)
    {
        if (!section.Values.TryGetValue(key, out var raw))
            return defaultValue;

        if (!string.IsNullOrWhiteSpace(raw))
            return raw;

        errors.Add($"[{section.Name}] {key} cannot be empty.");
        return null;
    }

    private static string? OptionalText(IniSection section, string key) =>
        section.Values.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw)
            ? raw
            : null;

    private static IReadOnlyList<string> List(IniSection section, string key, List<string> errors)
    {
        if (!section.Values.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
            return Array.Empty<string>();

        var values = raw.Split(',', StringSplitOptions.None)
            .Select(item => item.Trim())
            .ToArray();

        if (values.Any(string.IsNullOrWhiteSpace))
        {
            errors.Add($"[{section.Name}] {key} contains an empty list item.");
            return Array.Empty<string>();
        }

        if (values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Length)
            errors.Add($"[{section.Name}] {key} contains duplicate items.");

        return values;
    }
}
