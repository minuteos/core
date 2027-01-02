using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

public readonly record struct SourceFile(string RelativePath, string Source);

/// <summary>
/// The DRIVER: sequences the compiler phases and nothing else - the Roslyn
/// front end (parse, compile, fail-hard gate, the injected dialect surface),
/// the whole-program middle end (ThrowAnalyzer), the per-body middle end
/// (BodyIrBuilder over every out-of-line body), and then the back end
/// (CppEmitter - the single backend-aware seam; the back end is consulted
/// before that only for emit policy, as syntax nodes). It contains no target
/// logic of its own.
/// </summary>
public partial class TranspilerDriver
{
    private readonly TranspilerOptions _options;

    public TranspilerDriver(TranspilerOptions options)
    {
        // Options are snapshotted at construction over a PRIVATE deep copy of the
        // TypeMap: the caller's map is never mutated (it may be shared or reused),
        // and later mutations to the caller's options are consistently not seen.
        var map = options.TypeMap.Clone();
        // The ABI-type include mappings (async_res_t/mono_t/AsyncFrame) follow the
        // chosen async ABI header - a C#-first tree supplies its own floor.
        foreach (var key in map.Includes
                     .Where(kv => kv.Value == "kernel/async.h").Select(kv => kv.Key).ToList())
            map.Includes[key] = options.AsyncAbiInclude;
        _options = options with { TypeMap = map };
    }

    /// <summary>Single-file convenience used mainly by tests. Returns the file's own
    /// result; whole-program units ([Init]/[Handler]) need the batch overload.</summary>
    public TranspileResult Transpile(string source, string relativePath)
        => Transpile(new[] { new SourceFile(relativePath, source) })[0];

