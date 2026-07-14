using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

public readonly record struct SourceFile(string RelativePath, string Source);

public class CSharpToCppTranspiler
{
    private readonly TranspilerOptions _options;

    public CSharpToCppTranspiler(TranspilerOptions options)
    {
        _options = options;
        // the ABI-type include mappings (async_res_t/mono_t/AsyncFrame) follow the
        // chosen async ABI header - a C#-first tree supplies its own floor
        foreach (var key in options.TypeMap.Includes
                     .Where(kv => kv.Value == "kernel/async.h").Select(kv => kv.Key).ToList())
            options.TypeMap.Includes[key] = options.AsyncAbiInclude;
    }

    /// <summary>Single-file convenience used mainly by tests.</summary>
    public TranspileResult Transpile(string source, string relativePath)
        => Transpile(new[] { new SourceFile(relativePath, source) }).Single();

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
            // Marks a native async_once (AsyncFrame& ABI); generated reference
            // assemblies define their own copy - hand-written stubs use this one.
            [System.AttributeUsage(System.AttributeTargets.Method)]
            internal sealed class AsyncOnceAttribute : System.Attribute { }
            // C# cannot express pointer-to-const; marks a parameter as const T*.
            [System.AttributeUsage(System.AttributeTargets.Parameter)]
            internal sealed class ConstPointerAttribute : System.Attribute { }
            // Pins the emitted C++ type of a parameter (async methods cannot take
            // pointer parameters in C#; they travel as nint, emitted as the pointer).
            [System.AttributeUsage(System.AttributeTargets.Parameter)]
            internal sealed class CppTypeAttribute : System.Attribute { public CppTypeAttribute(string type) { } }
            // A small value class returned from out-of-line methods via Packed<T>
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
        [CppName("::Timeout")]
        public readonly struct Timeout
        {
            [CppName("::Timeout::Milliseconds")] public static Timeout Ms(uint ms) => default;
            [CppName("::Timeout::Seconds")] public static Timeout Sec(uint sec) => default;
            [CppName("::Timeout::Ticks")] public static Timeout Ticks(uint ticks) => default;
            [CppName("::Timeout::Absolute")] public static Timeout Absolute(uint instant) => default;
            [CppName("::Timeout::Infinite")] public static Timeout Infinite => default;

            public Timeout MakeAbsolute() => default;
            public bool Elapsed() => default;
            public bool Pending() => default;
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
            //! Placement construction: emits new(mem) T(args...)
            public static T? Construct<T>(void* mem) where T : class => default;
            public static T? Construct<T, A>(void* mem, A a) where T : class => default;
            public static T? Construct<T, A, B>(void* mem, A a, B b) where T : class => default;
            public static T? Construct<T, A, B, C>(void* mem, A a, B b, C c) where T : class => default;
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

    public IReadOnlyList<TranspileResult> Transpile(IReadOnlyList<SourceFile> files)
    {
        var trees = files
            .Select(f => CSharpSyntaxTree.ParseText(f.Source, path: f.RelativePath))
            .ToList();

        var parseErrors = trees
            .SelectMany(t => t.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        if (parseErrors.Count > 0)
            throw new TranspileException(FormatDiagnostics("Parse errors", parseErrors));

        var references = ReferenceResolver.Resolve(_options.ReferencePaths);
        var attributesTree = CSharpSyntaxTree.ParseText(AttributesSource, path: "__minuteos_attributes.cs");
        var asyncTree = CSharpSyntaxTree.ParseText(AsyncSurfaceSource, path: "__minuteos_async.cs");
        var ptrTree = CSharpSyntaxTree.ParseText(PtrSurfaceSource, path: "__minuteos_ptr.cs");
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

        var typeMapper = new CppTypeMapper(_options.TypeMap);
        // The root namespace is the include-path root of the generated tree:
        // outputs land under <ns>/<dir>/ and are included as <ns/dir/File.h>,
        // which keeps ported headers from shadowing the originals.
        var prefix = _options.RootNamespace ?? "";
        var sourceHeaders = files.ToDictionary(
            f => f.RelativePath,
            f => Path.Combine(prefix, Path.ChangeExtension(f.RelativePath, ".h")).Replace('\\', '/'));
        var results = new List<TranspileResult>(files.Count);

        for (int i = 0; i < files.Count; i++)
        {
            var tree = trees[i];
            var model = compilation.GetSemanticModel(tree);
            var root = tree.GetCompilationUnitRoot();
            var baseName = Path.GetFileNameWithoutExtension(files[i].RelativePath);
            var dir = Path.GetDirectoryName(files[i].RelativePath) ?? "";

            var result = new TranspileResult();

            var headerPath = sourceHeaders[files[i].RelativePath];
            var headerGen = new CppHeaderGenerator(_options, typeMapper, model) { SourceHeaders = sourceHeaders };
            result.OutputFiles.Add(new OutputFile
            {
                RelativePath = Path.Combine(prefix, dir, baseName + ".h"),
                Content = headerGen.Generate(root, baseName),
            });

            if (!_options.HeaderOnly)
            {
                var implGen = new CppImplementationGenerator(_options, typeMapper, model);
                var implContent = implGen.Generate(root, baseName, headerPath);
                if (!string.IsNullOrWhiteSpace(implContent))
                {
                    result.OutputFiles.Add(new OutputFile
                    {
                        RelativePath = Path.Combine(prefix, dir, baseName + ".cpp"),
                        Content = implContent,
                    });
                }
            }

            results.Add(result);
        }

        // Whole-program [Init]/[Handler] collection: emitted only when something
        // registers, so single-file transpiles and plain programs are unaffected.
        if (GenerateInitUnit(compilation, trees, files, sourceHeaders, prefix) is TranspileResult init)
            results.Add(init);
        if (GenerateVectorUnit(compilation, trees, files, sourceHeaders, prefix) is TranspileResult vectors)
            results.Add(vectors);

        return results;
    }

    // Collects every [Handler(slot)] method into one generated flash vector table:
    // slot 0 is the initial SP (the __stack_end linker symbol), slot 1 must be the
    // reset handler, every other registered slot gets the method's address directly,
    // and unregistered slots spin in a generated default handler. This replaces both
    // the hand-maintained table and 1.x's RAM-table + IPSR-trampoline dispatch for
    // statically-known handlers - the generated C++ is repetitive, and that's fine.
    private TranspileResult? GenerateVectorUnit(
        CSharpCompilation compilation, List<SyntaxTree> trees, IReadOnlyList<SourceFile> files,
        Dictionary<string, string> sourceHeaders, string prefix)
    {
        var handlers = new SortedDictionary<int, (string Qualified, string Header)>();
        for (int i = 0; i < files.Count; i++)
        {
            var model = compilation.GetSemanticModel(trees[i]);
            foreach (var method in trees[i].GetCompilationUnitRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                int? slot = null;
                foreach (var list in method.AttributeLists)
                    foreach (var attr in list.Attributes)
                        if (model.GetTypeInfo(attr).Type?.ToDisplayString() == "MinuteOS.Attributes.HandlerAttribute"
                            && attr.ArgumentList?.Arguments.FirstOrDefault()?.Expression is { } arg)
                            slot = (int?)(model.GetConstantValue(arg).Value ?? null);
                if (slot is not int s) continue;

                if (model.GetDeclaredSymbol(method) is not IMethodSymbol sym
                    || !sym.IsStatic || sym.Parameters.Length != 0 || !sym.ReturnsVoid
                    || sym.DeclaredAccessibility != Accessibility.Public)
                    throw new TranspileException(
                        $"[Handler] method '{method.Identifier}' at {method.GetLocation().GetLineSpan()} "
                        + "must be a public static parameterless void method");
                if (s < 1)
                    throw new TranspileException(
                        $"[Handler] slot {s} on '{method.Identifier}' is invalid - slot 0 is the initial SP; handlers start at 1 (reset)");
                var qualified = sym.ContainingType.ToDisplayString().Replace(".", "::") + "::" + sym.Name;
                if (!handlers.TryAdd(s, (qualified, sourceHeaders[files[i].RelativePath])))
                    throw new TranspileException(
                        $"[Handler] slot {s} registered twice: {handlers[s].Qualified} and {qualified}");
            }
        }
        if (handlers.Count == 0) return null;
        if (!handlers.ContainsKey(1))
            throw new TranspileException("[Handler] table has no reset handler - mark one method [Handler(1)]");

        var body = new StringBuilder()
            .AppendLine("/*\n * __vectors.g.cpp\n *\n * Auto-generated from C# by minute-cs\n */")
            .AppendLine();
        foreach (var inc in handlers.Values.Select(h => h.Header).Distinct().OrderBy(h => h))
            body.AppendLine($"#include <{inc}>");
        body.AppendLine();
        body.AppendLine("extern uint32_t __stack_end;   // link.ld: initial SP");
        body.AppendLine();
        body.AppendLine("//! Unregistered vector slots land here.");
        body.AppendLine("extern \"C\" void minuteos_default_handler() { for (;;) { } }");
        body.AppendLine();
        body.AppendLine("__attribute__((used, section(\".isr_vector\")))");
        body.AppendLine("void* const minuteos_vectors[] =");
        body.AppendLine("{");
        body.AppendLine("    (void*)&__stack_end,");
        int last = handlers.Keys.Max();
        for (int s = 1; s <= last; s++)
            body.AppendLine(handlers.TryGetValue(s, out var h)
                ? $"    (void*)&{h.Qualified},   // {s}"
                : $"    (void*)&minuteos_default_handler,   // {s}");
        body.AppendLine("};");

        var result = new TranspileResult();
        result.OutputFiles.Add(new OutputFile
        {
            RelativePath = Path.Combine(prefix, "__vectors.g.cpp"),
            Content = body.ToString(),
        });
        return result;
    }

    // Collects every [Init] static method in the compilation into one generated
    // translation unit defining minuteos_init(): direct calls in deterministic
    // order (ascending [Init(order)], then type/method name). This is the
    // transpiler-freedom replacement for minuteOS 1.x's linker-section function
    // registries - the whole program is visible here, so no runtime table is needed.
    private TranspileResult? GenerateInitUnit(
        CSharpCompilation compilation, List<SyntaxTree> trees, IReadOnlyList<SourceFile> files,
        Dictionary<string, string> sourceHeaders, string prefix)
    {
        var inits = new List<(int Order, string Qualified, string Header)>();
        for (int i = 0; i < files.Count; i++)
        {
            var model = compilation.GetSemanticModel(trees[i]);
            foreach (var method in trees[i].GetCompilationUnitRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                int? order = null;
                foreach (var list in method.AttributeLists)
                    foreach (var attr in list.Attributes)
                        if (model.GetTypeInfo(attr).Type?.ToDisplayString() == "MinuteOS.Attributes.InitAttribute")
                            order = attr.ArgumentList?.Arguments.FirstOrDefault()?.Expression is { } arg
                                ? (int?)(model.GetConstantValue(arg).Value ?? 0) ?? 0
                                : 0;
                if (order is not int o) continue;

                if (model.GetDeclaredSymbol(method) is not IMethodSymbol sym
                    || !sym.IsStatic || sym.Parameters.Length != 0 || !sym.ReturnsVoid
                    || sym.DeclaredAccessibility != Accessibility.Public)
                    throw new TranspileException(
                        $"[Init] method '{method.Identifier}' at {method.GetLocation().GetLineSpan()} "
                        + "must be a public static parameterless void method");

                var qualified = sym.ContainingType.ToDisplayString().Replace(".", "::") + "::" + sym.Name;
                inits.Add((o, qualified, sourceHeaders[files[i].RelativePath]));
            }
        }
        if (inits.Count == 0) return null;

        var ordered = inits.OrderBy(i => i.Order).ThenBy(i => i.Qualified, StringComparer.Ordinal).ToList();
        var header = new StringBuilder()
            .AppendLine("/*\n * __init.g.h\n *\n * Auto-generated from C# by minute-cs\n */")
            .AppendLine()
            .AppendLine("#pragma once")
            .AppendLine()
            .AppendLine("//! Runs every [Init] method in the program, in declared order.")
            .AppendLine("extern \"C\" void minuteos_init();");
        var body = new StringBuilder()
            .AppendLine("/*\n * __init.g.cpp\n *\n * Auto-generated from C# by minute-cs\n */")
            .AppendLine();
        body.AppendLine($"#include <{Path.Combine(prefix, "__init.g.h").Replace('\\', '/')}>");
        foreach (var inc in ordered.Select(i => i.Header).Distinct().OrderBy(h => h))
            body.AppendLine($"#include <{inc}>");
        body.AppendLine();
        body.AppendLine("extern \"C\" void minuteos_init()");
        body.AppendLine("{");
        foreach (var (order, qualified, _) in ordered)
            body.AppendLine($"    {qualified}();   // [Init({order})]");
        body.AppendLine("}");

        var result = new TranspileResult();
        result.OutputFiles.Add(new OutputFile
        {
            RelativePath = Path.Combine(prefix, "__init.g.h"),
            Content = header.ToString(),
        });
        result.OutputFiles.Add(new OutputFile
        {
            RelativePath = Path.Combine(prefix, "__init.g.cpp"),
            Content = body.ToString(),
        });
        return result;
    }

    private static string FormatDiagnostics(string header, IReadOnlyList<Diagnostic> diagnostics)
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
