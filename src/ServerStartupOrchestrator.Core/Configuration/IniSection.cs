using System.Collections.ObjectModel;

namespace ServerStartupOrchestrator.Core.Configuration;

/// <summary>
/// Immutable, case-insensitive key/value collection for one INI section.
/// </summary>
public sealed class IniSection
{
    internal IniSection(string name, IDictionary<string, string> values)
    {
        Name = name;
        Values = new ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(values, StringComparer.OrdinalIgnoreCase));
    }

    public string Name { get; }

    public IReadOnlyDictionary<string, string> Values { get; }
}
