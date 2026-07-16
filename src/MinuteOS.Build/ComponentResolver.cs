namespace MinuteOS.Build;

/// <summary>
/// Resolves component dependencies by reading component.yaml manifests.
/// One component name resolves to one directory (project root first, then lib
/// roots - see <see cref="ProjectLayout.FindComponentDir"/>). Recursive DFS
/// with cycle detection; a named component that has no directory is an error.
/// </summary>
public class ComponentResolver
{
    private readonly ProjectLayout _layout;
    private readonly Dictionary<string, ComponentMeta> _metaCache = new();

    public ComponentResolver(ProjectLayout layout)
    {
        _layout = layout;
    }

    /// <summary>
    /// All component metadata collected during resolution.
    /// Available after ResolveComponents is called.
    /// </summary>
    public IReadOnlyDictionary<string, ComponentMeta> ComponentMetadata => _metaCache;

    /// <summary>
    /// Resolves all components including transitive dependencies via recursive DFS.
    /// Returns components in dependency order (dependencies first).
    /// </summary>
    public List<string> ResolveComponents(IEnumerable<string> initialComponents)
    {
        var resolved = new List<string>();
        var seen = new HashSet<string>();
        var visiting = new HashSet<string>();

        foreach (var component in initialComponents)
            Resolve(component, resolved, seen, visiting);

        return resolved;
    }

    private void Resolve(string component, List<string> resolved, HashSet<string> seen, HashSet<string> visiting)
    {
        if (seen.Contains(component))
            return;

        if (!visiting.Add(component))
            throw new InvalidOperationException(
                $"Circular dependency detected involving component '{component}'");

        var dir = _layout.FindComponentDir(component)
            ?? throw new InvalidOperationException(
                $"Component '{component}' not found (searched components/ under: " +
                $"{string.Join(", ", _layout.SearchRoots)})");

        var meta = ComponentMeta.TryLoad(dir, component)
            ?? new ComponentMeta { ComponentDir = dir, Name = component };
        _metaCache[component] = meta;

        foreach (var dep in meta.Requires ?? [])
            Resolve(dep, resolved, seen, visiting);

        visiting.Remove(component);
        seen.Add(component);
        resolved.Add(component);
    }
}
