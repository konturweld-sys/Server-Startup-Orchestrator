using System.Collections.ObjectModel;

namespace ServerStartupOrchestrator.Core.Configuration;

/// <summary>
/// Immutable representation of a parsed INI document.
/// Section names are case-insensitive.
/// </summary>
public sealed class IniDocument
{
    internal IniDocument(IDictionary<string, IniSection> sections)
    {
        Sections = new ReadOnlyDictionary<string, IniSection>(
            new Dictionary<string, IniSection>(sections, StringComparer.OrdinalIgnoreCase));
    }

    public IReadOnlyDictionary<string, IniSection> Sections { get; }

    public bool TryGetSection(string name, out IniSection? section) =>
        Sections.TryGetValue(name, out section);
}
