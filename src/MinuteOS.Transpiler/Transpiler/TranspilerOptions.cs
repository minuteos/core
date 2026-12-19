
namespace MinuteOS.Transpiler;

public record TranspilerOptions
{
    public bool HeaderOnly { get; set; }

    /// <summary>Emit #line directives so C++ diagnostics and debug info map back to
    /// the C# source (default on).</summary>
    public bool LineDirectives { get; set; } = true;
    public string? RootNamespace { get; set; }
    public TypeMap TypeMap { get; set; } = TypeMap.CreateDefault();

    /// <summary>The compiler backend whose attribute syntax the emitter uses
    /// (gcc/clang share the GNU default; a non-GNU toolchain supplies its own).</summary>
    public CppBackend Backend { get; set; } = CppBackend.Default;

    /// <summary>The header emitted async code includes for the direct-resume runtime
    /// (frames, _dr* helpers, spawn). Default is the 1.x-interop runtime; a C#-first
    /// tree (minuteos2) points this at its own ABI floor.</summary>
    public string AsyncRuntimeInclude { get; set; } = "kernel/async_transpiled.h";

    /// <summary>The header emitted async *declarations* need (async_res_t/AsyncFrame
    /// types only). Split from the runtime include so generated headers stay light.</summary>
    public string AsyncAbiInclude { get; set; } = "kernel/async.h";

    /// <summary>The header [Worker] emission includes for the context switch
    /// (_wkEnter/_wkResume/_wkYield); target-owned, like the async includes.</summary>
    public string WorkerRuntimeInclude { get; set; } = "minuteos/worker.h";

    /// <summary>Paths to reference assemblies (e.g. the generated minuteOS reference .dll).</summary>
    public List<string> ReferencePaths { get; set; } = new();

    /// <summary>C# preprocessor symbols the source is parsed with, so <c>#if</c>/<c>#elif</c>
    /// select code. The driver feeds the build's component/target markers (<c>C&lt;name&gt;</c>,
    /// <c>T&lt;name&gt;</c>) and profile symbols (<c>DEBUG</c>/<c>TRACE</c>) here, so the same
    /// conditional-compilation vocabulary works in the dialect as in the native floor.</summary>
    public List<string> PreprocessorSymbols { get; set; } = new();

    /// <summary>Scratch-render every async body and compare its frame refs with the ones the
    /// walk recorded (the <c>CHECK_REFS</c> gate); a mismatch throws.</summary>
    public bool CheckRefs { get; set; } = Environment.GetEnvironmentVariable("CHECK_REFS") != null;
}
