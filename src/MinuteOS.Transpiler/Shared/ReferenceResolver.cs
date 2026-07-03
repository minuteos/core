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
        var refs = new List<MetadataReference>();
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

        if (refs.Count == 0)
        {
            // Fallback for trimmed/unusual hosts: at least reference the core assembly.
            refs.Add(MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        }

        return refs;
    }
}
