namespace MinuteOS.Transpiler;

/// <summary>
/// Compiler-family-specific spellings the emitter needs. Attribute syntax
/// differs between toolchains (GNU <c>__attribute__((...))</c> vs, e.g., MSVC
/// <c>__declspec</c>/<c>__forceinline</c>), so the emitter asks a backend
/// rather than hardcoding one dialect. GNU (gcc/clang) is the default and the
/// only concrete backend today; the seam lets a non-GNU backend supply
/// different syntax without touching the emitter.
/// </summary>
public abstract class CppBackend
{
    /// <summary>The GNU backend (gcc/clang) - the default target family.</summary>
    public static CppBackend Default { get; } = new GnuCppBackend();

    /// <summary>Resolves a backend by name (case-insensitive); null/empty → default.</summary>
    public static CppBackend Resolve(string? name) => (name ?? "").ToLowerInvariant() switch
    {
        "" or "gnu" or "gcc" or "clang" => Default,
        _ => throw new TranspileException($"Unknown C++ backend '{name}' (known: gnu)"),
    };

    /// <summary>The backend's name (for diagnostics).</summary>
    public abstract string Name { get; }

    /// <summary>Declaration prefix forcing a function to be inlined; includes the
    /// <c>inline</c> keyword. Emitted for <c>[Inline]</c> members.</summary>
    public abstract string AlwaysInline { get; }

    /// <summary>Definition-placement prefix combining any of used / weak / a named
    /// linker section, or <c>""</c> when none apply. Emitted for
    /// <c>[Used]</c>/<c>[Weak]</c>/<c>[Section]</c> and the generated vector table.</summary>
    public abstract string Placement(bool used, bool weak, string? section);

    /// <summary>Statement-attribute prefix guaranteeing the following
    /// <c>return f(...)</c> is compiled as a tail call at any optimization
    /// level. Emitted on every state transition - the split emission's loop
    /// safety must not depend on the optimizer.</summary>
    public abstract string MustTail { get; }
}

file sealed class GnuCppBackend : CppBackend
{
    public override string Name => "gnu";

    public override string AlwaysInline => "__attribute__((always_inline, artificial)) inline ";

    public override string Placement(bool used, bool weak, string? section)
    {
        var parts = new List<string>(3);
        if (used) parts.Add("used");
        if (weak) parts.Add("weak");
        if (section != null) parts.Add($"section(\"{section}\")");
        return parts.Count == 0 ? "" : $"__attribute__(({string.Join(", ", parts)})) ";
    }

    // Both namespaces in one specifier: clang (13+) enforces clang::musttail,
    // gcc (15+) enforces gnu::musttail, and each ignores the other's - older
    // toolchains warn-and-ignore (the generated preamble suppresses the noise),
    // degrading to optimizer-provided tail calls until upgraded.
    public override string MustTail => "[[clang::musttail, gnu::musttail]]";
}