    /// <summary>
    /// Transpiles all input files as one compilation so cross-file symbols resolve.
    /// Builds a real semantic model and fails hard if the input does not compile
    /// (e.g. a referenced type is missing) - it never falls back to guessing.
    /// </summary>
    // Injected so [Constexpr]/[Inline] resolve under the fail-hard semantic check.
    // The global using lets source use them unqualified; this tree is never emitted.
    private const string AttributesSource = """
        global using MinuteOS.Attributes;
        namespace MinuteOS.Attributes
        {
            [System.AttributeUsage(System.AttributeTargets.Method | System.AttributeTargets.Constructor | System.AttributeTargets.Property | System.AttributeTargets.Field)]
            internal sealed class ConstexprAttribute : System.Attribute { }
            [System.AttributeUsage(System.AttributeTargets.Method | System.AttributeTargets.Constructor | System.AttributeTargets.Property)]
            internal sealed class InlineAttribute : System.Attribute { }
            [System.AttributeUsage(System.AttributeTargets.Method | System.AttributeTargets.Property)]
            internal sealed class ConstAttribute : System.Attribute { }
            [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Struct, AllowMultiple = true)]
            internal sealed class FriendAttribute : System.Attribute { public FriendAttribute(System.Type type) { } }
            // Escape hatch: emit a static method as a C++ operator C# cannot overload (||, &&, ...).
            [System.AttributeUsage(System.AttributeTargets.Method)]
            internal sealed class OperatorAttribute : System.Attribute { public OperatorAttribute(string symbol) { } }
            // A static method emitted as a free extern "C" function whose symbol is
            // the C# method name verbatim - the linker-facing surface (libc entry
            // points, __aeabi_ helpers) authored in the dialect.
            [System.AttributeUsage(System.AttributeTargets.Method)]
            internal sealed class ExternCAttribute : System.Attribute { }
            // Marks a native async_once (AsyncFrame& ABI); generated reference
            // assemblies define their own copy - hand-written stubs use this one.
            [System.AttributeUsage(System.AttributeTargets.Method)]
            internal sealed class AsyncOnceAttribute : System.Attribute { }
            // C# cannot express pointer-to-const; marks a parameter as const T*.
            [System.AttributeUsage(System.AttributeTargets.Parameter)]
            internal sealed class ConstPointerAttribute : System.Attribute { }
            // Static ownership (docs/memory.md Tier 1): the return, parameter, or
            // field takes ownership of the pointer - the caller's alias is dead
            // after the handoff, and the value's release obligation moves here.
            [System.AttributeUsage(System.AttributeTargets.Method | System.AttributeTargets.ReturnValue
                | System.AttributeTargets.Parameter | System.AttributeTargets.Field)]
            internal sealed class OwnedAttribute : System.Attribute { }
            // Tier 2 (docs/gc.md): the class opts into the collector - its instances
            // live in the collected arena, may be freely shared, and are reclaimed by
            // tracing; the domain-closing fences apply (OwnedContract.ValidateCollected).
            [System.AttributeUsage(System.AttributeTargets.Class)]
            internal sealed class CollectedAttribute : System.Attribute { }
            // The class keeps the dialect's first object model: `T` is a value and `T?` a raw
            // pointer the program manages. Unmarked, a class is a reference class (docs/byref.md).
            [System.AttributeUsage(System.AttributeTargets.Class, AllowMultiple = true)]   // once per partial part
            internal sealed class ByValAttribute : System.Attribute { }
            // Pins the emitted C++ type of a parameter (async methods cannot take
            // pointer parameters in C#; they travel as nint, emitted as the pointer).
            [System.AttributeUsage(System.AttributeTargets.Parameter)]
            internal sealed class CppTypeAttribute : System.Attribute { public CppTypeAttribute(string type) { } }
            // A small value class returned from out-of-line methods in registers
            // (registers instead of sret); the transpiler generates the impl/wrapper
            // split that minuteOS code writes by hand.
            [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Struct)]
            internal sealed class PackedAttribute : System.Attribute { public PackedAttribute(int words = 2) { } }
            // Reference a member or type by an exact C++ name (a native macro/typedef/global).
            [System.AttributeUsage(System.AttributeTargets.Method | System.AttributeTargets.Property
                | System.AttributeTargets.Field | System.AttributeTargets.Class
                | System.AttributeTargets.Struct | System.AttributeTargets.Enum)]
            internal sealed class CppNameAttribute : System.Attribute { public CppNameAttribute(string name) { } }
            // The C++ header a [CppName] entity lives in; added to the includes of
            // every generated header that references the entity.
            [System.AttributeUsage(System.AttributeTargets.Method | System.AttributeTargets.Property
                | System.AttributeTargets.Field | System.AttributeTargets.Class
                | System.AttributeTargets.Struct | System.AttributeTargets.Enum)]
            internal sealed class IncludeAttribute : System.Attribute { public IncludeAttribute(string path) { } }
            // A C#-only structural constraint for generic type parameters: gives the
            // C# compiler the member surface a C++ template duck-types. Never emitted;
            // member accesses through it stay direct (use [CppName] to pin field names).
            [System.AttributeUsage(System.AttributeTargets.Interface)]
            internal sealed class StructuralAttribute : System.Attribute { }
            // A kernel exception type: emits DECLARE_EXCEPTION in the header and
            // DEFINE_EXCEPTION in the .cpp; `throw new T(value)` in async methods
            // becomes the exception-carrying async result.
            [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Struct)]
            internal sealed class ExceptionAttribute : System.Attribute { }
            // A memory-mapped peripheral: after the class, emits the accessor macro
            // `#undef NAME` / `#define NAME CM_PERIPHERAL(Class, Base)` (from lib-arm),
            // so `NAME->reg` resolves to the typed peripheral at the fixed base
            // address. `base` is a raw C++ address expression (e.g. "RTC_BASE").
            [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Struct,
                AllowMultiple = true)]
            internal sealed class PeripheralAttribute : System.Attribute
            {
                public PeripheralAttribute(string name, string @base) { }
            }
            // A value class whose instance data fields overlay each other: they emit
            // inside an anonymous `union { ... }`. A contiguous run of [Bitfield]
            // fields packs into an anonymous `struct { ... }` (one union alternative);
            // every other field is a direct alternative. C# has no unions - the fields
            // are laid out normally for the compiler; only the emission overlays them.
            [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Struct)]
            internal sealed class UnionAttribute : System.Attribute { }
            // A field emitted as a C bitfield `type name : bits`.
            [System.AttributeUsage(System.AttributeTargets.Field)]
            internal sealed class BitfieldAttribute : System.Attribute { public BitfieldAttribute(int bits) { } }
            // A member emitted inside `#if <macro>` / `#endif` - present only when the
            // native macro (e.g. a CMSIS GPIOx_BASE) is defined for the target part.
            [System.AttributeUsage(System.AttributeTargets.Method | System.AttributeTargets.Property
                | System.AttributeTargets.Field)]
            internal sealed class IfDefinedAttribute : System.Attribute { public IfDefinedAttribute(string macro) { } }
            // Emits `#define NAME BODY` after the type (an accessor alias / convenience
            // macro C++ needs but C# cannot express). Repeatable.
            [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Struct
                | System.AttributeTargets.Enum, AllowMultiple = true)]
            internal sealed class CppMacroAttribute : System.Attribute { public CppMacroAttribute(string name, string body, string ifDefined = null) { } }
            // An ALWAYS_INLINE method whose definition is deferred to after every type
            // in the file: it is declared in-class but defined below, where a type it
            // dereferences (e.g. a sibling class it holds a pointer to) is complete.
            [System.AttributeUsage(System.AttributeTargets.Method)]
            internal sealed class DeferInlineAttribute : System.Attribute { }
            // Whole-program exception/interrupt vector registration: [Handler(slot)]
            // static methods are collected into one generated flash vector table
            // (slot 0 = initial SP, slot 1 = reset) with direct entries - no RAM
            // table, no dispatch trampoline, no asm. Unregistered slots fall to a
            // generated spin handler. Hand-maintaining a full table is miserable in
            // C++ (hence 1.x's RAM table + IPSR trampoline); generated code doesn't care.
            [System.AttributeUsage(System.AttributeTargets.Method)]
            internal sealed class HandlerAttribute : System.Attribute { public HandlerAttribute(int slot) { } }

            //! Marks an async method for the WORKER lowering: the body runs
            //! linearly on its own stack (no state machine - the stack is the
            //! frame); awaits become call + yield through the context switch.
            [System.AttributeUsage(System.AttributeTargets.Method)]
            internal sealed class WorkerAttribute : System.Attribute { }
            // Whole-program init registration: [Init] static methods are collected
            // across the entire compilation into one generated minuteos_init() that
            // calls them directly, in ascending order (ties broken by type/method
            // name - deterministic). Replaces the C++ linker-section registries
            // (.rospec.hwinit.fn pointer arrays) and __init_array walking: no
            // tables, no indirection, just direct (inlinable) calls the transpiler
            // can see because it sees the whole program.
            [System.AttributeUsage(System.AttributeTargets.Method)]
            internal sealed class InitAttribute : System.Attribute { public InitAttribute(int order = 0) { } }
            // Linker placement (startup code authored in C#): the definition gets
            // __attribute__((section("..."))) - e.g. the vector table in .isr_vector.
            [System.AttributeUsage(System.AttributeTargets.Field | System.AttributeTargets.Method)]
            internal sealed class SectionAttribute : System.Attribute { public SectionAttribute(string name) { } }
            // __attribute__((used)): keep the symbol against --gc-sections/LTO even
            // when nothing in the program references it (vector table, init arrays).
            [System.AttributeUsage(System.AttributeTargets.Field | System.AttributeTargets.Method)]
            internal sealed class UsedAttribute : System.Attribute { }
            // __attribute__((weak)): an overridable default definition (handlers).
            [System.AttributeUsage(System.AttributeTargets.Field | System.AttributeTargets.Method)]
            internal sealed class WeakAttribute : System.Attribute { }
            // A register field view: a [CppName("uint32_t")] struct whose properties
            // name the fields of one hardware register. The argument is the CMSIS
            // define prefix; member F lowers through <prefix>_F_Pos / <prefix>_F_Msk:
            //   reg = new() { F = v }   -> reg = (v << Pos & Msk) | ...   (one write)
            //   reg = reg with { F = v }-> MODMASK(reg, Msk|..., vals)    (one RMW)
            //   reg.F = v / reg.F       -> single-field MODMASK / masked extract
            [System.AttributeUsage(System.AttributeTargets.Struct)]
            internal sealed class RegisterFieldsAttribute : System.Attribute { public RegisterFieldsAttribute(string prefix) { } }
        }
        """;

