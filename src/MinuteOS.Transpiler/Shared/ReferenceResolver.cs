using Microsoft.CodeAnalysis;

namespace MinuteOS.Transpiler;

/// <summary>
/// Resolves metadata references for building a semantic compilation:
/// the full base class library plus any user-supplied reference assemblies.
/// </summary>
public static class ReferenceResolver
{
    // The BCL reference set never changes within a process, so resolve it once.
    private static readonly Lazy<IReadOnlyList<MetadataReference>> s_baseReferences =
        new(LoadBaseClassLibrary);

    /// <summary>
    /// Returns the BCL references plus the given user assemblies.
    /// Throws <see cref="FileNotFoundException"/> if a user assembly does not exist.
    /// </summary>
    public static IReadOnlyList<MetadataReference> Resolve(IEnumerable<string>? extraAssemblyPaths)
    {
        var refs = new List<MetadataReference>(s_baseReferences.Value);

        if (extraAssemblyPaths != null)
        {
            foreach (var path in extraAssemblyPaths)
            {
                var full = Path.GetFullPath(path);
                if (!File.Exists(full))
                    throw new FileNotFoundException($"Reference assembly not found: {full}");
                refs.Add(MetadataReference.CreateFromFile(full));
            }
        }

        return refs;
    }

    private static IReadOnlyList<MetadataReference> LoadBaseClassLibrary()
    {
        // Embedded BCL reference assemblies first (see the csproj): deterministic
        // across hosts, and the only option under NativeAOT where there are no
        // file-backed assemblies and no TRUSTED_PLATFORM_ASSEMBLIES.
        var refs = LoadEmbedded();
        if (refs.Count > 0)
            return refs;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (!string.IsNullOrEmpty(tpa))
        {
            foreach (var path in tpa.Split(Path.PathSeparator))
            {
                if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(path)
                    && seen.Add(Path.GetFileName(path)))
                {
                    refs.Add(MetadataReference.CreateFromFile(path));
                }
            }
        }

        return refs;
    }

    private static List<MetadataReference> LoadEmbedded()
    {
        var refs = new List<MetadataReference>();
        var assembly = typeof(ReferenceResolver).Assembly;
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith("bclref/", StringComparison.Ordinal))
                continue;
            using var stream = assembly.GetManifestResourceStream(name)!;
            refs.Add(MetadataReference.CreateFromStream(stream, filePath: name));
        }
        return refs;
    }
}
