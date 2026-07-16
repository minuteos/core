namespace MinuteOS.Build;

/// <summary>
/// A resolved dependency source: a dependency is declared by NAME (versions
/// later); WHERE it comes from is a separate concern - the project's
/// <c>sources:</c> map (a future user-level sources file / registry layers
/// under it). Locator forms:
///
///   sources:
///     core: github:minuteos/core@main       # sparse fetch of the package root
///     lib-x: git:https://host/lib-x@v1.2    # any git URL
///     lib-y: ../shared/lib-y                # a directory (submodule/checkout)
///
/// A name with no locator is an implicit path dependency at ./&lt;name&gt;
/// (the submodule convention: `dependencies: [lib]` with a lib/ submodule).
/// </summary>
public sealed class DependencySource
{
    public required string Name { get; init; }
    public required DependencyKind Kind { get; init; }

    /// <summary>Path kind: the directory (relative to the project root, or absolute).</summary>
    public string? Path { get; init; }

    /// <summary>Git kind: the repository URL.</summary>
    public string? Url { get; init; }

    /// <summary>Git kind: commit SHA, branch, or tag (null = HEAD).</summary>
    public string? Ref { get; init; }

    /// <summary>
    /// True when <see cref="Ref"/> is an (abbreviated) commit SHA - immutable, so it
    /// is its own cache key and needs no resolution. Anything else (branch, tag) is
    /// mutable and resolved to a commit at restore time.
    /// </summary>
    public bool RefIsCommit =>
        Ref is { Length: >= 7 and <= 40 } r && r.All(Uri.IsHexDigit);

    /// <summary>Built-in default locators for well-known packages; a project's
    /// sources map (and, later, a user-level sources file) overrides them.</summary>
    public static readonly IReadOnlyDictionary<string, string> DefaultSources =
        new Dictionary<string, string> { ["core"] = "github:minuteos/core" };

    /// <summary>Resolves a declared package name: project sources map, then the
    /// built-in defaults, then an implicit ./&lt;name&gt; directory.</summary>
    public static DependencySource Resolve(string name, IReadOnlyDictionary<string, string>? sources)
    {
        var locator = sources?.GetValueOrDefault(name)
            ?? DefaultSources.GetValueOrDefault(name)
            ?? name;

        if (locator.StartsWith("github:", StringComparison.Ordinal))
        {
            var (spec, @ref) = SplitRef(locator["github:".Length..]);
            return new()
            {
                Name = name, Kind = DependencyKind.Git,
                Url = $"https://github.com/{spec}", Ref = @ref,
            };
        }

        if (locator.StartsWith("git:", StringComparison.Ordinal))
        {
            var (url, @ref) = SplitRef(locator["git:".Length..]);
            return new() { Name = name, Kind = DependencyKind.Git, Url = url, Ref = @ref };
        }

        return new() { Name = name, Kind = DependencyKind.Path, Path = locator };
    }

    /// <summary>Splits a trailing <c>@ref</c>. Only an '@' after the last '/' counts,
    /// so ssh-style URLs (git@host:...) survive intact.</summary>
    private static (string Spec, string? Ref) SplitRef(string spec)
    {
        var at = spec.LastIndexOf('@');
        return at > spec.LastIndexOf('/') ? (spec[..at], spec[(at + 1)..]) : (spec, null);
    }
}

public enum DependencyKind
{
    /// <summary>An existing directory (typically a submodule).</summary>
    Path,

    /// <summary>Fetched by sparse partial clone into the shared cache: only the
    /// package root (components/, targets/, root files) is downloaded.</summary>
    Git,
}