    // The standard async surface: suspend intrinsics (delays/sleeps/yield, matched
    // via TypeMap.SuspendIntrinsics) and the masked-wait family (async_once natives
    // from kernel/async.h; the C++ Timeout parameter defaults when omitted here).
    private const string AsyncSurfaceSource = """
        using System.Threading.Tasks;
        using MinuteOS.Attributes;
        namespace MinuteOS;

        // The native ::Timeout value type (kernel/Timeout.h); construction goes
        // through its constexpr factories.
        [CppName("::Timeout"), Include("kernel/async.h")]
        public readonly struct Timeout
        {
            [CppName("::Timeout::Milliseconds")] public static Timeout Ms(uint ms) => default;
            [CppName("::Timeout::Seconds")] public static Timeout Sec(uint sec) => default;
            [CppName("::Timeout::Ticks")] public static Timeout Ticks(uint ticks) => default;
            [CppName("::Timeout::Absolute")] public static Timeout Absolute(uint instant) => default;
            [CppName("::Timeout::Infinite()")] public static Timeout Infinite => default;
        }

        public static class Async
        {
            public static Task DelayMs(uint ms) => default!;
            public static Task DelaySec(uint sec) => default!;
            public static Task DelayTicks(uint ticks) => default!;
            public static Task DelayUntil(uint instant) => default!;
            public static Task SleepMs(uint ms) => default!;
            public static Task SleepSec(uint sec) => default!;
            public static Task SleepTicks(uint ticks) => default!;
            public static Task SleepUntil(uint instant) => default!;
            public static Task DelayTimeout(Timeout timeout) => default!;
            public static Task SleepTimeout(Timeout timeout) => default!;
            public static Task Yield() => default!;

            [AsyncOnce][CppName("WaitMask")] public static Task<bool> WaitMask<TReg, TMask, TExpect>(ref TReg reg, TMask mask, TExpect expect) where TReg : unmanaged => default!;
            [AsyncOnce][CppName("WaitMaskNot")] public static Task<bool> WaitMaskNot<TReg, TMask, TExpect>(ref TReg reg, TMask mask, TExpect expect) where TReg : unmanaged => default!;
            [AsyncOnce][CppName("AcquireMask")] public static Task<bool> AcquireMask<TReg, TMask>(ref TReg reg, TMask mask) where TReg : unmanaged => default!;
            [AsyncOnce][CppName("AcquireMaskZero")] public static Task<bool> AcquireMaskZero<TReg, TMask>(ref TReg reg, TMask mask) where TReg : unmanaged => default!;
            [AsyncOnce][CppName("WaitSignal")] public static Task<bool> WaitSignal<TSig>(ref TSig signal) where TSig : unmanaged => default!;
            [AsyncOnce][CppName("WaitSignalOff")] public static Task<bool> WaitSignalOff<TSig>(ref TSig signal) where TSig : unmanaged => default!;

            // timeout-carrying overloads (a mask wait resolves to false on timeout)
            [AsyncOnce][CppName("WaitMask")] public static Task<bool> WaitMask<TReg, TMask, TExpect>(ref TReg reg, TMask mask, TExpect expect, Timeout timeout) where TReg : unmanaged => default!;
            [AsyncOnce][CppName("WaitMaskNot")] public static Task<bool> WaitMaskNot<TReg, TMask, TExpect>(ref TReg reg, TMask mask, TExpect expect, Timeout timeout) where TReg : unmanaged => default!;
            [AsyncOnce][CppName("AcquireMask")] public static Task<bool> AcquireMask<TReg, TMask>(ref TReg reg, TMask mask, Timeout timeout) where TReg : unmanaged => default!;
            [AsyncOnce][CppName("AcquireMaskZero")] public static Task<bool> AcquireMaskZero<TReg, TMask>(ref TReg reg, TMask mask, Timeout timeout) where TReg : unmanaged => default!;
            [AsyncOnce][CppName("WaitSignal")] public static Task<bool> WaitSignal<TSig>(ref TSig signal, Timeout timeout) where TSig : unmanaged => default!;
            [AsyncOnce][CppName("WaitSignalOff")] public static Task<bool> WaitSignalOff<TSig>(ref TSig signal, Timeout timeout) where TSig : unmanaged => default!;

            // pointer registers (pointers cannot be generic type arguments)
            [AsyncOnce][CppName("WaitMask")] public static unsafe Task<bool> WaitMask(ref byte* reg, nuint mask, nuint expect) => default!;
            [AsyncOnce][CppName("WaitMaskNot")] public static unsafe Task<bool> WaitMaskNot(ref byte* reg, nuint mask, nuint expect) => default!;
        }

        //! Spawning kernel tasks from ported code: Run(obj, Method) emits
        //! _drTaskRun(obj, Method[, args]) - the method argument must be a
        //! method group on obj's type; the spawn binds the call synchronously.
        public static class KernelTask
        {
            public static void Run<T>(T? obj, System.Func<System.Threading.Tasks.Task> method) where T : class { }
            public static void Run<T, A>(T? obj, System.Func<A, System.Threading.Tasks.Task> method, A arg) where T : class { }
            public static void Run<T, A, B>(T? obj, System.Func<A, B, System.Threading.Tasks.Task> method, A a, B b) where T : class { }
        }
        """;

