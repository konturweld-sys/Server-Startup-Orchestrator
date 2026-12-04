namespace ServerStartupOrchestrator.Core.Configuration;

/// <summary>
/// Parses the project's deliberately small INI syntax. It rejects duplicate
/// sections and keys, requires keys to belong to a section, trims only value
/// boundaries, and preserves the remainder of each value verbatim.
/// </summary>
public static class IniDocumentParser
{
    public static IniDocument Parse(string content)
    {
        ArgumentNullException.ThrowIfNull(content);

        if (content.Length > 0 && content[0] == '\uFEFF')
            content = content[1..];

        var sections = new Dictionary<string, Dictionary<string, string>>(
            StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? currentValues = null;
        string? currentSectionName = null;

        using var reader = new StringReader(content);
        var lineNumber = 0;

        while (reader.ReadLine() is { } sourceLine)
        {
            lineNumber++;
            var line = sourceLine.Trim();

            if (line.Length == 0 || line.StartsWith(';'))
                continue;

            if (line.StartsWith('['))
            {
                if (!line.EndsWith(']') || line.Length < 3)
                    throw new IniParseException(lineNumber, "Malformed section header.");

                var sectionName = line[1..^1].Trim();
                if (sectionName.Length == 0 || sectionName.Contains('[') || sectionName.Contains(']'))
                    throw new IniParseException(lineNumber, "Section name is empty or malformed.");

                if (sections.ContainsKey(sectionName))
                    throw new IniParseException(lineNumber, $"Duplicate section '{sectionName}'.");

                currentValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                sections.Add(sectionName, currentValues);
                currentSectionName = sectionName;
                continue;
            }

            if (currentValues is null)
                throw new IniParseException(lineNumber, "A key/value entry appears before the first section.");

            var separator = line.IndexOf('=');
            if (separator <= 0)
                throw new IniParseException(lineNumber, "Expected a non-empty key followed by '=' and a value.");

            var key = line[..separator].Trim();
            if (key.Length == 0 || key.Contains('[') || key.Contains(']'))
                throw new IniParseException(lineNumber, "Key is empty or malformed.");

            var value = line[(separator + 1)..].Trim();
            if (!currentValues.TryAdd(key, value))
                throw new IniParseException(lineNumber, $"Duplicate key '{key}' in section '{currentSectionName}'.");
        }

        var immutableSections = sections.ToDictionary(
            pair => pair.Key,
            pair => new IniSection(pair.Key, pair.Value),
            StringComparer.OrdinalIgnoreCase);

        return new IniDocument(immutableSections);
    }
}
