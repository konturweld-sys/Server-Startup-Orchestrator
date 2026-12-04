using System.Globalization;
using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Configuration;

/// <summary>
/// Loads component definitions from [Component.&lt;id&gt;] sections.
/// It validates component fields and the complete required/optional dependency graph.
/// </summary>
public static class ComponentRegistryLoader
{
    private static readonly HashSet<string> AllowedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Enabled", "Kind", "ServiceName", "ProcessName",
        "RequiredDependencies", "OptionalDependencies", "ProbeSet", "ActionPolicy",
        "ServiceStartTimeoutSeconds", "ReadinessTimeoutSeconds",
        "SqlServer", "SqlInstance", "SqlDatabase", "SqlConnectionString", "HttpUrl",
        "ExpectedHttpStatusCode", "TcpHost", "TcpPort", "StableRunningSeconds"
    };

    public static ComponentRegistryLoadResult Load(IniDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        var errors = new List<string>();
        var components = new List<ComponentConfiguration>();

        foreach (var section in document.Sections.Values
                     .Where(section => section.Name.StartsWith("Component.", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(section => section.Name, StringComparer.OrdinalIgnoreCase))
        {
            var id = section.Name["Component.".Length..];
            if (string.IsNullOrWhiteSpace(id))
            {
                errors.Add($"Section '[{section.Name}]' has an empty component ID.");
                continue;
            }

            foreach (var key in section.Values.Keys)
            {
                if (!AllowedKeys.Contains(key))
                    errors.Add($"[{section.Name}] contains unknown key '{key}'.");
            }

            var enabled = ReadBoolean(section, "Enabled", errors);
            var kind = ReadEnum<ComponentKind>(section, "Kind", errors);
            var actionPolicy = ReadEnum<ManagementPolicy>(section, "ActionPolicy", errors);
            var serviceName = ReadOptionalText(section, "ServiceName");
            var processName = ReadOptionalText(section, "ProcessName");
            var required = ReadList(section, "RequiredDependencies", errors);
            var optional = ReadList(section, "OptionalDependencies", errors);
            var probes = ReadList(section, "ProbeSet", errors);

            if (probes.Count == 0)
                errors.Add($"[{section.Name}] must define at least one ProbeSet identifier.");

            foreach (var probe in probes)
            {
                if (!IsLogicalIdentifier(probe))
                    errors.Add($"[{section.Name}] ProbeSet identifier '{probe}' must use lowercase kebab-case.");
            }

            if (kind == ComponentKind.WindowsService && string.IsNullOrWhiteSpace(serviceName))
                errors.Add($"[{section.Name}] requires ServiceName for WindowsService.");

            if (kind == ComponentKind.ManagedProcess && string.IsNullOrWhiteSpace(processName))
                errors.Add($"[{section.Name}] requires ProcessName for ManagedProcess.");

            if (kind != ComponentKind.WindowsService && actionPolicy == ManagementPolicy.StartIfStopped)
                errors.Add($"[{section.Name}] StartIfStopped is supported only for WindowsService components.");

            var serviceStartTimeout = ReadOptionalInteger(section, "ServiceStartTimeoutSeconds", 5, 300, errors);
            var readinessTimeout = ReadOptionalInteger(section, "ReadinessTimeoutSeconds", 5, 900, errors);
            var expectedStatus = ReadOptionalInteger(section, "ExpectedHttpStatusCode", 100, 599, errors);
            var tcpPort = ReadOptionalInteger(section, "TcpPort", 1, 65535, errors);
            var stableRunning = ReadOptionalInteger(section, "StableRunningSeconds", 1, 3600, errors);

            var httpUrl = ReadOptionalText(section, "HttpUrl");
            if (httpUrl is not null &&
                (!Uri.TryCreate(httpUrl, UriKind.Absolute, out var uri) ||
                 (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
            {
                errors.Add($"[{section.Name}] HttpUrl must be an absolute HTTP or HTTPS URL.");
            }

            if (probes.Contains("http-health", StringComparer.OrdinalIgnoreCase) && httpUrl is null)
                errors.Add($"[{section.Name}] ProbeSet includes http-health but HttpUrl is missing.");

            if (probes.Contains("http-health", StringComparer.OrdinalIgnoreCase) && !expectedStatus.HasValue)
                expectedStatus = 200;

            var sqlServer = ReadOptionalText(section, "SqlServer");
            var sqlInstance = ReadOptionalText(section, "SqlInstance");
            var sqlDatabase = ReadOptionalText(section, "SqlDatabase");
            var sqlConnectionString = ReadOptionalText(section, "SqlConnectionString");
            if (sqlConnectionString is not null)
            {
                try
                {
                    _ = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = sqlConnectionString };
                }
                catch (ArgumentException)
                {
                    errors.Add($"[{section.Name}] SqlConnectionString is malformed.");
                }
            }
            if (sqlInstance is not null && sqlServer is null)
                errors.Add($"[{section.Name}] SqlInstance requires SqlServer.");
            if (sqlDatabase is not null && sqlServer is null)
                errors.Add($"[{section.Name}] SqlDatabase requires SqlServer.");

            if (probes.Contains("sql-query", StringComparer.OrdinalIgnoreCase) &&
                (sqlConnectionString is null && (sqlServer is null || sqlDatabase is null)))
            {
                errors.Add($"[{section.Name}] ProbeSet includes sql-query and requires SqlConnectionString or SqlServer and SqlDatabase.");
            }

            if (probes.Contains("sql-dynamic-port", StringComparer.OrdinalIgnoreCase) &&
                (sqlConnectionString is null && (sqlServer is null || sqlInstance is null)))
            {
                errors.Add($"[{section.Name}] ProbeSet includes sql-dynamic-port and requires SqlConnectionString or SqlServer and SqlInstance.");
            }

            var tcpHost = ReadOptionalText(section, "TcpHost");
            if (tcpPort.HasValue && tcpHost is null)
                errors.Add($"[{section.Name}] TcpPort requires TcpHost.");
            if (tcpHost is not null && !tcpPort.HasValue)
                errors.Add($"[{section.Name}] TcpHost requires TcpPort.");

            if (kind == ComponentKind.ApplicationEndpoint &&
                httpUrl is null && (tcpHost is null || !tcpPort.HasValue))
            {
                errors.Add($"[{section.Name}] ApplicationEndpoint requires HttpUrl or a complete TcpHost/TcpPort pair.");
            }

            if (enabled.HasValue && kind.HasValue && actionPolicy.HasValue)
            {
                components.Add(new ComponentConfiguration(
                    id,
                    enabled.Value,
                    kind.Value,
                    serviceName,
                    processName,
                    required,
                    optional,
                    probes,
                    actionPolicy.Value,
                    serviceStartTimeout,
                    readinessTimeout,
                    sqlServer,
                    sqlInstance,
                    sqlDatabase,
                    httpUrl,
                    expectedStatus,
                    tcpHost,
                    tcpPort,
                    stableRunning) { SqlConnectionString = sqlConnectionString });
            }
        }

        if (components.Count == 0)
            errors.Add("No [Component.<id>] sections were found.");

        var graph = DependencyGraphValidator.Validate(
            components.Select(component => component.ToDependencyDefinition()));
        errors.AddRange(graph.Errors);

        var valid = errors.Count == 0;
        return new ComponentRegistryLoadResult(
            valid,
            valid ? components.AsReadOnly() : Array.Empty<ComponentConfiguration>(),
            valid ? graph.TopologicalOrder : Array.Empty<string>(),
            errors.AsReadOnly());
    }

    private static bool? ReadBoolean(IniSection section, string key, List<string> errors)
    {
        if (!section.Values.TryGetValue(key, out var value))
        {
            errors.Add($"[{section.Name}] is missing required key '{key}'.");
            return null;
        }

        if (bool.TryParse(value, out var parsed))
            return parsed;

        errors.Add($"[{section.Name}] key '{key}' must be true or false.");
        return null;
    }

    private static T? ReadEnum<T>(IniSection section, string key, List<string> errors)
        where T : struct, Enum
    {
        if (!section.Values.TryGetValue(key, out var value))
        {
            errors.Add($"[{section.Name}] is missing required key '{key}'.");
            return null;
        }

        if (Enum.GetNames<T>().Contains(value, StringComparer.OrdinalIgnoreCase) &&
            Enum.TryParse<T>(value, ignoreCase: true, out var parsed) &&
            Enum.IsDefined(parsed))
            return parsed;

        errors.Add($"[{section.Name}] key '{key}' has unsupported value '{value}'.");
        return null;
    }

    private static string? ReadOptionalText(IniSection section, string key) =>
        section.Values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    private static IReadOnlyList<string> ReadList(
        IniSection section,
        string key,
        List<string> errors)
    {
        if (!section.Values.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
            return Array.Empty<string>();

        var items = value.Split(',', StringSplitOptions.None)
            .Select(item => item.Trim())
            .ToArray();

        if (items.Any(string.IsNullOrWhiteSpace))
        {
            errors.Add($"[{section.Name}] key '{key}' contains an empty list item.");
            return Array.Empty<string>();
        }

        if (items.Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Length)
            errors.Add($"[{section.Name}] key '{key}' contains duplicate items.");

        return items;
    }

    private static bool IsLogicalIdentifier(string value)
    {
        if (string.IsNullOrEmpty(value) || value[0] == '-' || value[^1] == '-')
            return false;

        var previousWasSeparator = false;
        foreach (var character in value)
        {
            var separator = character == '-';
            var validCharacter = character is >= 'a' and <= 'z' or >= '0' and <= '9';
            if (!separator && !validCharacter)
                return false;
            if (separator && previousWasSeparator)
                return false;
            previousWasSeparator = separator;
        }

        return true;
    }

    private static int? ReadOptionalInteger(
        IniSection section,
        string key,
        int minimum,
        int maximum,
        List<string> errors)
    {
        if (!section.Values.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
            return null;

        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
            parsed >= minimum && parsed <= maximum)
            return parsed;

        errors.Add($"[{section.Name}] key '{key}' must be an integer from {minimum} through {maximum}.");
        return null;
    }
}