    // The typed-pointer casts the T? = T* contract cannot express in C# syntax:
    // untyped memory <-> class pointer, in both directions.
    private const string PtrSurfaceSource = """
        namespace MinuteOS;
        public static unsafe class Ptr
        {
            //! Views untyped memory as a T* (emits `(T*)p`)
            public static T? Cast<T>(void* p) where T : class => default;
            //! The raw address a T? holds (emits the pointer expression itself)
            public static void* Of<T>(T? r) where T : class => default;
            //! Placement construction: emits new (mem) T(args...)
            public static T? Construct<T>(void* mem) where T : class => (T?)System.Activator.CreateInstance(typeof(T));
            public static T? Construct<T, A>(void* mem, A a) where T : class => default;
            public static T? Construct<T, A, B>(void* mem, A a, B b) where T : class => default;
            public static T? Construct<T, A, B, C>(void* mem, A a, B b, C c) where T : class => default;
        }

        public static class Own
        {
            //! What a slot holds, as an owner, leaving the slot empty (docs/handoff.md)
            [MinuteOS.Attributes.Owned][MinuteOS.Attributes.CppName("::_own_take")]
            public static T? Take<T>(ref T? slot) where T : class { T? held = slot; slot = null; return held; }
        }

        //! The C varargs surface: a ported function can *consume* a va_list
        //! passed in from a native va_call site (C# cannot create one).
        [MinuteOS.Attributes.CppName("va_list")]
        public struct VaList { }

        public static unsafe class Va
        {
            //! Emits va_arg(va, T)
            public static T Arg<T>(ref VaList va) => default!;
            //! Emits va_arg(va, T*) (pointers cannot be generic type arguments)
            public static T* Ptr<T>(ref VaList va) where T : unmanaged => default;
            //! Emits va_copy(dst, src)
            public static void Copy(out VaList dst, VaList src) => dst = default;
            //! Emits va_end(va)
            public static void End(ref VaList va) { }
        }
        """;

