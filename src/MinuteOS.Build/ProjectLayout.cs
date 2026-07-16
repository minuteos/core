namespace MinuteOS.Build;

/// <summary>
/// Discovers and represents the layout of a minuteos project on disk
/// (the v2 model - see docs/components.md):
/// - the project root and every lib root may contain <c>components/</c>
///   (code trees) and <c>targets/</c> (codeless composition nodes)
/// - one component/target name resolves to ONE directory: the project root is
///   searched first, then lib roots in order
/// - project application source is in <c>src/</c>
/// </summary>
public class ProjectLayout
{
    public string ProjectRoot { get; }
    public string Name { get; }
    public string SourceDir { get; }
    public IReadOnlyList<string> LibRoots { get; }

    /// <summary>Roots searched for components/ and targets/, most specific first
    /// (project root, then lib roots).</summary>
    public IReadOnlyList<string> SearchRoots { get; }

    public ProjectLayout(string projectRoot, string? name = null, IEnumerable<string>? extraLibRoots = null)
    {
        ProjectRoot = Path.GetFullPath(projectRoot);
        Name = name ?? Path.GetFileName(ProjectRoot);
        SourceDir = Path.Combine(ProjectRoot, "src");

        // Lib roots: lib* dirs in the project root (usually submodules), plus any
        // declared-dependency dirs (which may live in a cache or outside the root).
        var roots = Directory.Exists(ProjectRoot)
            ? Directory.GetDirectories(ProjectRoot, "lib*").Where(Directory.Exists).Select(Path.GetFullPath).ToList()
            : [];
        if (extraLibRoots != null)
            foreach (var r in extraLibRoots.Where(Directory.Exists).Select(Path.GetFullPath))
                if (!roots.Contains(r))
                    roots.Add(r);
        LibRoots = roots;
        SearchRoots = new[] { ProjectRoot }.Concat(LibRoots).ToList();
    }

    /// <summary>The single directory a component resolves to, or null.</summary>
    public string? FindComponentDir(string component) => FindDir("components", component);

    /// <summary>The single directory a target resolves to, or null. A target with
    /// no directory is legal (a pure marker, e.g. <c>host</c>).</summary>
    public string? FindTargetDir(string target) => FindDir("targets", target);

    private string? FindDir(string kind, string name)
    {
        foreach (var root in SearchRoots)
        {
            var dir = Path.Combine(root, kind, name);
            if (Directory.Exists(dir))
                return dir;
        }
        return null;
    }

    /// <summary>
    /// Resolves the full target chain (parents via <c>requires</c>, parents-first)
    /// and collects each resolved target's metadata and directory.
    /// </summary>
    public List<string> ResolveTargetChain(string primaryTarget, out Dictionary<string, TargetMeta> targetMetadata)
        => ResolveTargetChain(primaryTarget, [], out targetMetadata);

    /// <summary>
    /// Resolves the full target chain including any extra targets (e.g. the
    /// "test" pseudo-target injected for test builds).
    /// </summary>
    public List<string> ResolveTargetChain(string primaryTarget, IEnumerable<string> extraTargets, out Dictionary<string, TargetMeta> targetMetadata)
        => ResolveTargetChain([primaryTarget], extraTargets, out targetMetadata);

    /// <summary>
    /// Resolves the chains of multiple primary targets (a configuration may
    /// compose several, e.g. a board plus a tooling pseudo-target) plus extras.
    /// </summary>
    public List<string> ResolveTargetChain(IEnumerable<string> primaryTargets, IEnumerable<string> extraTargets, out Dictionary<string, TargetMeta> targetMetadata)
    {
        var resolved = new List<string>();
        var seen = new HashSet<string>();
        var metadata = new Dictionary<string, TargetMeta>();

        foreach (var target in primaryTargets)
            ResolveTarget(target, resolved, seen, metadata);
        foreach (var extra in extraTargets)
            ResolveTarget(extra, resolved, seen, metadata);

        targetMetadata = metadata;
        return resolved;
    }

    private void ResolveTarget(string target, List<string> resolved, HashSet<string> seen, Dictionary<string, TargetMeta> metadata)
    {
        if (!seen.Add(target))
            return;

        var dir = FindTargetDir(target);
        var meta = dir != null ? TargetMeta.TryLoad(dir, target) : null;
        if (meta != null)
            metadata[target] = meta;

        // Resolve parent targets first (dependencies before dependents)
        foreach (var parent in meta?.Requires ?? [])
            ResolveTarget(parent, resolved, seen, metadata);

        resolved.Add(target);
    }
}
