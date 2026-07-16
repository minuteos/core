namespace MinuteOS.Transpiler;

/// <summary>Collects .cs files from one or more input roots into root-relative
/// paths, so a whole-program transpilation can span several source trees
/// (e.g. the OS tree plus an application tree).</summary>
public static class SourceRoots
{
    /// <summary>Maps each .cs file under <paramref name="roots"/> (a file root
    /// maps to its own name) to a path relative to its root. The relative path
    /// becomes the emitted C++ file path, so a collision between roots is an
    /// error rather than a silent overwrite.</summary>
    public static IReadOnlyList<(string FullPath, string RelativePath)> Collect(IEnumerable<string> roots)
    {
        var result = new List<(string FullPath, string RelativePath)>();
        var seen = new Dictionary<string, string>();    // relative path -> root it came from

        foreach (var root in roots)
        {
            var rootPath = Path.GetFullPath(root);
            if (!File.Exists(rootPath) && !Directory.Exists(rootPath))
                throw new FileNotFoundException($"Input path does not exist: {rootPath}");

            var baseDir = Directory.Exists(rootPath) ? rootPath : Path.GetDirectoryName(rootPath)!;
            // bin/obj are build outputs (e.g. IDE csproj projections inside a
            // component tree), never transpiler input.
            IEnumerable<string> files = Directory.Exists(rootPath)
                ? Directory.GetFiles(rootPath, "*.cs", SearchOption.AllDirectories)
                    .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(seg => seg is "bin" or "obj"))
                    .OrderBy(f => f, StringComparer.Ordinal)
                : [rootPath];

            foreach (var file in files)
            {
                var relative = Path.GetRelativePath(baseDir, file);
                if (seen.TryGetValue(relative, out var other))
                    throw new InvalidOperationException(
                        $"Duplicate relative path '{relative}': provided by both '{other}' and '{rootPath}'");
                seen[relative] = rootPath;
                result.Add((file, relative));
            }
        }

        return result;
    }
}