    internal (CSharpCompilation Program, List<SyntaxTree> Trees) Compile(IReadOnlyList<SourceFile> files)
    {
        // C# 14 is the minimum target - the dialect uses its extension blocks
        // (base/ByteSpan.cs) and pins the version so newer previews don't leak in.
        var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp14,
            preprocessorSymbols: _options.PreprocessorSymbols);
        var trees = files
            .Select(f => CSharpSyntaxTree.ParseText(f.Source, parseOptions, path: f.RelativePath))
            .ToList();

        var parseErrors = trees
            .SelectMany(t => t.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        if (parseErrors.Count > 0)
            throw new TranspileException(FormatDiagnostics("Parse errors", parseErrors));

        var references = ReferenceResolver.Resolve(_options.ReferencePaths);
        var attributesTree = CSharpSyntaxTree.ParseText(AttributesSource, parseOptions, path: "__minuteos_attributes.cs");
        // the surface's [Include] follows the chosen ABI header, as the map's entries do
        var asyncTree = CSharpSyntaxTree.ParseText(AsyncSurfaceSource.Replace("kernel/async.h", _options.AsyncAbiInclude), parseOptions, path: "__minuteos_async.cs");
        var ptrTree = CSharpSyntaxTree.ParseText(PtrSurfaceSource, parseOptions, path: "__minuteos_ptr.cs");
        var compilation = CSharpCompilation.Create(
            "transpiler-input",
            trees.Append(attributesTree).Append(asyncTree).Append(ptrTree),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true,
                nullableContextOptions: NullableContextOptions.Enable));

