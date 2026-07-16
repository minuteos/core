namespace MinuteOS.Build;

/// <summary>
/// A discovered test suite: a directory of test sources living under a
/// component's tests/ directory.
///
/// Layout convention (matching the Make-based system):
///   &lt;targetDir&gt;/&lt;component&gt;/tests/&lt;suite&gt;/*.cpp
/// e.g. lib/targets/all/base/tests/sanity/
/// </summary>
public record TestSuite
{
    /// <summary>The suite name (the directory under tests/).</summary>
    public required string Name { get; init; }

    /// <summary>Absolute path to the suite source directory.</summary>
    public required string Directory { get; init; }

    /// <summary>
    /// The component under test, as a path-style name (e.g. "base" or
    /// "sensors/environment").
    /// </summary>
    public required string Component { get; init; }

    /// <summary>A stable identifier "component/suite" used for dedup and output paths.</summary>
    public string Id => $"{Component}/{Name}";
}

/// <summary>
/// Discovers test suites by scanning the active components' trees for
/// tests/ directories (v2 model: &lt;component&gt;/tests/&lt;suite&gt;).
/// </summary>
public class TestDiscovery
{
    private static readonly string[] SourceExtensions = [".c", ".cpp", ".S", ".cs"];

    /// <summary>
    /// Finds all test suites under the given named component directories.
    /// Suites are deduplicated by component/suite id, keeping the first found.
    /// Optionally filtered to specific components.
    /// </summary>
    public List<TestSuite> Discover(IEnumerable<(string Dir, string Component)> componentRoots, IEnumerable<string>? componentFilter = null)
    {
        var filter = componentFilter?.ToHashSet();
        var suites = new List<TestSuite>();
        var seen = new HashSet<string>();

        foreach (var (rootDir, rootComponent) in componentRoots)
        {
            if (!System.IO.Directory.Exists(rootDir))
                continue;

            foreach (var testsDir in System.IO.Directory.EnumerateDirectories(rootDir, "tests", SearchOption.AllDirectories))
            {
                // tests/ directly under the component root (the normal case) or in
                // a subtree (component/sub) - the id keeps the subpath.
                var parent = System.IO.Directory.GetParent(testsDir)!.FullName;
                var sub = Path.GetRelativePath(rootDir, parent).Replace('\\', '/');
                var component = sub == "." ? rootComponent : $"{rootComponent}/{sub}";

                if (filter != null && !filter.Contains(component))
                    continue;

                foreach (var suiteDir in System.IO.Directory.EnumerateDirectories(testsDir))
                {
                    if (!HasSources(suiteDir))
                        continue;

                    var suite = new TestSuite
                    {
                        Name = Path.GetFileName(suiteDir),
                        Directory = Path.GetFullPath(suiteDir),
                        Component = component,
                    };

                    if (seen.Add(suite.Id))
                        suites.Add(suite);
                }
            }
        }

        return suites.OrderBy(s => s.Id, StringComparer.Ordinal).ToList();
    }

    private static bool HasSources(string dir)
    {
        return System.IO.Directory.EnumerateFiles(dir)
            .Any(f => SourceExtensions.Contains(Path.GetExtension(f)));
    }
}
