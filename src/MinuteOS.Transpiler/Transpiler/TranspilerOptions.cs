
namespace MinuteOS.Transpiler;

public class TranspilerOptions
{
    public bool HeaderOnly { get; set; }

    /// <summary>Emit #line directives so C++ diagnostics and debug info map back to
    /// the C# source (default on).</summary>
    public bool LineDirectives { get; set; } = true;
    public string? RootNamespace { get; set; }
    public TypeMap TypeMap { get; set; } = TypeMap.CreateDefault();

    /// <summary>The base header every generated header includes first (the native
    /// prelude). Default is the 1.x-interop base; a C#-first tree points this at its
    /// own prelude (minuteos/defs.h).</summary>
    public string BaseInclude { get; set; } = "base/base.h";

    /// <summary>The header emitted async code includes for the direct-resume runtime
    /// (frames, _dr* helpers, spawn). Default is the 1.x-interop runtime; a C#-first
    /// tree (minuteos2) points this at its own ABI floor.</summary>
    public string AsyncRuntimeInclude { get; set; } = "kernel/async_transpiled.h";

    /// <summary>The header emitted async *declarations* need (async_res_t/AsyncFrame
    /// types only). Split from the runtime include so generated headers stay light.</summary>
    public string AsyncAbiInclude { get; set; } = "kernel/async.h";

    /// <summary>Emit each async state as its own static function on the frame struct:
    /// cont holds the state function pointer, transitions are tail calls, and there is
    /// no step thunk or spec resume. Requires a cont-resuming runtime (minuteos2's
    /// kernel); the default keeps the 1.x-interop switch state machine.</summary>
    public bool SplitAsyncStates { get; set; }

    /// <summary>Paths to reference assemblies (e.g. the generated minuteOS reference .dll).</summary>
    public List<string> ReferencePaths { get; set; } = new();

    /// <summary>C# preprocessor symbols the source is parsed with, so <c>#if</c>/<c>#elif</c>
    /// select code. The driver feeds the build's component/target markers (<c>C&lt;name&gt;</c>,
    /// <c>T&lt;name&gt;</c>) and profile symbols (<c>DEBUG</c>/<c>TRACE</c>) here, so the same
    /// conditional-compilation vocabulary works in the dialect as in the native floor.</summary>
    public List<string> PreprocessorSymbols { get; set; } = new();
}