        // Hard requirement: the input must fully resolve. A missing reference
        // surfaces here as an error and aborts transpilation.
        var errors = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        if (errors.Count > 0)
            throw new TranspileException(FormatDiagnostics(
                "C# did not compile - cannot transpile without full semantic resolution", errors));
        // once C# has judged the source as written: from here on a parenthesized target is the target
        for (int i = 0; i < trees.Count; i++)
        {
            if (new Targets().Visit(trees[i].GetRoot()) is not { } bare || bare == trees[i].GetRoot()) continue;
            var tree = trees[i].WithRootAndOptions(bare, trees[i].Options);
            compilation = compilation.ReplaceSyntaxTree(trees[i], tree);
            trees[i] = tree;
        }
        return (compilation, trees);
    }

    public IReadOnlyList<TranspileResult> Transpile(IReadOnlyList<SourceFile> files)
    {
        var (compilation, trees) = Compile(files);

        // ahead of every check: one that reads a type these forms declare would answer for them
        foreach (var node in trees.SelectMany(t => t.GetRoot().DescendantNodes()))
            switch (node)
            {
                case RecordDeclarationSyntax or DelegateDeclarationSyntax or DestructorDeclarationSyntax:
                    throw new TranspileException($"member kind '{node.Kind()}' is not supported at {node.GetLocation().GetLineSpan()}");
                case (ClassDeclarationSyntax or StructDeclarationSyntax) and TypeDeclarationSyntax { ParameterList: { } primary } type:
                    throw new TranspileException(
                        $"primary constructor of `{type.Identifier.Text}` at {primary.GetLocation().GetLineSpan()} is not supported - "
                        + "declare the constructor and the fields it fills");
            }

        // ahead of the rewrite: ObjectModel reads the operator declarations it turns into methods, and a location must be the source's
        foreach (var tree in trees)
        {
            ObjectModel.Validate(compilation.GetSemanticModel(tree), tree.GetRoot());
            Receivers.Validate(compilation.GetSemanticModel(tree), tree.GetRoot());
            AsyncClassifier.ValidateTimeouts(compilation.GetSemanticModel(tree), tree.GetRoot());
            AsyncClassifier.ValidateTasks(compilation.GetSemanticModel(tree), tree.GetRoot(), _options);
            Closures.Validate(compilation.GetSemanticModel(tree), tree.GetRoot());
        }
        compilation = BoundNames.Lower(compilation, trees);

        // Whole-program middle end: the can-throw closure lets await sites
        // whose callee can never throw skip propagation checks.
        var throwAnalysis = ThrowAnalyzer.Build(compilation, _options);

        // Per-body middle end: every body of the program lowers into its
        // analyzed BodyIr before any emission starts - scoped by front-end
        // facts alone (MiddleEnd.BuildAll); the back end is not consulted.
        // DUMP_IR=1 dumps each analyzed IR here, before a character of C++ exists.
        var middleEnd = new MiddleEnd(compilation, _options, throwAnalysis);

        // The back-end seam: the only backend-aware line in the driver.
        // Swapping the target means swapping this construction.
        var backEnd = new CppEmitter(_options, files, throwAnalysis) { MiddleEnd = middleEnd };

        bool collected = OwnedContract.HasCollectedTypes(compilation);
        // The collector's interrupt fence: collections run with interrupts
        // enabled, so no code reachable from a [Handler] may move a collected
        // pointer (docs/gc.md).
        if (collected) InterruptContract.Validate(compilation);
        CppNames.Validate(compilation);
        foreach (var tree in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            CppNames.ValidateSpelling(model, tree.GetRoot());
            CppOverloads.Validate(model, tree.GetRoot());
            Held.Validate(model, tree.GetRoot());
            Lists.Validate(model, tree.GetRoot());
            CppConstructors.Validate(model, tree.GetRoot());
        }
        for (int i = 0; i < files.Count; i++)
            OwnedContract.ValidateInlineMembers(compilation.GetSemanticModel(trees[i]), trees[i].GetCompilationUnitRoot(), middleEnd.Escapes);
        for (int i = 0; i < files.Count; i++)
        {
            var model = compilation.GetSemanticModel(trees[i]);
            // The [Collected] fences (docs/gc.md) go first: the collected domain
            // closes at the declarations, so the root walk's base-pointer premise
            // holds - and an [Owned] pin on a collected type is a domain error
            // before it is an ownership one. A program without collected types
            // has nothing to fence and skips the walk.
            if (collected) OwnedContract.ValidateCollected(model, trees[i].GetCompilationUnitRoot());
            // The [Owned] producer and field contracts hold program-wide before
            // any body builds - a consumer's placed release (and the recursive
            // teardown it emits) relies on them (docs/memory.md).
            OwnedContract.ValidateProducers(model, trees[i].GetCompilationUnitRoot(), middleEnd.OwnsReturn);
            OwnedContract.ValidateOwnedFields(model, trees[i].GetCompilationUnitRoot(), middleEnd.Escapes, middleEnd.OwnsReturn, middleEnd.OwnsNothing);
            OwnedContract.ValidateOwnedParams(model, trees[i].GetCompilationUnitRoot(), middleEnd.OwnsReturn, middleEnd.OwnsNothing);
            middleEnd.BuildAll(trees[i].GetCompilationUnitRoot());
            Views.Validate(model, trees[i].GetCompilationUnitRoot(), middleEnd.OwnsReturn);
            SlotBorrows.Validate(model, trees[i].GetCompilationUnitRoot(), middleEnd);
            Constexpr.Validate(model, trees[i].GetCompilationUnitRoot());
            backEnd.AttachBodies(i, model);
        }

        // Back end: emission consumes the analyzed bodies.
        var results = new List<TranspileResult>(files.Count);
        for (int i = 0; i < files.Count; i++)
            results.Add(backEnd.EmitFile(i, compilation.GetSemanticModel(trees[i]), trees[i].GetCompilationUnitRoot()));
        results.AddRange(backEnd.EmitWholeProgramUnits(compilation, trees));

        return results;
    }



    internal static string FormatDiagnostics(string header, IReadOnlyList<Diagnostic> diagnostics)
    {
        var lines = diagnostics
            .Take(20)
            .Select(d => $"  {d.Location.GetLineSpan()}: {d.Id}: {d.GetMessage()}");
        var text = $"{header}:\n{string.Join("\n", lines)}";
        if (diagnostics.Count > 20)
            text += $"\n  ... and {diagnostics.Count - 20} more";
        return text;
    }
}
