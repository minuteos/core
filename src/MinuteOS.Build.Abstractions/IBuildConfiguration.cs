namespace MinuteOS.Build;

/// <summary>
/// The resolved build configuration a step reads: names, the output layout, source
/// discovery roots, the precompiled header, and the settings bag. The concrete
/// resolution (parsing project/target/component metadata) lives in MinuteOS.Build;
/// steps depend only on this contract.
/// </summary>
public interface IBuildConfiguration
{
    /// <summary>Configuration name (e.g. "host", "qemu").</summary>
    string Name { get; }

    /// <summary>Build config: Debug / Release / Trace.</summary>
    string Config { get; }

    /// <summary>The project root directory.</summary>
    string ProjectRoot { get; }

    /// <summary>The primary source directory (usually the project's src/).</summary>
    string SourceDir { get; }

    /// <summary>Root output dir for this configuration (out/&lt;name&gt;/...).</summary>
    string OutputRoot { get; }

    /// <summary>Where object files are written.</summary>
    string ObjectDir { get; }

    /// <summary>The output artifact name (without extension).</summary>
    string OutputName { get; }

    /// <summary>The primary linked output path (e.g. out/&lt;name&gt;/app.elf).</summary>
    string PrimaryOutput { get; }

    /// <summary>The primary output extension (.elf, .axf, ...).</summary>
    string PrimaryExt { get; }

    /// <summary>The precompiled header source, if any.</summary>
    string? Pch { get; }

    /// <summary>Where the compiled PCH (.gch) is written.</summary>
    string PchGchFile { get; }

    /// <summary>The <c>-include</c> base for the PCH.</summary>
    string PchIncludeBase { get; }

    /// <summary>Directories scanned for native (C/C++) sources.</summary>
    IReadOnlyList<string> SourceDirs { get; }

    /// <summary>C# source roots for the whole-program transpile. Each root is
    /// scanned recursively; a <c>targets/&lt;t&gt;/</c> subtree directly under a root
    /// is included only when <c>t</c> is an active target (see <see cref="Targets"/>).
    /// EmitPrefix prepends the emitted relative path, so a component's sources
    /// land under <c>&lt;ns&gt;/&lt;component&gt;/…</c>.</summary>
    IReadOnlyList<CsSourceRoot> CsSourceRoots { get; }

    /// <summary>Active target names (the resolved chain), for target-subtree
    /// filtering and diagnostics.</summary>
    IReadOnlyList<string> Targets { get; }

    /// <summary>Resolved target directories (most-specific first).</summary>
    IReadOnlyList<string> TargetDirs { get; }

    /// <summary>Resolved component directories.</summary>
    IReadOnlyList<string> ComponentDirs { get; }

    /// <summary>The aggregated, toolchain-agnostic settings bag.</summary>
    Settings Settings { get; }
}

/// <summary>One C# source root of the whole-program compilation: a directory
/// scanned recursively, and the prefix its files' emitted paths carry (a
/// component's name + '/', or "" for the project's own sources).</summary>
public readonly record struct CsSourceRoot(string Dir, string EmitPrefix);
