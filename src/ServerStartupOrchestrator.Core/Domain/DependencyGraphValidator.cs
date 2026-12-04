namespace ServerStartupOrchestrator.Core.Domain;

/// <summary>
/// Validates component identifiers and dependency references, and produces a
/// deterministic prerequisite-first order. This class has no operational side effects.
/// </summary>
public static class DependencyGraphValidator
{
    public static DependencyGraphValidationResult Validate(
        IEnumerable<ComponentDependencyDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);

        var items = definitions.ToArray();
        var errors = new List<string>();
        var byId = new Dictionary<string, ComponentDependencyDefinition>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            if (item is null)
            {
                errors.Add("The component definition collection contains a null entry.");
                continue;
            }

            if (!IsValidId(item.Id))
                errors.Add($"Component ID '{item.Id}' is invalid. Use lowercase kebab-case identifiers.");

            if (string.IsNullOrWhiteSpace(item.Id))
                continue;

            if (!byId.TryAdd(item.Id, item))
                errors.Add($"Component ID '{item.Id}' is duplicated (IDs are case-insensitive).");
        }

        var edges = byId.Keys.ToDictionary(
            id => id,
            _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);

        foreach (var item in byId.Values)
        {
            if (item.RequiredDependencies is null || item.OptionalDependencies is null)
            {
                errors.Add($"Component '{item.Id}' has a null dependency list.");
                continue;
            }

            var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dependency in item.RequiredDependencies.Concat(item.OptionalDependencies))
            {
                if (string.IsNullOrWhiteSpace(dependency))
                {
                    errors.Add($"Component '{item.Id}' contains an empty dependency ID.");
                    continue;
                }

                if (!declared.Add(dependency))
                {
                    errors.Add($"Component '{item.Id}' declares dependency '{dependency}' more than once.");
                    continue;
                }

                if (string.Equals(item.Id, dependency, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"Component '{item.Id}' cannot depend on itself.");
                    continue;
                }

                if (!byId.ContainsKey(dependency))
                {
                    errors.Add($"Component '{item.Id}' references unknown dependency '{dependency}'.");
                    continue;
                }

                edges[item.Id].Add(dependency);
            }
        }

        var topologicalOrder = BuildPrerequisiteFirstOrder(edges);
        if (topologicalOrder is null)
            errors.Add("The component dependency graph contains a cycle.");

        var valid = errors.Count == 0;
        return new DependencyGraphValidationResult(
            valid,
            errors.AsReadOnly(),
            valid ? topologicalOrder! : Array.Empty<string>());
    }

    private static bool IsValidId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id[0] == '-' || id[^1] == '-')
            return false;

        var previousWasSeparator = false;
        foreach (var character in id)
        {
            var isSeparator = character == '-';
            var isLowercaseLetterOrDigit =
                character is >= 'a' and <= 'z' or >= '0' and <= '9';

            if (!isSeparator && !isLowercaseLetterOrDigit)
                return false;

            if (isSeparator && previousWasSeparator)
                return false;

            previousWasSeparator = isSeparator;
        }

        return true;
    }

    private static IReadOnlyList<string>? BuildPrerequisiteFirstOrder(
        IReadOnlyDictionary<string, HashSet<string>> dependencies)
    {
        var dependents = dependencies.Keys.ToDictionary(
            id => id,
            _ => new List<string>(),
            StringComparer.OrdinalIgnoreCase);
        var remainingPrerequisites = dependencies.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Count,
            StringComparer.OrdinalIgnoreCase);

        foreach (var (component, prerequisites) in dependencies)
        {
            foreach (var prerequisite in prerequisites)
                dependents[prerequisite].Add(component);
        }

        var ready = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (component, count) in remainingPrerequisites)
        {
            if (count == 0)
                ready.Add(component);
        }

        var ordered = new List<string>(dependencies.Count);
        while (ready.Count > 0)
        {
            var current = ready.Min!;
            ready.Remove(current);
            ordered.Add(current);

            foreach (var dependent in dependents[current].OrderBy(id => id, StringComparer.Ordinal))
            {
                remainingPrerequisites[dependent]--;
                if (remainingPrerequisites[dependent] == 0)
                    ready.Add(dependent);
            }
        }

        return ordered.Count == dependencies.Count ? ordered.AsReadOnly() : null;
    }
}
