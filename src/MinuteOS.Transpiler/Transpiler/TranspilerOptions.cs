
namespace MinuteOS.Transpiler;

public record TranspilerOptions
{
    public bool HeaderOnly { get; set; }

    /// <summary>Emit #line directives so C++ diagnostics and debug info map back to
    /// the C# source (default on).</summary>
    public bool LineDirectives { get; set; } = true;

    /// <summary>Split compound expressions into one-primitive-per-statement plain-local
    /// temps so a debugger can single-step partial expression evaluation. Off by default;
    /// the optimizer folds the temps back, so -Os output is unchanged (see the pre-flight).</summary>
    public bool DebugLines { get; set; }
    public string? RootNamespace { get; set; }
    public TypeMap TypeMap { get; set; } = TypeMap.CreateDefault();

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
}
