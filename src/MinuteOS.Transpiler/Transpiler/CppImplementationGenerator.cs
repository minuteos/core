using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static MinuteOS.Transpiler.TacParts;

namespace MinuteOS.Transpiler;

class CppImplementationGenerator : CppCodeGenerator
{
    private readonly TranspilerOptions _options;

    // Async translation state: inside an async body, framed locals are referenced
    // via 'f.'; everything else stays a plain C++ local or parameter.
    private bool _inAsync;
    private bool _syncBody;         // synchronous body built through the per-body IR (no frame, no await cut)
    private bool _framelessAsync;   // frameless realization: returns emit Complete inline
    private bool _forwardAsync;     // bare Task-returning forwarder: returns forward the task
    private string? _packedReturnType;   // inside a packed impl: returns are packed
    private ITypeSymbol? _packedReturnSymbol;
    private int _packedReturnWords;
    private HashSet<ISymbol> _frameLocals = new(SymbolEqualityComparer.Default);
    private Dictionary<ISymbol, string> _frameSlot = new(SymbolEqualityComparer.Default);
    // Materialized owned `new` backings (docs/memory.md): the per-body list from
    // the build, and the subset ComputeFrameSlots put in the frame (a frame-slot
    // store `f.name` vs a plain local `T name`, resolved when rendering the parts).
    private IReadOnlyList<(bool Framed, string Name, TypeSyntax Type)> _ownedBackings = System.Array.Empty<(bool, string, TypeSyntax)>();
    private readonly HashSet<string> _framedOwned = new();
    private IReadOnlyDictionary<SyntaxNode, (string Storage, ITypeSymbol Declared)> _birthSites
        = new Dictionary<SyntaxNode, (string, ITypeSymbol)>();

    protected override CppExpr? SiteNew(BaseObjectCreationExpressionSyntax creation)
    {
        if (!_birthSites.TryGetValue(creation, out var site)) return null;
        var built = new CppNew(
            _framedOwned.Contains(site.Storage) ? new CppUnary("&", Atom("f." + site.Storage)) : Atom(site.Storage),
            Constructed(creation));
        // the arms of a choice need one type, and siblings have none in common but the declared one
        return SymbolEqualityComparer.Default.Equals(_model.GetTypeInfo(creation).Type,
                ObjectModel.Pointee(site.Declared))
            ? built
            : new CppCall(Atom($"static_cast<{_typeMapper.MapType(site.Declared)}>"), [built]);
    }

    // The frame field a framed variable lives in (a shared slot after coloring, or
    // its own name before/without coloring).
    private string Slot(ISymbol sym) => _frameSlot.TryGetValue(sym, out var n) ? n : sym.Name;

    // Async CFG lowering state (see BuildStates). The IR itself - the states,
    // their structural annotations and the derived CFG - lives in _ir
    // (BodyIr.cs); what stays here is walk/print pass state.
    private BodyIr _ir = new();             // the per-body IR the walk builds and the print consumes
    private List<Instr>? _stateSink;        // when set, WriteLine routes here

    // ---- Structural liveness analysis (pass 2a) ----
    // The frame-slot analysis reads roles and control-flow directly from the state
    // walk instead of regex-scraping the emitted C++: as each state line is appended
    // its framed reads/writes are captured onto the instruction; the successor
    // edges derive from the recorded instruction stream itself (BodyIr.DeriveCfg).
    // `_recording` is on only during the analysis pass.
    private bool _recording;
    private ISymbol? _suppressRead;   // a simple-assignment target: its identifier render is the write we record
    private string? _frameType;         // the active framed-async frame struct (pool + linkage sites)

    /// <summary>Whole-program can-throw closure; when absent (a directly
    /// constructed generator), every callee is conservatively throwing.</summary>
    public ThrowAnalyzer? ThrowAnalysis { get; init; }
    private readonly Stack<(int brk, int cont)> _loops = new();

    // Maps each source file's relative path to its generated header path, so a
    // non-primary partial's .cpp can include the header that declares the class.
    public IReadOnlyDictionary<string, string>? SourceHeaders { get; init; }
    private readonly SortedSet<string> _extraIncludes = new();

    public CppImplementationGenerator(TranspilerOptions options, CppTypeMapper typeMapper, SemanticModel model)
        : base(typeMapper, model, options.LineDirectives)
    {
        _options = options;
    }

    // The out-of-line members of this file, collected once and shared by the
    // middle-end pass (BuildBodies) and the emission pass (Generate).
    private sealed class Members
    {
        public readonly List<(string Ns, string ClassName, MethodDeclarationSyntax Method)> Methods = new();
        public readonly List<(string Ns, string ClassName, ConstructorDeclarationSyntax Ctor)> Ctors = new();
        public readonly List<(string Ns, string ClassName, PropertyDeclarationSyntax Prop)> Properties = new();
        public readonly List<(string Ns, string ClassName, FieldDeclarationSyntax Field)> Fields = new();
        public readonly List<(string Ns, string Name)> Exceptions = new();
    }
    private Members? _members;

    private Members Collect(CompilationUnitSyntax root)
    {
        if (_members != null) return _members;
        _members = new Members();
        CollectImplementations(root.Members, "", "", _members.Methods, _members.Ctors,
            _members.Properties, _members.Fields, _members.Exceptions);
        return _members;
    }

    // ===== The middle-end seam =====
    // The driver runs the middle end over every body before any emission; the
    // emitter reads each built body back on demand through Get - one cache, no
    // per-file copy handed across the seam.

    /// <summary>The program-wide middle end - the built bodies (Get) and the
    /// cross-body realization it derives.</summary>
    public required MiddleEnd MiddleEnd { get; init; }

    private BuiltBody? _printing;

    // Statements whose print moved out of the body (a constexpr ctor's
    // init-list hoist) - their instructions must not print a second time.
    private IReadOnlySet<SyntaxNode>? _printSkip;

    // Re-establishes a built body as the ambient IR for emission, resuming
    // the render state at the body's start (the build renders nothing, so
    // "where the build left it" is the reset state plus the body's
    // jump-scope fact).
    private BuiltBody RestoreBuilt(SyntaxNode key)
    {
        var b = MiddleEnd.Get(key)!;
        _printing = b;
        _ir = b.Ir;
        _frameLocals = b.FrameLocals;
        _frameSlot = new Dictionary<ISymbol, string>(b.RawSlots, SymbolEqualityComparer.Default);
        _exprTempDecls.Clear();
        _exprTempDecls.AddRange(b.TempDecls);
        _ownedBackings = b.OwnedBackings;
        _framedOwned.Clear();   // ComputeFrameSlots re-populates for a framed body
        _ownedReceipts.Clear();
        foreach (var n in b.OwnedReceipts) _ownedReceipts.Add(n);
        _birthSites = b.BirthSites;
        ResetPrintState(b);
        return b;
    }

    // The print pass re-resets here after the member's signature rendered in
    // between - emission between build and print must not perturb the body.
    private void ResetPrintState(BuiltBody b)
    {
        ResetLineDirective();
        _tempN = 0;
        _condLabelN = 0;
        _switchN = 0;
        _switchIds.Clear();
        _jumpScope = b.JumpScope;
    }

    public string Generate(CompilationUnitSyntax root, string baseName, string? headerPath = null)
    {
        _sb.Clear();

        var m = Collect(root);
        var methods = m.Methods;
        var ctors = m.Ctors;
        var properties = m.Properties;
        var fields = m.Fields;
        var exceptions = m.Exceptions;

        if (methods.Count == 0 && ctors.Count == 0 && properties.Count == 0 && fields.Count == 0
            && exceptions.Count == 0)
            return "";

        _sb.AppendLine("/*");
        _sb.AppendLine($" * {baseName}.cpp");
        _sb.AppendLine(" *");
        _sb.AppendLine(" * Auto-generated from C# by minute-cs");
        _sb.AppendLine(" */");
        _sb.AppendLine();
        _sb.AppendLine($"#include <{headerPath ?? baseName + ".h"}>");
        foreach (var inc in _extraIncludes.Where(i => i != headerPath))
            _sb.AppendLine($"#include <{inc}>");
        int poolIncludeAt = _sb.Length;
        bool asyncRuntime = methods.Any(m => AsyncClassifier.IsAsync(m.Method, _model));
        if (asyncRuntime)
        {
            _sb.AppendLine($"#include <{_options.AsyncRuntimeInclude}>");
            if (methods.Any(m => MemberMarkers.IsWorker(m.Method, _model)))
                _sb.AppendLine($"#include <{_options.WorkerRuntimeInclude}>");
            _sb.AppendLine();
            _sb.AppendLine("// pre-musttail toolchains (gcc < 15) warn-and-ignore the transition");
            _sb.AppendLine("// attribute - tail calls then depend on the optimizer until upgraded.");
            _sb.AppendLine("// clang understands GCC diagnostic pragmas; the clang-only one is");
            _sb.AppendLine("// guarded so gcc does not warn on it in turn (-Wunknown-pragmas).");
            _sb.AppendLine("#pragma GCC diagnostic ignored \"-Wattributes\"");
            _sb.AppendLine("#if defined(__clang__)");
            _sb.AppendLine("#pragma clang diagnostic ignored \"-Wunknown-attributes\"");
            _sb.AppendLine("#endif");
        }
        if (methods.Any(m => MemberMarkers.IsExternC(m.Method, _model)))
        {
            _sb.AppendLine();
            _sb.AppendLine("// an [ExternC] definition may BE a compiler-recognized entry point -");
            _sb.AppendLine("// memset's own loop must not become a call to memset - so builtin");
            _sb.AppendLine("// pattern recognition is disabled on these functions (and only these:");
            _sb.AppendLine("// callers still get their mem* calls opened up by the optimizer)");
            _sb.AppendLine("#if defined(__clang__)");
            _sb.AppendLine("#define __minute_externc extern \"C\" __attribute__((no_builtin))");
            _sb.AppendLine("#else");
            _sb.AppendLine("#define __minute_externc extern \"C\" __attribute__((__optimize__(\"no-tree-loop-distribute-patterns\")))");
            _sb.AppendLine("#endif");
        }
        _sb.AppendLine();

        // Emit definitions grouped per namespace, wrapped in a real namespace block
        // so qualified names (Class::Method, anonymous frame structs) resolve and
        // link against the rest of the native code. Definition order within a
        // namespace stays ctors -> methods -> properties.
        var namespaces = ctors.Select(c => c.Ns)
            .Concat(methods.Select(m => m.Ns))
            .Concat(properties.Select(p => p.Ns))
            .Concat(fields.Select(f => f.Ns))
            .Concat(exceptions.Select(e => e.Ns))
            .Distinct().ToList();

        foreach (var nsName in namespaces)
        {
            bool wrapped = !string.IsNullOrEmpty(nsName);
            if (wrapped) { _sb.AppendLine($"namespace {nsName}"); _sb.AppendLine("{"); _sb.AppendLine(); }

            foreach (var (_, name) in exceptions.Where(e => e.Ns == nsName))
                _sb.AppendLine($"DEFINE_EXCEPTION({name});");
            if (exceptions.Any(e => e.Ns == nsName)) _sb.AppendLine();

            // static data member definitions (the header only declares them);
            // [Section]/[Used]/[Weak] placement lands here, on the definition.
            var cctors = new List<(string Class, string Construct)>();
            foreach (var (_, className, field) in fields.Where(f => f.Ns == nsName))
            {
                // an initialized array field is a C-style table: T Class::x[] = {...}
                var fieldType = field.Declaration.Type;
                var suffix = "";
                if (fieldType is ArrayTypeSyntax arr && field.Declaration.Variables.Any(v => v.Initializer != null))
                {
                    fieldType = arr.ElementType;
                    suffix = "[]";
                }
                var ftype = MapType(fieldType);
                if (HasModifier(field, SyntaxKind.VolatileKeyword)) ftype = "volatile " + ftype;
                var gate = MemberMarkers.IfDefined(field, _model);
                if (gate != null) _sb.AppendLine($"#if {gate}");
                var pp = MemberMarkers.PlacementParts(field, _model);
                var placement = _options.Backend.Placement(pp.Used, pp.Weak, pp.Section);
                foreach (var v in field.Declaration.Variables)
                {
                    // a static inline member: raw storage, constructed by __cctor below
                    if (InlineMembers.CreatedType(_model.GetDeclaredSymbol(v) as IFieldSymbol) is { } created)
                    {
                        var obj = _typeMapper.MapObject(created);
                        _sb.AppendLine($"{placement}alignas({obj}) char {className}::{v.Identifier.Text}[sizeof({obj})];");
                        var construct = $"    {new CppNew(Atom(v.Identifier.Text), Constructed((BaseObjectCreationExpressionSyntax)v.Initializer!.Value)).Print()};";
                        cctors.Add((className, gate != null ? $"#if {gate}\n{construct}\n#endif" : construct));
                        continue;
                    }
                    var init = v.Initializer != null ? $" = {TranslateExpression(v.Initializer.Value)}" : "";
                    _sb.AppendLine($"{placement}{ftype} {className}::{v.Identifier.Text}{suffix}{init};");
                }
                if (gate != null) _sb.AppendLine("#endif");
                _sb.AppendLine();
            }

            // The image runs no static constructors: minuteos_init() calls this instead.
            foreach (var cls in cctors.GroupBy(c => c.Class))
            {
                _sb.AppendLine($"void {cls.Key}::__cctor()");
                _sb.AppendLine("{");
                foreach (var (_, construct) in cls)
                    _sb.AppendLine(construct);
                _sb.AppendLine("}");
                _sb.AppendLine();
            }

            foreach (var (_, className, ctor) in ctors.Where(c => c.Ns == nsName))
                GenerateConstructorImpl(className, ctor);
            foreach (var (_, className, method) in methods.Where(m => m.Ns == nsName))
                Gated(method, () => GenerateMethodImpl(className, method));
            foreach (var (_, className, prop) in properties.Where(p => p.Ns == nsName))
                Gated(prop, () => GeneratePropertyImpl(className, prop));

            if (wrapped) { _sb.AppendLine("}"); _sb.AppendLine(); }
        }

        // the async runtime header brings the ABI floor's; no other unit gets it unasked
        if (!asyncRuntime && UsesAbiFloor(_sb.ToString(poolIncludeAt, _sb.Length - poolIncludeAt), MiddleEnd?.HasSlots == true))
            _sb.Insert(poolIncludeAt, $"#include <{_options.AsyncAbiInclude}>\n");
        if (UsesEither(_sb.ToString(poolIncludeAt, _sb.Length - poolIncludeAt)))
            _sb.Insert(poolIncludeAt, $"#include <{EitherInclude}>\n");
        return _sb.ToString();
    }

    // A member the header declares under a macro is defined under it.
    private void Gated(MemberDeclarationSyntax member, Action define)
    {
        var gate = MemberMarkers.IfDefined(member, _model);
        if (gate != null) _sb.AppendLine($"#if {gate}");
        define();
        if (gate != null) _sb.AppendLine("#endif");
    }

    private void CollectImplementations(
        SyntaxList<MemberDeclarationSyntax> members,
        string ns,
        string prefix,
        List<(string, string, MethodDeclarationSyntax)> methods,
        List<(string, string, ConstructorDeclarationSyntax)> ctors,
        List<(string, string, PropertyDeclarationSyntax)> properties,
        List<(string, string, FieldDeclarationSyntax)> fields,
        List<(string, string)> exceptions)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                case NamespaceDeclarationSyntax nsDecl:
                    CollectImplementations(nsDecl.Members, Join(ns, nsDecl.Name), prefix, methods, ctors, properties, fields, exceptions);
                    break;

                case FileScopedNamespaceDeclarationSyntax nsDecl:
                    CollectImplementations(nsDecl.Members, Join(ns, nsDecl.Name), prefix, methods, ctors, properties, fields, exceptions);
                    break;

                case ClassDeclarationSyntax cls:
                    CollectClass(cls, ns, prefix, methods, ctors, properties, fields, exceptions);
                    break;

                case StructDeclarationSyntax str:
                    if (MemberMarkers.IsException(str, _model))
                    {
                        if (!MemberMarkers.IsNativeStub(str, _model))
                            exceptions.Add((ns, str.Identifier.Text));
                        break;
                    }
                    CollectStruct(str, ns, prefix, methods, ctors, properties, fields, exceptions);
                    break;
            }
        }
    }

    private void CollectClass(
        ClassDeclarationSyntax cls,
        string ns,
        string prefix,
        List<(string, string, MethodDeclarationSyntax)> methods,
        List<(string, string, ConstructorDeclarationSyntax)> ctors,
        List<(string, string, PropertyDeclarationSyntax)> properties,
        List<(string, string, FieldDeclarationSyntax)> fields,
        List<(string, string)> exceptions)
    {
        // A class template defines all its members inline in the header.
        if (cls.TypeParameterList != null) return;
        // A [CppName] type is a native stub - referenced, never emitted.
        if (MemberMarkers.IsNativeStub(cls, _model)) return;
        // A static [Peripheral] extension holder is lowered entirely in the header
        // (synthesized subclass); its extension methods have no .cpp of their own.
        if (cls.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword))
            && MemberMarkers.Peripherals(cls, _model).Any()) return;
        if (MemberMarkers.IsException(cls, _model))
        {
            exceptions.Add((ns, cls.Identifier.Text));
            return;
        }
        IncludePrimary(cls);
        CollectMembers(cls.Members, ns, prefix + cls.Identifier.Text, methods, ctors, properties, fields, exceptions);
    }

    // A type written in parts is declared in full only in its primary part's header: the .cpp of another part's file
    // includes that header, or the definitions it emits see no declaration.
    private void IncludePrimary(TypeDeclarationSyntax part)
    {
        if (SourceHeaders != null && MemberMarkers.Primary(_model.GetDeclaredSymbol(part)) is { } primary && primary != part
            && SourceHeaders.TryGetValue(primary.SyntaxTree.FilePath, out var header))
            _extraIncludes.Add(header);
    }

    // What of a type's members is defined out of line; a struct's as a class's.
    private void CollectMembers(
        SyntaxList<MemberDeclarationSyntax> members, string ns, string className,
        List<(string, string, MethodDeclarationSyntax)> methods,
        List<(string, string, ConstructorDeclarationSyntax)> ctors,
        List<(string, string, PropertyDeclarationSyntax)> properties,
        List<(string, string, FieldDeclarationSyntax)> fields,
        List<(string, string)> exceptions)
    {
        foreach (var m in members)
                    {
                        switch (m)
                        {
                            // A suspend-intrinsic definition or a [CppName]/[AsyncOnce]
                            // stub is a native primitive - not transpiled.
                            case MethodDeclarationSyntax method when AsyncClassifier.IsIntrinsicDefinition(method, _model, _options)
                                || MemberMarkers.IsNativeStub(method, _model):
                                break;

                            // Async methods (incl. bare Task-returning forwarders) always go
                            // to the .cpp, regardless of size.
                            case MethodDeclarationSyntax method when AsyncClassifier.IsAsync(method, _model) && (method.Body != null || method.ExpressionBody != null):
                                methods.Add((ns, className, method));
                                break;

                            // Any statement body goes to the .cpp (the full translator);
                            // only expression-bodied / empty members are inlined in the header.
                            // Members marked [Inline]/[Constexpr] - and generic methods
                            // (templates) - are emitted with their full body in the
                            // header, so they are skipped here.
                            case MethodDeclarationSyntax method when method.Body != null && !MemberMarkers.IsEmptyBody(method, _model) && !MemberMarkers.HeaderOnly(method, _model) && (!MemberMarkers.IsInlinableBody(method, _model) || MemberMarkers.IsExternC(method, _model)):
                                methods.Add((ns, className, method));
                                break;

                            case ConstructorDeclarationSyntax ctor when ctor.Body != null && !MemberMarkers.IsEmptyBody(ctor, _model) && !MemberMarkers.ForcesHeaderBody(ctor, _model):
                                ctors.Add((ns, className, ctor));
                                break;

                            case PropertyDeclarationSyntax prop when HasNonTrivialAccessor(prop) && !MemberMarkers.EvaluatesAccessors(_model.GetDeclaredSymbol(prop)!):
                                properties.Add((ns, className, prop));
                                break;

                            // a static data member needs an out-of-line definition
                            // (const/[Constexpr] members are inline in the header)
                            case FieldDeclarationSyntax field when HasModifier(field, SyntaxKind.StaticKeyword)
                                && !HasModifier(field, SyntaxKind.ConstKeyword)
                                && !MemberMarkers.IsConstexpr(field, _model)
                                && !MemberMarkers.IsNativeStub(field, _model):
                                fields.Add((ns, className, field));
                                break;

                            case ClassDeclarationSyntax nested:
                                CollectClass(nested, ns, className + "::", methods, ctors, properties, fields, exceptions);
                                break;

                            // A nested struct's members need out-of-line definitions too;
                            // reuse the top-level struct path.
                            case StructDeclarationSyntax nestedStruct:
                                CollectStruct(nestedStruct, ns, className + "::", methods, ctors, properties, fields, exceptions);
                                break;

                            // A C# 14 extension block: its statement-bodied methods are
                            // out-of-line holder methods, an instance one's with the receiver prepended.
                            case ExtensionBlockDeclarationSyntax ext:
                                var recv = ext.ParameterList?.Parameters.FirstOrDefault();
                                foreach (var em in ext.Members.OfType<MethodDeclarationSyntax>())
                                    if (!AsyncClassifier.IsIntrinsicDefinition(em, _model, _options) && !MemberMarkers.IsNativeStub(em, _model)
                                        && (AsyncClassifier.IsAsync(em, _model) ? em.Body != null || em.ExpressionBody != null
                                            : em.Body != null && !MemberMarkers.IsEmptyBody(em, _model) && !MemberMarkers.HeaderOnly(em, _model) && !MemberMarkers.IsInlinableBody(em, _model)))
                                    {
                                        if (recv != null && !HasModifier(em, SyntaxKind.StaticKeyword)) _extReceiverOf[em] = recv;
                                        methods.Add((ns, className, em));
                                    }
                                break;
                        }
                    }
    }

    // Receiver parameter for each collected extension-block method (see CollectMembers).
    private readonly Dictionary<MethodDeclarationSyntax, ParameterSyntax> _extReceiverOf = new();

    private void CollectStruct(
        StructDeclarationSyntax str, string ns, string prefix,
        List<(string, string, MethodDeclarationSyntax)> methods,
        List<(string, string, ConstructorDeclarationSyntax)> ctors,
        List<(string, string, PropertyDeclarationSyntax)> properties,
        List<(string, string, FieldDeclarationSyntax)> fields,
        List<(string, string)> exceptions)
    {
        // an [Exception] struct is a macro's to define
        if (MemberMarkers.IsNativeStub(str, _model) || MemberMarkers.IsException(str, _model) || str.TypeParameterList != null) return;
        IncludePrimary(str);
        CollectMembers(str.Members, ns, prefix + str.Identifier.Text, methods, ctors, properties, fields, exceptions);
    }

    // Accumulates a C++ namespace path, mapping C# dotted names to ::.
    private static string Join(string outer, NameSyntax inner)
    {
        var name = inner.ToString().Replace(".", "::");
        return string.IsNullOrEmpty(outer) ? name : $"{outer}::{name}";
    }

    private void GenerateMethodImpl(string className, MethodDeclarationSyntax method)
    {
        // An extension-block method carries its block's receiver as a prepended first
        // parameter (GenerateParameterList); cleared below so it never leaks to a sibling.
        _extensionReceiver = _extReceiverOf.GetValueOrDefault(method);
        try { GenerateMethodImplBody(className, method); }
        finally { _extensionReceiver = null; }
    }

    private void GenerateMethodImplBody(string className, MethodDeclarationSyntax method)
    {
        if (AsyncClassifier.IsAsync(method, _model))
        {
            GenerateAsyncMethodImpl(className, method);
            return;
        }

        // [ExternC]: a free extern "C" function, the C# identifier as the symbol.
        if (MemberMarkers.IsExternC(method, _model))
        {
            if (method.Body != null) { RestoreBuilt(method); _syncBody = true; }
            ResetLineDirective();
            EmitLineDirective(method);
            WriteLine($"__minute_externc {MapType(method.ReturnType)} {method.Identifier.Text}({GenerateParameterList(method.ParameterList)})");
            WriteLine("{");
            _indent++;
            _inFreeFunction = true;
            if (method.Body != null) PrintBuiltBody();
            _inFreeFunction = false;
            _indent--;
            WriteLine("}");
            _sb.AppendLine();
            return;
        }

        // [Operator("op")] escape hatch: a free friend operator, not a Class::method.
        if (MemberMarkers.OperatorToken(method, _model) is string op)
        {
            if (method.Body != null) { RestoreBuilt(method); _syncBody = true; }
            ResetLineDirective();
            EmitLineDirective(method);
            WriteLine($"{MapType(method.ReturnType)} operator{op}({GenerateParameterList(method.ParameterList)})");
            WriteLine("{");
            _indent++;
            _inFreeFunction = true;
            if (method.Body != null) PrintBuiltBody();
            _inFreeFunction = false;
            _indent--;
            WriteLine("}");
            _sb.AppendLine();
            return;
        }

        var ret = MapType(method.ReturnType);
        var parms = GenerateParameterList(method.ParameterList);
        var constSuffix = MemberMarkers.IsConst(method, _model) ? " const" : "";
        int? packedWords = PackedContext(method);
        var name = packedWords is int ? $"_{CppNames.Of(method, _model)}_impl" : CppNames.Of(method, _model);
        var retDecl = packedWords is int ? "__minute_packed2" : ret;
        if (method.Body != null) { RestoreBuilt(method); _syncBody = true; }
        ResetLineDirective();
        EmitLineDirective(method);
        var mp = MemberMarkers.PlacementParts(method, _model);
        WriteLine($"{_options.Backend.Placement(mp.Used, mp.Weak, mp.Section)}{retDecl} {className}::{name}({parms}){constSuffix}");
        WriteLine("{");
        _indent++;
        if (method.Body != null)
            PrintBuiltBody();
        _indent--;
        WriteLine("}");
        _sb.AppendLine();
        _packedReturnType = null;
    }

    // The packed split: sets the packed-return context (a walk input - the
    // packed return closes - and a print input); returns the word count for
    // the impl/wrapper naming. Fails loud on unsupported widths.
    private int? PackedContext(MethodDeclarationSyntax method)
    {
        int? packedWords = MemberMarkers.ValidatedPackedWords(method, _model);
        _packedReturnType = packedWords is int ? MapType(method.ReturnType) : null;
        _packedReturnSymbol = packedWords is int ? _model.GetTypeInfo(method.ReturnType).Type : null;
        _packedReturnWords = packedWords ?? 0;
        return packedWords;
    }

    /// <summary>Prints a built body for HEADER placement: the same IR through
    /// the same printer, the text landing inline instead of out of line - one
    /// path, two placements. The receiver substitution serves the synthesized
    /// peripheral-extension members.</summary>
    public string RenderBuiltBody(SyntaxNode member, int indent, IParameterSymbol? receiver, IReadOnlySet<SyntaxNode>? skip = null)
    {
        int mark = _sb.Length;
        var (prevIndent, prevReceiver) = (_indent, _receiver);
        _indent = indent;
        _receiver = receiver;
        _printSkip = skip;
        RestoreBuilt(member);
        _syncBody = true;
        PrintBuiltBody();
        _printSkip = null;
        (_indent, _receiver) = (prevIndent, prevReceiver);
        var text = _sb.ToString(mark, _sb.Length - mark);
        _sb.Length = mark;
        return text;
    }

    // The back-end print of a restored body, in emission position.
    private void PrintBuiltBody()
    {
        ResetPrintState(_printing!);
        PrintChain(0, stop: -1);
        _syncBody = false;
    }

    // Emits the direct-resume coroutine lowering (see docs/async-lowering).
    // A transpiled function presents `async_res_t M(_drState __ret, void* __retf,
    // args...)`: the caller passes its resume state and frame as the call linkage
    // (a return address), the function owns its frame - an opaque heap activation
    // record headed by the _DrLink linkage - registers its resume on the task when
    // it suspends, and on completion delivers its result in registers: by plain
    // return while the caller is on the stack, else by trampolining the task to
    // the linkage target (AsyncResult::Continue, result riding TCB.res into the
    // resumed state's `in` argument). Arguments are evaluated exactly once.
    //
    // Two pieces per method: the public entry (allocates and seeds the frame,
    // runs state 0) and one static state function per suspension region.
    private void GenerateAsyncMethodImpl(string className, MethodDeclarationSyntax method)
    {
        // [Worker]: the stackful lowering. The one async decision made up front,
        // read off the [Worker] marker (an authoring choice, a front-end fact):
        // a worker's awaits are inline yields, never flow breaks.
        if (MemberMarkers.IsWorker(method, _model))
        {
            GenerateWorkerImpl(className, method);
            return;
        }

        var name = CppNames.Of(method, _model);
        var frameType = $"__frame_{className.Replace("::", "_")}_{name}";
        bool isStatic = HasModifier(method, SyntaxKind.StaticKeyword) || _extensionReceiver != null;
        var shape = RestoreBuilt(method).Shape!.Value;
        _frameType = frameType;
        _inAsync = true;
        _forwardAsync = !HasModifier(method, SyntaxKind.AsyncKeyword);
        _asyncSelf = !isStatic ? "__self" : null;
        _inFreeFunction = true;

        if (shape != AsyncShape.Framed)
        {
            WriteFramelessBody(className, method, shape);
            EndAsyncContext();
            _framelessAsync = false;
            _forwardAsync = false;
            _frameType = null;
            return;
        }

        // the cross-layer ref-validation harness: scratch-renders the IR's
        // instructions and compares against the refs the walk recorded
        if (_options.CheckRefs) ValidateRefs();

        // Analyze: liveness over the recorded refs (filtered to the framed set), then
        // slot coloring - framed variables of the same type whose live ranges never
        // overlap share one slot. Emission renders each instruction post-coloring.
        var frameDecls = ComputeFrameSlots(method);

        // The reachable states, from the structural CFG (state 0 is the entry). Split
        // mode keeps a referenced-but-empty state as an unreachable stub.
        var referenced = new HashSet<int> { 0 };
        foreach (var e in _ir.Succ) referenced.UnionWith(e);

        // Frame struct: the _DrLink linkage first (the glue<->emitter convention),
        // then - for an instance method - the object (so the static state bodies
        // can recover it), then framed variables. The frame is otherwise opaque:
        // nothing outside this method's generated code reads it.
        var selfDecl = isStatic ? "" : $" {className}* __self;";
        var extra = frameDecls.Count > 0 ? " " + string.Join(" ", frameDecls.Select(d => d + ";")) : "";

        WriteStates(className, method, frameType, isStatic, selfDecl, extra, referenced);
        EndAsyncContext();
        _packedReturnType = null;
        _frameType = null;
    }

    // ===== State emission =====
    // Each state becomes a static member function of the frame struct with the
    // _drState shape: (void* frame, async_res_t in). Transitions are tail calls
    // forwarding `in`; a suspension registers the resume state via _drSuspend (or
    // rides the awaited child's linkage), and the incoming result of a resumed
    // await arrives in `in` - registers, never frame memory. The frame struct
    // lives in the global namespace (uniquely named) so the class can befriend
    // it, which keeps private-member access working from the static state bodies.

    private void WriteStates(string className, MethodDeclarationSyntax method,
        string frameType, bool isStatic, string selfDecl, string extra, HashSet<int> referenced)
    {
        var name = CppNames.Of(method, _model);
        var states = _ir.States;

        // frame struct: global namespace (befriended by the class), states as statics
        WriteLine($"struct {frameType}");
        WriteLine("{");
        _indent++;
        WriteLine($"_DrLink __dr;{selfDecl}{extra}");
        for (int i = 0; i < states.Count; i++)
            if (_ir.Group[i] == i && (states[i].Count > 0 || referenced.Contains(i)))
                WriteLine($"static async_res_t s{i}(void* __base, async_res_t __in);");
        _indent--;
        WriteLine("};");
        _sb.AppendLine();

        // The frame map (docs/gc.md): the root walk reads the frame's collected
        // slots through the _DrLink map word, so a frame type with any gets a
        // flash table of their offsets; one without passes null and costs
        // nothing. offsetof is conditionally-supported on a frame holding a
        // non-standard-layout value (a by-value class with a base) - the
        // layout is still plain, so the warning is silenced, not worked around.
        var gcMap = _gcSlots.Count > 0 ? $"&{frameType}_gcmap" : null;
        if (gcMap != null)
        {
            WriteLine("#pragma GCC diagnostic push");
            WriteLine("#pragma GCC diagnostic ignored \"-Winvalid-offsetof\"");
            WriteLine($"static const uint16_t {frameType}_gcrefs[] = {{ {string.Join(", ", _gcSlots.Select(s => $"offsetof({frameType}, {s})"))} }};");
            WriteLine("#pragma GCC diagnostic pop");
            WriteLine($"static const GcFrameMap {frameType}_gcmap = {{ {_gcSlots.Count}, {frameType}_gcrefs }};");
            _sb.AppendLine();
        }

        // Only group roots become state functions; member blocks print inline
        // through the chain (PrintChain re-folds the structured shapes).
        for (int i = 0; i < states.Count; i++)
        {
            if (_ir.Group[i] != i) continue;
            if (states[i].Count == 0 && !referenced.Contains(i)) continue;   // orphan (e.g. a Return-await's cont)
            ResetLineDirective();
            WriteLine($"async_res_t {frameType}::s{i}(void* __base, [[maybe_unused]] async_res_t __in)");
            WriteLine("{");
            _indent++;
            WriteLine($"[[maybe_unused]] {frameType}& f = *({frameType}*)__base;");
            if (!isStatic) WriteLine($"[[maybe_unused]] auto* __self = f.__self;");
            if (states[i].Count == 0)
                WriteLine("for (;;) { }   // referenced but empty: must be unreachable");
            else
                PrintChain(i, stop: -1);
            _indent--;
            WriteLine("}");
            _sb.AppendLine();
        }

        // public entry: allocate + seed the frame linkage, run state 0
        var entryParms = GenerateParameterList(method.ParameterList);
        var entrySig = string.IsNullOrEmpty(entryParms)
            ? "_drState __ret, void* __retf"
            : $"_drState __ret, void* __retf, {entryParms}";
        ResetLineDirective();
        EmitLineDirective(method);
        WriteLine($"async_res_t {className}::{name}({entrySig})");
        WriteLine("{");
        _indent++;
        WriteLine($"auto* __f = ({frameType}*)_drEnter(::MemPoolGet<{frameType}>(), __ret, __retf{(gcMap != null ? ", " + gcMap : "")});");
        if (!isStatic) WriteLine("__f->__self = this;");
        var seeded = new HashSet<string>();
        foreach (var p in MemberMarkers.Parameters(method))
            if (_model.GetDeclaredSymbol(p) is IParameterSymbol ps && _frameLocals.Contains(ps))
            {
                if (_typeMapper.MapType(ps.Type) == "va_list")
                    WriteLine($"va_copy(__f->{Slot(ps)}, {ps.Name});");
                else
                    WriteLine($"__f->{Slot(ps)} = {ps.Name};");
                seeded.Add(Slot(ps));
            }
        // A pool frame starts as garbage, and the root walk reads every mapped
        // slot regardless of liveness: a collected slot no parameter seeds is
        // nulled at entry so a collection before its first store traces nothing.
        foreach (var s in _gcSlots)
            if (!seeded.Contains(s))
                WriteLine($"__f->{s} = nullptr;");
        WriteLine($"return {frameType}::s0(__f, {{}});");
        _indent--;
        WriteLine("}");
        _sb.AppendLine();
    }

    // A frameless realization: the entry runs the body inline - no frame, no
    // state machine, no step thunk (the MCU-relevant `once` win). NoSuspend
    // completes inline; a TailSuspend's sole suspend and a Forward's own
    // suspension register the call linkage as the task's resume, and a Forward
    // to a transpiled child passes it through - so both name the parameters.
    private void WriteFramelessBody(string className, MethodDeclarationSyntax method, AsyncShape shape)
    {
        // the body prints inside the member entry itself: member context, no
        // frame slots
        _framelessAsync = true;
        _asyncSelf = null;
        _inFreeFunction = false;
        _frameLocals = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

        var entryParms = GenerateParameterList(method.ParameterList);
        var callerParam = shape == AsyncShape.NoSuspend ? "_drState, void*" : "_drState __ret, void* __retf";
        var sig = string.IsNullOrEmpty(entryParms) ? callerParam : $"{callerParam}, {entryParms}";
        ResetLineDirective();
        EmitLineDirective(method);
        WriteLine($"async_res_t {className}::{CppNames.Of(method, _model)}({sig})");
        WriteLine("{");
        _indent++;
        PrintChain(0, stop: -1);
        _indent--;
        WriteLine("}");
        _sb.AppendLine();
    }

    // ===== [Worker] emission (docs/workers.md) =====
    // The stackful lowering: the body runs LINEARLY on a private stack - locals
    // are real locals, no state machine, no slot coloring; each await lowers to
    // a call plus a yield through the context switch (a GNU statement
    // expression, so awaits work in any expression position). The entry has the
    // standard async ABI: it allocates and seeds the worker (wcb + stack),
    // snapshots __self and every parameter into the wcb (the body starts later,
    // on another stack), and parks the task for one pass.
    private string? _workerType;   // non-null while emitting a worker body

    private void GenerateWorkerImpl(string className, MethodDeclarationSyntax method)
    {
        var name = CppNames.Of(method, _model);
        var wkType = $"__wk_{className.Replace("::", "_")}_{name}";
        bool isStatic = HasModifier(method, SyntaxKind.StaticKeyword) || _extensionReceiver != null;
        _workerType = wkType;
        _inFreeFunction = true;
        _asyncSelf = isStatic ? null : "__self";
        RestoreBuilt(method);

        var selfDecl = isStatic ? "" : $" {className}* __self;";
        var paramDecls = string.Concat(MemberMarkers.Parameters(method).Select(p =>
            _model.GetDeclaredSymbol(p) is IParameterSymbol ps
                ? $" {_typeMapper.MapType(ps.Type)} {ps.Name};" : ""));

        WriteLine($"struct {wkType}");
        WriteLine("{");
        _indent++;
        WriteLine($"_WkCb __wk;{selfDecl}{paramDecls}");
        WriteLine("static async_res_t __body(void* __base);");
        _indent--;
        WriteLine("};");
        _sb.AppendLine();

        ResetLineDirective();
        EmitLineDirective(method);
        WriteLine($"async_res_t {wkType}::__body(void* __base)");
        WriteLine("{");
        _indent++;
        WriteLine($"[[maybe_unused]] {wkType}& f = *({wkType}*)__base;");
        if (!isStatic) WriteLine($"[[maybe_unused]] auto* __self = f.__self;");
        PrintBuiltBody();
        _indent--;
        WriteLine("}");
        _sb.AppendLine();

        var entryParms = GenerateParameterList(method.ParameterList);
        var entrySig = string.IsNullOrEmpty(entryParms)
            ? "_drState __ret, void* __retf"
            : $"_drState __ret, void* __retf, {entryParms}";
        ResetLineDirective();
        EmitLineDirective(method);
        WriteLine($"async_res_t {className}::{name}({entrySig})");
        WriteLine("{");
        _indent++;
        WriteLine($"auto* __w = ({wkType}*)_wkEnter(::MemPoolGet<{wkType}>(), __ret, __retf, &{wkType}::__body);");
        if (!isStatic) WriteLine("__w->__self = this;");
        foreach (var p in MemberMarkers.Parameters(method))
            if (_model.GetDeclaredSymbol(p) is IParameterSymbol ps)
                WriteLine($"__w->{ps.Name} = {ps.Name};");
        WriteLine($"return _drSuspend(&_wkResume, __w, _ASYNC_RES(0, AsyncResult::Sleep));");
        _indent--;
        WriteLine("}");
        _sb.AppendLine();

        _workerType = null;
        _inFreeFunction = false;
        _asyncSelf = null;
    }

    // A worker-body await: call + yield-if-suspended as a statement expression.
    // Uniform result delivery: an inline completion leaves the result in __r,
    // a suspension's _wkYield RETURNS the incoming result (registers end to
    // end) - one consume path for both. Exceptions complete the worker itself
    // (`return __r.p` lands in _wkDone), elided when the callee cannot throw.
    protected override string TranslateAwait(AwaitExpressionSyntax awaitExpr)
    {
        if (_workerType == null) return base.TranslateAwait(awaitExpr);
        if (awaitExpr.Expression is not InvocationExpressionSyntax inv)
            throw new TranspileException(
                $"unsupported await operand at {awaitExpr.GetLocation().GetLineSpan()} - a worker awaits calls");

        if (AsyncClassifier.TryGetSuspendIntrinsic(inv, _model, _options, out var kind))
            return $"_wkYield(_ASYNC_RES({IntrinsicArg(inv, kind)}, AsyncResult::{AsyncClassifier.SuspendLowering(kind).Result}))";

        var sym = _model.GetSymbolInfo(inv).Symbol as IMethodSymbol;
        bool asyncOnce = AsyncClassifier.IsAsyncOnce(sym);
        if (!asyncOnce && !AsyncClassifier.IsTranspiledCallee(inv, _model))
            throw new TranspileException(
                $"awaiting a native method '{inv.Expression}' at {inv.GetLocation().GetLineSpan()} is not supported - "
                + "v2 has no native async ABI; awaitables must be transpiled source, a suspend intrinsic, or an [AsyncOnce] wait");

        using var anchors = _stmtSplit ? AnchorCallee(inv) : null;
        var callee = Callee(inv).Print();
        var args = string.Join(", ", TranslateArguments(inv));
        string call = asyncOnce
            ? $"{callee}({args})"
            : $"{callee}(&_wkResume, __base{(args.Length > 0 ? ", " + args : "")})";
        bool canThrow = !asyncOnce && (ThrowAnalysis?.CanThrow(sym) ?? true);

        var t = Held.Type(awaitExpr, _model);
        string value = t == null || t.SpecialType == SpecialType.System_Void ? ""
            : t.SpecialType == SpecialType.System_Boolean ? "(bool)__r.u.value; "
            : $"({_typeMapper.MapType(t)})__r.u.value; ";
        return $"({{ __async_res_t __r {{ {call} }}; "
            + "if (__r.u.type != AsyncResult::Complete) __r.p = _wkYield(__r.p); "
            + (canThrow ? "if (__r.u.IsException()) return __r.p; " : "")
            + value + "})";
    }

    // Lowers `return <task>;` in a bare Task-returning method into a frameless
    // forward, as deferred parts rendered post-analysis: a transpiled child is
    // called with our call linkage passed through, a suspend intrinsic or a
    // wait registers that linkage as the resume, and a completed-task factory
    // returns Complete.
    // The forward realization's spelling (see ClassifyForward for the classes).
    private List<object> ForwardReturnParts(ExpressionSyntax expr)
    {
        var (fwd, inv) = AsyncClassifier.ClassifyForward(expr, _model, _options);
        switch (fwd)
        {
            case ForwardKind.Intrinsic:
            {
                var kind = AsyncClassifier.SuspendKind(inv!, _model, _options);
                return P("return _drSuspend(__ret, __retf, _ASYNC_RES(", IntrinsicArgParts(inv!, kind),
                    $", AsyncResult::{AsyncClassifier.SuspendLowering(kind).Result}));");
            }
            case ForwardKind.FromResult:
                return P("return _ASYNC_RES((intptr_t)(",
                    new ExprPart(inv!.ArgumentList.Arguments[0].Expression, PartMode.Plain), "), AsyncResult::Complete);");
            case ForwardKind.AsyncOnce:
                return P("return _drSuspend(__ret, __retf, ", new ExprPart(inv!.Expression, PartMode.AwaitCallee),
                    "(", new ExprPart(inv, PartMode.CallArgs), "));");
            case ForwardKind.Transpiled:
                return P("return ", new ExprPart(inv!.Expression, PartMode.AwaitCallee),
                    "(__ret, __retf", new ExprPart(inv, PartMode.AwaitArgs), ");");
            default:
                return P("return _ASYNC_RES(0, AsyncResult::Complete);");
        }
    }

    private string ForwardReturn(ExpressionSyntax expr) => ComposeParts(ForwardReturnParts(expr).ToArray());


    private List<string> ComputeFrameSlots(MethodDeclarationSyntax method)
    {
        // Framed variables in declaration order (params, then locals), with C++ type.
        // The analysis keyed each ref on Slot(sym) - the disambiguated raw name from
        // PopulateRawSlots - so vars key on the same, letting two same-named locals in
        // disjoint scopes get their own slots instead of colliding.
        var vars = new List<(ISymbol? sym, string name, string type)>();
        foreach (var p in MemberMarkers.Parameters(method))
            if (_model.GetDeclaredSymbol(p) is IParameterSymbol ps && _frameLocals.Contains(ps))
                vars.Add((ps, Slot(ps), MemberMarkers.CppTypeOf(p, _model) ?? _typeMapper.MapType(ps.Type)));
        if (method.Body != null)
            foreach (var d in method.Body.DescendantNodes().OfType<VariableDeclaratorSyntax>())
                if (_model.GetDeclaredSymbol(d) is ILocalSymbol l && _frameLocals.Contains(l))
                    vars.Add((l, Slot(l), _typeMapper.MapType(Held.Type(l, _model))));
        // decomposition temps color exactly like locals: their reads and writes
        // ride the instructions as `__xN` refs like any other slot. Their C++
        // type spells here, at layout time (an awaited word defaults to bool
        // only when the expression has no type).
        foreach (var (name, type) in _exprTempDecls)
            vars.Add((null, name, type == null || type.SpecialType == SpecialType.System_Boolean
                ? "bool" : _typeMapper.MapType(type)));

        _frameSlot = new(SymbolEqualityComparer.Default);
        _tempSlot.Clear();
        _slotByRaw.Clear();
        _gcSlots.Clear();
        // An owned `new` whose pointer is framed needs its backing in the frame too
        // (docs/memory.md): a dedicated field, reclaimed with the frame on
        // completion and on the DrThrow unwind. It never shares a slot - its
        // lifetime is the whole activation, and it carries no liveness of its own
        // (every access rides the pointer).
        var backings = new List<string>();
        foreach (var (framed, name, elemType) in _ownedBackings)
            if (framed)
            {
                _framedOwned.Add(name);
                backings.Add($"{MapObject(elemType)} {name}");
            }
        if (vars.Count == 0) return backings;

        // A slot's members share one C++ type, so a collected pointer slot is
        // collected for every member: the frame map (docs/gc.md) lists it once.
        var gcNames = vars.Where(v => MemberMarkers.IsCollectedPointer(v.sym switch
            {
                IParameterSymbol ps => ps.Type,
                ILocalSymbol ls => ls.Type,
                _ => _exprTempDecls.First(t => t.Name == v.name).Type,
            })).Select(v => v.name).ToHashSet();

        var names = vars.Select(v => v.name).ToHashSet();

        // The CFG (successor edges) and per-instruction framed refs were captured
        // structurally by the analysis pass (2a) as it walked - edges at each
        // transition, roles at each reference. Per state, the ordered instructions
        // that carry any framed refs are the def/use substrate the liveness and
        // interference run on. An instruction is atomic: a deferred statement may
        // interleave reads and writes of several variables internally, so its refs
        // stand together. The entry seeds every framed parameter before state 0
        // runs, so parameters are defs at entry.
        var stateRefs = new List<FrameRef[][]>();
        for (int s = 0; s < _ir.Succ.Count; s++)
            stateRefs.Add(_ir.States[s]
                .Select(i => i.Refs.Where(r => names.Contains(r.Name)).ToArray())
                .Where(rs => rs.Length > 0).ToArray());
        var conflict = TacLiveness.ComputeInterference(names, stateRefs, _ir.Succ, _ir.Backedges,
            vars.Where(v => v.sym is IParameterSymbol).Select(v => v.name), _ir.ResumeStates);

        // The BACK-END half: frame layout. Greedy coloring - reuse the first
        // same-typed slot with no conflicting member.
        var slots = new List<(string type, List<string> members)>();
        foreach (var (sym, name, type) in vars)
        {
            int chosen = -1;
            for (int i = 0; i < slots.Count; i++)
                if (slots[i].type == type && !slots[i].members.Any(conflict[name].Contains))
                { chosen = i; break; }
            if (chosen < 0) { slots.Add((type, new())); chosen = slots.Count - 1; }
            slots[chosen].members.Add(name);
        }

        // A shared slot is named after the variables it merges; a private slot keeps
        // the variable name. (Emitted on one struct line, so no trailing ; or comment.)
        var decls = new List<string>();
        var nameToSym = vars.ToDictionary(v => v.name, v => v.sym);
        foreach (var (type, members) in slots)
        {
            var field = members.Count == 1 ? members[0] : "_" + string.Join("_", members);
            foreach (var mem in members)
            {
                _slotByRaw[mem] = field;
                if (nameToSym[mem] is ISymbol sym) _frameSlot[sym] = field;
                else _tempSlot[mem] = field;
            }
            decls.Add($"{type} {field}");
            if (gcNames.Contains(members[0])) _gcSlots.Add(field);
        }
        decls.AddRange(backings);
        return decls;
    }

    // ===== Async control-flow lowering (CFG -> states) =====
    // One walk builds the states; the framing decision and slot coloring run over
    // record which states each local is referenced in, then again to emit. Both
    // passes allocate states in the same order, so state numbers match.






    // Appends a scratch-rendered line as a refs-only instruction (the scratch
    // render exists solely for the CHECK_REFS comparison - its text is never
    // printed, only the ref sentinels parsed out of it matter).
    private void SinkAdd(string line) => _stateSink!.Add(new Instr(ScanRefs(line)));





    private const char RefOpen = '\x01', RefClose = '\x02';

    // Renders a framed-slot access. At emission (recording off) it is the plain
    // colored slot access. During the build walk it renders a sentinel carrying the
    // ref - which, after the parts conversion, only happens inside the CHECK_REFS
    // scratch renders, where ScanRefs compares the rendered refs against the walked
    // ones. The sentinel is a validation harness, not a carrier.
    private string Ref(string slot, bool write)
        => _recording
            ? $"{RefOpen}{(write ? 'w' : 'r')}{slot}{RefClose}"
            : $"f.{slot}";

    // The refs a rendered line carries (parsed from its sentinels).
    private static FrameRef[] ScanRefs(string line)
    {
        if (!line.Contains(RefOpen)) return Array.Empty<FrameRef>();
        var refs = new List<FrameRef>();
        for (int i = 0; i < line.Length; i++)
        {
            int end;
            if (line[i] != RefOpen || (end = line.IndexOf(RefClose, i + 1)) < 0) continue;
            char role = line[i + 1];
            // conditional-execution flag is a build-time fact ValidateRefs does
            // not compare, so the scratch sentinel only carries read/write
            refs.Add(new FrameRef(line[(i + 2)..end], role is 'w', Cond: false));
            i = end;
        }
        return refs.ToArray();
    }


    // Lowers a typed payload part into the primitive parts its C++ spelling
    // uses - with ValueExpr (decomposed values) the only places the
    // realization/type text of these enters the stream, reached only from
    // print (ComposeParts) or the CHECK_REFS scratch render, never from the walk.
    private List<object> ExpandPart(object p) => p switch
    {
        BareLocalDeclPart b => ExpandBareDecl(b),
        StmtLine sl => P(sl.Value, ";"),
        AssignLine al => P(al.Target, $" {al.Op} ", al.Value, ";", al.CloseBrace ? " }" : null),
        DeclInitLine di => P(ExpandDecl(di.Decl), " = ", di.Init, ";"),
        StackAllocLine { View: null } sa => P($"{MapType(sa.Element)} {sa.Name}[", sa.Size, "];"),
        // the size is written, and so evaluated, once
        StackAllocLine sa => P($"{MapType(sa.Element)} __at_{sa.Name}[", sa.Size, "]; ",
            $"{MapType(sa.View)} {sa.Name} = " + (_model.GetTypeInfo(sa.View).Type is IPointerTypeSymbol
                ? $"__at_{sa.Name};" : $"{{ __at_{sa.Name}, sizeof(__at_{sa.Name}) / sizeof({MapType(sa.Element)}) }};")),
        // A frame-resident owned backing stores into its frame slot; a plain one
        // declares a local (docs/memory.md).
        OwnedBackingLine o => _framedOwned.Contains(o.Name)
            ? P($"f.{o.Name} = ", o.Init, ";")
            : P($"{MapObject(o.Type)} {o.Name} = ", o.Init, ";"),
        OwnedFreeLine fr => Release(fr),
        AddrOfPart a => P(_framedOwned.Contains(a.Name) ? $"&f.{a.Name}" : $"&{a.Name}"),
        SiteStorageLine s => P(_framedOwned.Contains(s.Name) ? ""
            : $"alignas({MapObject(s.Type)}) char {s.Name}[sizeof({MapObject(s.Type)})];"),
        TruePart => P("true"),
        BraceClose => P("}"),
        ResultCastPart rc => P("(intptr_t)(", rc.Inner, ")"),
        ResPart r => P(r.As is { } read ? $"({_typeMapper.MapType(read)})" : null, r.V switch
        {
            ResVal.Inline => "__r.u.value",
            ResVal.Resume => "_ASYNC_RES_VALUE(__in)",
            _ => "0",
        }),
        WaitPart w => P("_ASYNC_RES(", WaitRaw(w), $", AsyncResult::{w.Result})"),
        AwaitCallPart a => a.Resume is int r
            ? P("{ __async_res_t __r { ", new ExprPart(a.Callee, PartMode.AwaitCallee), $"({ContRef(r)}, __base",
                new ExprPart(a.Inv, PartMode.AwaitArgs), ") };")
            : P("{ __async_res_t __r { ", new ExprPart(a.Callee, PartMode.AwaitCallee), "(",
                new ExprPart(a.Inv, PartMode.CallArgs), ") };"),
        AwaitCheckPart c => ExpandAwaitCheck(c),
        // The collected allocation (docs/gc.md): an async_once-shaped call on the
        // type index, and the block it yields placement-constructed in place.
        GcAllocPart g => P($"{{ __async_res_t __r {{ GcAllocOnce(/* {g.Type.Name} */ {g.Index}) }};"),
        GcNewPart n => P("new ((void*)", new ResPart(n.V), ") ", new ExprPart(n.Creation, PartMode.Constructed)),
        _ => throw new InvalidOperationException(),
    };

    // An exception check whose propagate carries owed Tier-1 releases braces
    // them in: the propagate is a body exit, so the owners free before the
    // frame unwinds (docs/memory.md); a release-free check keeps the flat shape.
    private List<object> ExpandAwaitCheck(AwaitCheckPart c)
    {
        var (cond, res) = c.Check switch
        {
            AwaitCheck.ExcInline => ("__r.u.IsException()", "__r.p"),
            AwaitCheck.ExcResume => ("_ASYNC_RES_IS_EXCEPTION(__in)", "__in"),
            AwaitCheck.SuspendSelfReg => (null, "if (__r.u.type != AsyncResult::Complete) { f.__dr.suspended = true; return __r.p; }"),
            _ => (null, $"if (__r.u.type != AsyncResult::Complete) {{ f.__dr.suspended = true; return _drSuspend({ContRef(c.Resume)}, __base, __r.p); }}"),
        };
        if (cond == null)
            return P(res);
        if (c.Releases is not { Count: > 0 } rel)
            return P($"if ({cond}) {Propagate(res)}");
        var parts = P($"if ({cond}) {{ ");
        foreach (var r in rel) { parts.Add(r); parts.Add(" "); }
        parts.Add(Propagate(res));
        parts.Add(" }");
        return parts;
    }

    // The owner reads through its frame slot when framed (it crossed a
    // suspension), else by its raw name - a SlotPart carries the CHECK_REFS
    // role either way, so a checked release reads it once. A type carrying
    // [Owned] fields releases through its own class (docs/memory.md).
    private List<object> Release(OwnedFreeLine fr)
    {
        var release = MemberMarkers.NeedsDrop(fr.Type)
            ? $"{_typeMapper.MapObject(fr.Type)}::__release("
            : $"::MemPoolGet<{_typeMapper.MapObject(fr.Type)}>()->Free(";
        object owner = _frameLocals.Contains(fr.Sym) ? new SlotPart(fr.Raw, false) : fr.Raw;
        return fr.Guarded ? P("if (auto* __held = ", owner, $") {release}__held);") : P(release, owner, ");");
    }

    // The raw-Timeout encoding of a suspend wait's argument (every realization
    // applies the same encoding).
    private List<object> WaitRaw(WaitPart w)
        => w.Arg == null ? P("0")
        : w.Factory == null ? P("::Timeout::__raw_value(", new ExprPart(w.Arg, PartMode.Plain), ")")
        : P($"::Timeout::__raw_value(::Timeout::{w.Factory}(", new ExprPart(w.Arg, PartMode.Plain), "))");

    private List<object> ExpandDecl(LocalDeclPart d)
    {
        var t = d.Type == null || d.Type.IsVar ? "auto" : MapType(d.Type);
        var unframed = d.Declare ? Declare(t, d.Name) : $"{t} {d.Name}";
        // a constant string is written wherever it is read (CppCodeGenerator.Whole), so nothing may read its local
        if (d.Sym is ILocalSymbol { IsConst: true, Type.SpecialType: SpecialType.System_String }) unframed = "[[maybe_unused]] " + unframed;
        return d.Sym != null ? P(new DeclPart(d.Sym, unframed)) : P(unframed);
    }

    private List<object> ExpandBareDecl(BareLocalDeclPart d)
    {
        var t = d.Type == null || d.Type.IsVar ? "auto" : MapType(d.Type);
        var unframed = (d.Declare ? Declare(t, d.Name) : $"{t} {d.Name}") + ";";
        return d.Sym != null ? P(new BareDeclPart(d.Sym, unframed)) : P(unframed);
    }






    // The terminator printer: transitions tail-call the target state function,
    // forwarding `__in` (only a resume state ever reads it; forwarding keeps the
    // signature uniform for free). Every transition carries the backend's
    // musttail attribute: loop backedges between states must be tail calls at
    // ANY optimization level (states share the _drState signature, so the
    // attribute's constraints always hold).
    private void RenderTerm(DrTerm term, SyntaxNode? src = null)
    {
        switch (term)
        {
            case DrJump j:
                WriteLine(Trans(j.Target));
                break;
            case DrBranch b:
                RenderLine(P("if (", Condition(b), $") {{ {_options.Backend.MustTail} return s{b.True}(__base, __in); }} else {{ {_options.Backend.MustTail} return s{b.False}(__base, __in); }}").ToArray(), src);
                break;
            case DrForward f:
                // the forward realization spells the whole statement (child
                // passthrough / direct wait / completed value) at print
                RenderLine(ForwardReturnParts(f.Expr).ToArray(), src);
                break;
            case DrPacked pk:
                RenderLine(PackedReturnParts(pk.Expr).ToArray(), src);
                break;
            case DrComplete c when _syncBody:
                RenderLine(c.Value.Count == 0 ? new object[] { "return;" } : P("return ", c.Value, ";").ToArray(), src);
                break;
            case DrComplete c when _workerType != null || _framelessAsync:
                // a worker or frameless body completes with the packed result word
                RenderLine(P("return _ASYNC_RES(", c.Value, ", AsyncResult::Complete);").ToArray(), src);
                break;
            case DrComplete c:
                RenderLine(P($"return _drComplete(::MemPoolGet<{_frameType}>(), __base, ", c.Value, ");").ToArray(), src);
                break;
            case DrThrow t when _workerType != null || _framelessAsync:
                RenderLine(P("return _ASYNC_RES(", t.Value, $", (AsyncResult)::kernel::ExceptionType({MapObject(t.Type)}));").ToArray(), src);
                break;
            case DrThrow t:
                RenderLine(P($"return _drThrow(::MemPoolGet<{_frameType}>(), __base, ", t.Value, $", ::kernel::ExceptionType({MapObject(t.Type)}));").ToArray(), src);
                break;
            case DrSuspend s when _framelessAsync:
                // the tail-only realization: nothing runs after this suspend, so
                // the linkage is the resume; the resume state is never printed
                RenderLine(P("return _drSuspend(__ret, __retf, ", s.Wait, ");").ToArray(), src);
                break;
            case DrSuspend s:
                // the framed realization marks the frame before parking
                WriteLine("f.__dr.suspended = true;");
                RenderLine(P($"return _drSuspend({ContRef(s.Resume)}, __base, ", s.Wait, ");").ToArray(), src);
                break;
        }
    }

    // Renders a deferred line: expression parts may first flush TAC temp lines of
    // their own, then the composed line is written - re-asserting the statement's
    // #line first when temps flushed (each temp carried its own directive).
    private void RenderLine(object[] parts, SyntaxNode? src = null)
    {
        int n0 = _tempN;
        var line = ComposeParts(parts);
        if (src != null && _tempN != n0) EmitLineDirective(src, force: true);
        if (line.Length > 0) WriteLine(line);
    }

    private string ComposeParts(object[] parts)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var p in parts)
            sb.Append(p switch
            {
                string t => t,
                SlotPart sp => SlotText(sp.Raw),
                DeclPart dp => _frameLocals.Contains(dp.Sym) ? $"f.{Slot(dp.Sym)}" : dp.Unframed,
                BareDeclPart bd => _frameLocals.Contains(bd.Sym) ? "" : bd.Unframed,
                ExprPart ep => RenderPart(ep),
                OpVal or CallVal or StoreVal => ValueExpr(p, sp => SlotText(sp.Raw)).Print(),
                _ => ComposeParts(ExpandPart(p).ToArray()),
            });
        return sb.ToString();
    }

    private CppExpr ValueExpr(object value, Func<SlotPart, string> slot) => value switch
    {
        SlotPart sp => new CppText(slot(sp), CppPrec.Postfix),
        StoreVal sv => Waiting(sv.Reached.SelectMany(part => InFrame(part.At, part.Part, slot)).ToList(), () => RecordingWrite(sv.Source,
            () => Store(sv.Source, split: false, sv.Old != null ? ValueExpr(sv.Old, slot) : null, _ => ValueExpr(sv.Value, slot), tested: true))),
        OpVal ov => Waiting(InFrame(ov.Source, value, slot).ToList(), () => ov.Folded ? Expr(ov.Source) : SplitExpr(ov.Source)),
        CallVal cl => Waiting(InFrame(cl.Call, value, slot).ToList(), () => cl.Folded ? Expr(cl.Call) : SplitExpr(cl.Call)),
        _ => throw new InvalidOperationException(),
    };

    // The operands of a decomposed value that wait in frame slots, each with the syntax it stands in for.
    private IEnumerable<(ExpressionSyntax, CppExpr)> InFrame(ExpressionSyntax at, object part, Func<SlotPart, string> slot)
    {
        while (at is ParenthesizedExpressionSyntax inner) at = inner.Expression;
        return part switch
        {
            SlotPart => [(at, ValueExpr(part, slot))],
            OpVal ov => ov.Operands.SelectMany((o, i) => InFrame(OperatorOperands(ov.Source)![i], o, slot)),
            CallVal cl => cl.Args.SelectMany((a, i) => InFrame(cl.Call.ArgumentList.Arguments[i].Expression, a, slot))
                .Concat(cl.Receiver != null ? InFrame(((MemberAccessExpressionSyntax)cl.Call.Expression).Expression, cl.Receiver, slot) : []),
            _ => [],
        };
    }

    private string SlotText(string raw)
        => "f." + (_slotByRaw.TryGetValue(raw, out var slot) ? slot : raw);

    private string RenderPart(ExprPart ep) => ep.Mode switch
    {
        PartMode.Operand => SplitOperandExpr((ExpressionSyntax)ep.Node).Print(),
        PartMode.Root => SplitExpr((ExpressionSyntax)ep.Node).Print(),
        PartMode.Stmt => StmtExpr((ExpressionSyntax)ep.Node),
        PartMode.Plain => TranslateExpression((ExpressionSyntax)ep.Node),
        PartMode.Constructed => Constructed((BaseObjectCreationExpressionSyntax)ep.Node).Print(),
        PartMode.Target => Target((ExpressionSyntax)ep.Node),
        PartMode.AwaitCallee => AwaitCallee((ExpressionSyntax)ep.Node),
        PartMode.AwaitArgs => StmtArguments((InvocationExpressionSyntax)ep.Node) is { Length: > 0 } passed ? ", " + passed : "",
        PartMode.CallArgs => string.Join(", ", TranslateArguments((InvocationExpressionSyntax)ep.Node)),
        PartMode.Result => _workerType != null || _framelessAsync
            ? TranslateExpression((ExpressionSyntax)ep.Node) : SplitExpr((ExpressionSyntax)ep.Node).Print(),
        _ => throw new InvalidOperationException(),
    };

    private string AwaitCallee(ExpressionSyntax callee)
    {
        var call = (InvocationExpressionSyntax)callee.Parent!;
        using var anchors = AnchorCallee(call);
        return Callee(call).Print();
    }

    // An awaited call's arguments are a statement's: they split, in order, ahead of the call.
    private string StmtArguments(InvocationExpressionSyntax call)
    {
        _stmtSplit = true;
        var s = string.Join(", ", TranslateArguments(call));
        _stmtSplit = false;
        return s;
    }

    // A statement-position expression render: the statement-level split set
    // applies (simple-`=` RHS, by-value arguments), exactly as GenerateStatement
    // renders an expression statement.
    private string StmtExpr(ExpressionSyntax e)
    {
        _stmtSplit = true;
        var s = TranslateExpression(e);
        _stmtSplit = false;
        return s;
    }

    // Renders a parts line to a string in build context (slot parts as sentinels),
    // for the CHECK_REFS comparison.
    private string RenderScratch(List<object> parts)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var p in parts)
            sb.Append(p switch
            {
                string t => t,
                SlotPart sp => Ref(sp.Raw, sp.Write),
                DeclPart dp => _frameLocals.Contains(dp.Sym) ? Ref(Slot(dp.Sym), write: true) : dp.Unframed,
                BareDeclPart bd => _frameLocals.Contains(bd.Sym) ? "" : bd.Unframed,
                ExprPart ep => RenderPart(ep),
                OpVal or CallVal or StoreVal => ValueExpr(p, sp => Ref(sp.Raw, sp.Write)).Print(),
                _ => RenderScratch(ExpandPart(p)),
            });
        return sb.ToString();
    }

    // CHECK_REFS=1: after the walk and the framing decision (slots still raw),
    // scratch-renders every instruction with ref sentinels and asserts the refs the
    // instruction carries match what rendering produces. Compared by name+role,
    // each once - a store may print its place for the read and again for the write -
    // filtered to the framed names (only those render as slot accesses); the
    // conditional flag is a build-context fact the scratch render cannot reproduce
    // here, so it is not compared.
    private void ValidateRefs()
    {
        var framed = new HashSet<string>(_frameLocals.Select(Slot));
        var prevTemp = _tempN;
        var prevLabel = _condLabelN;
        _recording = true;
        foreach (var state in _ir.States)
            foreach (var instr in state)
            {
                // a terminator's operand parts validate exactly like a line's
                var parts = instr.Line ?? (instr.Term != null ? BodyIrBuilder.TermParts(instr.Term)?.ToArray() : null);
                if (instr.Stmt == null && parts == null) continue;
                var scratch = new List<Instr>();
                var prevSink = _stateSink;
                _stateSink = scratch;
                string line = "";
                if (instr.Stmt != null)
                {
                    if (instr.Loop is { } l) _loops.Push(l);
                    GenerateStatement(instr.Stmt);
                    if (instr.Loop != null) _loops.Pop();
                }
                else
                    line = RenderScratch(new List<object>(parts!));
                _stateSink = prevSink;
                static string Key(FrameRef r) => $"{r.Name}|{(r.Write ? 'w' : 'r')}";
                var walked = instr.Refs.Where(r => framed.Contains(r.Name))
                    .Select(Key).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();
                var rendered = scratch.SelectMany(i => i.Refs).Concat(ScanRefs(line))
                    .Where(r => framed.Contains(r.Name))
                    .Select(Key).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();
                if (!walked.SequenceEqual(rendered))
                    throw new TranspileException(
                        $"ref mismatch: walked=[{string.Join(",", walked)}] rendered=[{string.Join(",", rendered)}]");
            }
        _recording = false;
        _tempN = prevTemp;
        _condLabelN = prevLabel;
        ResetLineDirective();
    }

    // Prints a chain of same-group blocks inline: a structured branch (one with
    // a recorded join) folds back into if/else with each arm chained up to the
    // join, a same-group jump either ends an arm (the join is the current stop)
    // or links the chain, and everything else renders as an ordinary
    // instruction (a cross-group jump is a real musttail transition).
    private void PrintChain(int s, int stop)
    {
        for (;;)
        {
            foreach (var instr in _ir.States[s])
            {
                if (instr.Term == null && instr.Src != null && _printSkip?.Contains(instr.Src) == true)
                    continue;
                if (instr.Term is DrGoto gt)
                {
                    if (instr.Src != null) EmitLineDirective(instr.Src);
                    WriteLine($"goto {_ir.LabelOf[gt.Target]};");
                    continue;   // anything after is source-level dead code
                }
                if (instr.Term is DrDispatch disp)
                {
                    s = PrintFoldedSwitch(instr, disp);
                    goto next;
                }
                if (instr.Term is DrBranch w && _ir.WhileOf.TryGetValue(s, out var rewrite))
                {
                    PrintFoldedWhile(instr, w, header: s, rewrite);
                    s = w.False;   // the after block
                    goto next;
                }
                if (instr.Term is DrBranch fe && _ir.ForeachOf.TryGetValue(s, out var iteration))
                {
                    if (instr.Src != null) EmitLineDirective(instr.Src);
                    WriteLine($"for ({iteration} : {ComposeParts(fe.Cond.ToArray())})");
                    WriteLine("{");
                    _indent++;
                    _continueRewrite.Push(null);
                    PrintChain(fe.True, stop: s);
                    _continueRewrite.Pop();
                    _indent--;
                    WriteLine("}");
                    s = fe.False;
                    goto next;
                }
                if (instr.Term is DrBranch b && _ir.JoinOf.TryGetValue(s, out var join))
                {
                    PrintFoldedIf(instr, b, join);
                    s = join;
                    goto next;
                }
                if (instr.Term is DrJump j && _ir.Group[j.Target] == _ir.Group[s])
                {
                    if (j.Target == stop) return;
                    if (_ir.ForOf.TryGetValue(j.Target, out var ff)) { s = PrintFoldedFor(j.Target, ff); goto next; }
                    if (_ir.DoOf.TryGetValue(j.Target, out var dd)) { s = PrintFoldedDo(j.Target, dd); goto next; }
                    if (_ir.BlockOf.TryGetValue(j.Target, out var ba)) { s = PrintFoldedBlock(j.Target, ba.After, ba.Jumps); goto next; }
                    // the unique fallthrough entry of a label block prints the label
                    if (_ir.LabelOf.TryGetValue(j.Target, out var ln)) WriteLine($"{ln}:;");
                    s = j.Target;
                    goto next;
                }
                if (instr.Stmt != null) RenderDeferred(instr);
                else if (instr.Line != null || instr.Term != null) RenderInstr(instr);
            }
            return;   // block closed without a chain link (complete/throw/transition)
            next: ;
        }
    }

    // The structured print of an inline-if diamond: condition temps flush at
    // scope, then each arm's block chain prints braced (the deferred render's
    // GenerateEmbeddedStatement shape). An arm that closed (return/throw) never
    // reaches the join, so its chain simply ends inside the braces. In a jump
    // scope, flushed condition temps wrap the whole construct - a goto passes
    // over a complete block; C# label scoping keeps any goto to an arm label
    // inside the arm, so the wrap can never separate a goto from its target.
    // An assignment as a whole condition is meant as a truth value: a pair of its own says so to -Wparentheses.
    private static List<object> Condition(DrBranch b)
    {
        var whole = b.Cond is [ExprPart { Node: ExpressionSyntax e }] ? e : null;
        while (whole is ParenthesizedExpressionSyntax p) whole = p.Expression;
        return whole.IsKind(SyntaxKind.SimpleAssignmentExpression) ? P("(", b.Cond, ")") : b.Cond;
    }

    private void PrintFoldedIf(Instr instr, DrBranch b, int join)
    {
        if (instr.Src != null) EmitLineDirective(instr.Src);
        int mark = _sb.Length, n0 = _tempN;
        var cond = ComposeParts(Condition(b).ToArray());
        if (instr.Src != null && _tempN != n0) EmitLineDirective(instr.Src, force: true);
        WriteLine($"if ({cond})");
        WriteLine("{");
        _indent++;
        PrintChain(b.True, join);
        _indent--;
        WriteLine("}");
        if (b.False != join)
        {
            WriteLine("else");
            WriteLine("{");
            _indent++;
            PrintChain(b.False, join);
            _indent--;
            WriteLine("}");
        }
        if (_jumpScope && _tempN != n0)
        {
            _sb.Insert(mark, $"{new string(' ', _indent * 4)}{{{Environment.NewLine}");
            WriteLine("}");
        }
    }

    // The structured print of a dissolved while: the deferred render's two M2
    // shapes. A call-free condition folds as `while (cond)`; a call condition
    // prints the for(;;)-rewrite so its TAC re-evaluates inside the loop. The
    // body chain ends on its backedge (stop = header); plain break/continue
    // inside bind to the printed loop.
    private void PrintFoldedWhile(Instr instr, DrBranch b, int header, bool rewrite)
    {
        if (instr.Src != null) EmitLineDirective(instr.Src);
        // deferred continues inside bind to THIS printed loop, not an outer
        // rewrite-do's synthesized label
        _continueRewrite.Push(null);
        if (rewrite)
        {
            WriteLine("for (;;)");
            WriteLine("{");
            _indent++;
            int n0 = _tempN;
            var cond = ComposeParts(b.Cond.ToArray());
            if (instr.Src != null && _tempN != n0) EmitLineDirective(instr.Src, force: true);
            WriteLine($"if (!({cond})) break;");
            PrintChain(b.True, stop: header);
            _indent--;
            WriteLine("}");
        }
        else
        {
            WriteLine($"while ({ComposeParts(Condition(b).ToArray())})");
            WriteLine("{");
            _indent++;
            PrintChain(b.True, stop: header);
            _indent--;
            WriteLine("}");
        }
        _continueRewrite.Pop();
    }

    // The structured print of a dissolved for: always the M2 rewrite shape -
    // outer braces keep the init scoped (a sibling loop may declare the same
    // name), the inc block's lines render into the for(;;) header where plain
    // `continue` runs them, the condition TACs inside the loop. Returns the
    // after block, where the enclosing chain continues.
    private int PrintFoldedFor(int init, (int Header, int Inc, bool HasCond) f)
    {
        var hInstr = _ir.States[f.Header].First(i => i.Term is DrBranch);
        var hb = (DrBranch)hInstr.Term!;

        WriteLine("{");
        _indent++;
        foreach (var instr in _ir.States[init])
            if (instr.Term == null) RenderInstr(instr);
        var incs = string.Join(", ", _ir.States[f.Inc].Where(i => i.Line != null)
            .Select(i => ComposeParts(i.Line!)));
        WriteLine($"for (;; {incs})");
        WriteLine("{");
        _indent++;
        if (f.HasCond)
        {
            if (hInstr.Src != null) EmitLineDirective(hInstr.Src);
            int n0 = _tempN;
            var cond = ComposeParts(hb.Cond.ToArray());
            if (hInstr.Src != null && _tempN != n0) EmitLineDirective(hInstr.Src, force: true);
            WriteLine($"if (!({cond})) break;");
        }
        _continueRewrite.Push(null);
        PrintChain(hb.True, stop: f.Inc);
        _continueRewrite.Pop();
        _indent--;
        WriteLine("}");
        _indent--;
        WriteLine("}");
        return hb.False;
    }

    // The structured print of a dissolved switch: a real C++ switch, each
    // section's chain under its case labels (goto-case targets get their
    // __case_* label, as the deferred render emitted them). Section chains
    // print under the jump-scope disciplines - case labels jump over them.
    // Returns the after block.
    private int PrintFoldedSwitch(Instr instr, DrDispatch d)
    {
        if (instr.Src != null) EmitLineDirective(instr.Src);
        // C# switches on an enum's value, any constant a case and no member owed one: so does this, on the underlying type
        var under = NamedEnum(_model.GetTypeInfo(((SwitchStatementSyntax)instr.Src!).Expression).Type) is { } en
            ? _typeMapper.MapType(en.EnumUnderlyingType!) : null;
        var value = ComposeParts(d.Value.ToArray());
        WriteLine($"switch ({(under == null ? value : $"({under})({value})")})");
        WriteLine("{");
        _indent++;
        _switchIds.Push(_switchN++);   // this switch's label id (nesting rides the stack)
        var jump = _jumpScope;
        _jumpScope = true;
        foreach (var (labels, target) in d.Sections)
        {
            foreach (var label in labels)
            {
                // the case's C++ value renders normally, but the __case_* goto
                // label is keyed by the semantic constant (CaseGotoLabel) so it
                // matches the goto's label regardless of either's source spelling
                WriteLine(label == null ? "default:"
                    : $"case {(under == null ? TranslateExpression(label) : new CppCast(under, Expr(label)).Print())}:");
                if (d.GotoTargets.Contains(label != null ? BodyIrBuilder.CaseKey(label, _model) : BodyIrBuilder.DefaultCaseKey))
                    WriteLine($"{(label == null ? DefaultGotoLabel() : CaseGotoLabel(label))}:;");
            }
            _indent++;
            PrintChain(target, stop: -1);
            _indent--;
        }
        _jumpScope = jump;
        _switchIds.Pop();
        _indent--;
        WriteLine("}");
        return d.After;
    }

    // The structured print of a dissolved do: C++'s own do-while when the
    // condition stayed folded (its `continue` already targets the condition),
    // else the M3 tail rewrite - body braced so the synthesized-label goto
    // crosses no initialization, deferred continues render as that goto.
    // Returns the after block.
    private int PrintFoldedDo(int body, (int Footer, int After, bool Rewrite) d)
    {
        var fInstr = _ir.States[d.Footer].First(i => i.Term is DrBranch);
        var fb = (DrBranch)fInstr.Term!;

        if (!d.Rewrite)
        {
            WriteLine("do");
            WriteLine("{");
            _indent++;
            _continueRewrite.Push(null);
            PrintChain(body, stop: d.Footer);
            _continueRewrite.Pop();
            _indent--;
            WriteLine("}");
            WriteLine($"while ({ComposeParts(Condition(fb).ToArray())});");
        }
        else
        {
            var label = $"__cond{_condLabelN++}";
            WriteLine("for (;;)");
            WriteLine("{");
            _indent++;
            _continueRewrite.Push(label);
            WriteLine("{");
            _indent++;
            PrintChain(body, stop: d.Footer);
            _indent--;
            WriteLine("}");
            _continueRewrite.Pop();
            if (_continued.Remove(label)) WriteLine($"{label}:;");
            if (fInstr.Src != null) EmitLineDirective(fInstr.Src);
            int n0 = _tempN;
            var cond = ComposeParts(fb.Cond.ToArray());
            if (fInstr.Src != null && _tempN != n0) EmitLineDirective(fInstr.Src, force: true);
            WriteLine($"if (!({cond})) break;");
            _indent--;
            WriteLine("}");
        }
        return d.After;
    }

    // The structured print of a dissolved bare block: braces around its chain,
    // keeping the block's locals in their own C++ scope. The braces are also a
    // fresh scope no enclosing case label or goto can jump into, so the body
    // prints without the jump-scope disciplines, unless it is a section with
    // jumps of its own. Returns the after block.
    private int PrintFoldedBlock(int body, int after, bool jumps)
    {
        var jump = _jumpScope;
        _jumpScope = jumps;
        WriteLine("{");
        _indent++;
        PrintChain(body, stop: after);
        _indent--;
        WriteLine("}");
        _jumpScope = jump;
        return after;
    }

    // Renders a parts/terminator instruction with the statement disciplines a
    // statement-position instruction (Src set) owes: its #line directive first,
    // and - in a jump scope - a brace wrap when the render flushed temp
    // declarations, so a goto or case label passes over a complete block
    // (mirroring GenerateStatement). Sound because every temp-flushing line is
    // self-contained; the lines that open a scope a later instruction closes
    // (the await call lines) render Plain parts only, so they never flush.
    private void RenderInstr(Instr instr)
    {
        if (instr.Src != null) EmitLineDirective(instr.Src);
        int mark = _sb.Length, n0 = _tempN;
        if (instr.Term != null) RenderTerm(instr.Term, instr.Src);
        else RenderLine(instr.Line!, instr.Src);
        if (_jumpScope && _tempN != n0 && _sb.Length > mark)
        {
            _sb.Insert(mark, $"{new string(' ', _indent * 4)}{{{Environment.NewLine}");
            WriteLine("}");
        }
    }

    // Renders a deferred statement through the ordinary generator, now that the
    // slot coloring is final: a framed identifier expands directly to its colored
    // slot (Slot() post-analysis), so no sentinels are produced. The enclosing
    // lowered loop's transition targets are restored for break/continue.
    private void RenderDeferred(Instr instr)
    {
        if (instr.Loop is { } l)
        {
            _loops.Push(l);
            GenerateStatement(instr.Stmt!);
            _loops.Pop();
        }
        else
            GenerateStatement(instr.Stmt!);
    }

    // The async render context stays live through body emission (deferred statements
    // render then); reset only afterwards.
    private void EndAsyncContext()
    {
        _asyncSelf = null;
        _inFreeFunction = false;
        _inAsync = false;
    }


    // Raw (analysis) slot name -> final colored slot, filled by ComputeFrameSlots.
    private readonly Dictionary<string, string> _slotByRaw = new();


    // The rendered transition string (see RenderTerm for the musttail rationale);
    // used by the terminator printer and by break/continue jumps embedded inside
    // deferred statement renders.
    private string Trans(int t)
        => $"{_options.Backend.MustTail} return s{t}(__base, __in);";
    private string ContRef(int t)
        => $"&s{t}";

























    private string Complete(string value) => $"return _drComplete(::MemPoolGet<{_frameType}>(), __base, {value});";
    private string Propagate(string res) => $"return _drPropagate(::MemPoolGet<{_frameType}>(), __base, {res});";







    // The single argument of a suspend intrinsic, raw-Timeout-encoded, as
    // deferred parts (every realization applies the same encoding).
    private List<object> IntrinsicArgParts(InvocationExpressionSyntax inv, string kind)
    {
        if (inv.ArgumentList.Arguments.Count == 0) return P("0");
        var arg = new ExprPart(inv.ArgumentList.Arguments[0].Expression, PartMode.Plain);
        var factory = AsyncClassifier.SuspendLowering(kind).Factory;
        return factory == null ? P("::Timeout::__raw_value(", arg, ")")
            : P($"::Timeout::__raw_value(::Timeout::{factory}(", arg, "))");
    }

    private string IntrinsicArg(InvocationExpressionSyntax inv, string kind)
        => ComposeParts(IntrinsicArgParts(inv, kind).ToArray());


    // ===== General await-expression decomposition =====
    // Any expression containing awaits lowers to a state sequence: awaits hoist
    // into synthesized frame temps (they live across suspensions by definition),
    // C#'s left-to-right evaluation is preserved by hoisting await-free operands
    // that precede a later await, and the short-circuit operators become control
    // flow - `a || b` / `a && b` / `c ? x : y` evaluate their right side in a
    // separate state only when the left side does not decide. Both emission modes
    // share this: the temps are ordinary frame slots and the branches are the
    // standard transition strings.
    private readonly List<(string Name, ITypeSymbol? Type)> _exprTempDecls = new();
    private readonly Dictionary<string, string> _tempSlot = new();   // colored by ComputeFrameSlots
    private readonly List<string> _gcSlots = new();   // the frame's collected-pointer slots (docs/gc.md), by ComputeFrameSlots












    private void GenerateConstructorImpl(string className, ConstructorDeclarationSyntax ctor)
    {
        var parms = GenerateParameterList(ctor.ParameterList);
        if (CppConstructors.Tag(_model.GetDeclaredSymbol(ctor)) is { } tag) parms = $"{tag}, {parms}";
        var simple = SimpleName(className);
        var init = ctor.Initializer != null ? GenerateConstructorInitializer(ctor.Initializer, className) : "";

        if (ctor.Body != null) { RestoreBuilt(ctor); _syncBody = true; }
        ResetLineDirective();
        EmitLineDirective(ctor);
        WriteLine($"{className}::{simple}({parms}){init}");
        WriteLine("{");
        _indent++;
        if (ctor.Body != null)
            PrintBuiltBody();
        _indent--;
        WriteLine("}");
        _sb.AppendLine();
    }

    private static string SimpleName(string className)
        => className.Contains("::") ? className[(className.LastIndexOf("::") + 2)..] : className;

    // C# allows only : base(...) / : this(...). C++ names the target explicitly:
    // the base class for base(...), the class itself (a delegating ctor) for this(...).
    private string GenerateConstructorInitializer(ConstructorInitializerSyntax init, string className)
    {
        var target = init.IsKind(SyntaxKind.ThisConstructorInitializer) ? SimpleName(className) : BaseClassName(init);
        return target == null ? "" : $" : {target}({Chained(init, target)})";
    }

    private string? BaseClassName(SyntaxNode init)
    {
        // Resolve the base through the constructor's SYMBOL, not its syntactic
        // ancestor: a partial class's base clause may live in another file's half.
        if (init.Ancestors().OfType<ConstructorDeclarationSyntax>().FirstOrDefault() is not { } ctor
            || _model.GetDeclaredSymbol(ctor) is not IMethodSymbol m)
            return null;
        return m.ContainingType.BaseType is { TypeKind: TypeKind.Class, SpecialType: SpecialType.None } bt
            ? _typeMapper.MapObject(bt) : null;
    }

    private void GeneratePropertyImpl(string className, PropertyDeclarationSyntax prop)
    {
        if (prop.AccessorList == null) return;
        var type = MapType(prop.Type);
        // A static member function cannot be const; only instance getters are const.
        var constKw = HasModifier(prop, SyntaxKind.StaticKeyword) ? "" : " const";

        foreach (var accessor in prop.AccessorList.Accessors)
        {
            if (accessor.Body == null) continue;
            // Each accessor is its own body (its own BuildStates/BeginBody):
            // temp/label numbering and the jump-scope fact must not leak from
            // the previously generated member.
            if (accessor.IsKind(SyntaxKind.GetAccessorDeclaration))
            {
                RestoreBuilt(accessor);
                _syncBody = true;
                ResetLineDirective();
                EmitLineDirective(accessor);
                WriteLine($"{type} {className}::{prop.Identifier.Text}(){constKw}");
                WriteLine("{");
                _indent++;
                PrintBuiltBody();
                _indent--;
                WriteLine("}");
                _sb.AppendLine();
            }
            else if (accessor.Kind() is SyntaxKind.SetAccessorDeclaration or SyntaxKind.InitAccessorDeclaration)
            {
                RestoreBuilt(accessor);
                _syncBody = true;
                ResetLineDirective();
                EmitLineDirective(accessor);
                WriteLine($"void {className}::{prop.Identifier.Text}({type} value)");
                WriteLine("{");
                _indent++;
                PrintBuiltBody();
                _indent--;
                WriteLine("}");
                _sb.AppendLine();
            }
        }
    }

    // Packs a return value. When the type is exactly two word-sized fields, the
    // words are composed directly via __minute_pack2 - copying through memory
    // forces a stack spill + reload that this avoids (see docs/pilot/ringbuffer).
    private string PackedReturn(ExpressionSyntax expr)
    {
        // Instance fields including inherited ones (base first - declaration order
        // is layout order, e.g. Buffer : Span returns Span's words).
        var fields = AllInstanceFields(_packedReturnSymbol);
        bool decomposable = _packedReturnWords == 2 && fields is { Count: 2 } && fields.All(IsWordField);

        if (!decomposable)
            return $"{{ auto&& __v = {TranslateExpression(expr)}; "
                 + "__minute_packed2 __p {}; __builtin_memcpy(&__p, &__v, sizeof __v); return __p; }";

        if (expr is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.DefaultLiteralExpression)
            || expr is DefaultExpressionSyntax)
            return "return __minute_pack2(0, 0);";

        return $"{{ auto&& __v = {TranslateExpression(expr)}; "
             + $"return __minute_pack2((uintptr_t)__v.{fields![0].Name}, (uintptr_t)__v.{fields![1].Name}); }}";
    }

    // PackedReturn as deferred IR parts: the same three shapes, but the value
    // is an ExprPart rendered post-analysis (a terminator carries no eager
    // text). RenderTerm prints these verbatim for a packed sync body.
    private List<object> PackedReturnParts(ExpressionSyntax expr)
    {
        var fields = AllInstanceFields(_packedReturnSymbol);
        bool decomposable = _packedReturnWords == 2 && fields is { Count: 2 } && fields.All(IsWordField);
        if (!decomposable)
            return P("{ auto&& __v = ", new ExprPart(expr, PartMode.Plain),
                "; __minute_packed2 __p {}; __builtin_memcpy(&__p, &__v, sizeof __v); return __p; }");
        if (expr is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.DefaultLiteralExpression)
            || expr is DefaultExpressionSyntax)
            return P("return __minute_pack2(0, 0);");
        return P("{ auto&& __v = ", new ExprPart(expr, PartMode.Plain),
            $"; return __minute_pack2((uintptr_t)__v.{fields![0].Name}, (uintptr_t)__v.{fields![1].Name}); }}");
    }

    private static List<IFieldSymbol>? AllInstanceFields(ITypeSymbol? type)
    {
        if (type == null) return null;
        var fields = new List<IFieldSymbol>();
        var chain = new Stack<ITypeSymbol>();
        for (var t = type; t != null && t.SpecialType != SpecialType.System_Object; t = t.BaseType)
            chain.Push(t);
        foreach (var t in chain)
            fields.AddRange(t.GetMembers().OfType<IFieldSymbol>()
                .Where(f => !f.IsStatic && !f.IsImplicitlyDeclared));
        return fields;
    }

    // A field that occupies exactly one machine word on every target.
    private static bool IsWordField(IFieldSymbol f)
        => f.Type is IPointerTypeSymbol
        || ObjectModel.IsPointer(f.Type)
        || f.Type.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr;

    // ===== async-specific overrides of the shared code generator =====

    // TAC stepping temps are plain locals; in an async body they land in the current
    // state's sink like any other instruction. A temp line carries the refs rendered
    // into it - the framed reads it consumes are attributed to the line where they
    // physically occur. (An await-free statement renders entirely within one state,
    // so a plain-local temp can never cross a suspension point.)
    protected override void WriteRaw(string line)
    {
        if (_stateSink != null) SinkAdd(line);
        else base.WriteRaw(line);
    }

    // Inside an async body, references to framed locals go through the frame. Each
    // such reference is recorded (during the analysis pass) as a read - or, when this
    // is the target of a simple assignment, the write we record explicitly instead.
    protected override string TranslateIdentifier(IdentifierNameSyntax id)
    {
        // worker body: parameters live in the wcb (snapshotted by the entry);
        // locals are real stack locals and render as themselves
        if (_workerType != null && _model.GetSymbolInfo(id).Symbol is IParameterSymbol wp)
            return $"f.{wp.Name}";
        if (_inAsync && _frameLocals.Count > 0)
        {
            var symbol = _model.GetSymbolInfo(id).Symbol;
            // the walk counts a use of an alias as a use of the locals it leads into (BodyIrBuilder.WalkRefs): the check has to see the same
            var named = _recording && symbol is ILocalSymbol
                ? string.Concat(Views.Named(id, _model, MiddleEnd.OwnsReturn).Where(_frameLocals.Contains).Select(n => Ref(Slot(n), write: false)))
                : "";
            if (symbol != null && _frameLocals.Contains(symbol))
            {
                var slot = Slot(symbol);
                // The assignment target renders first; consume the one-shot suppress
                // so a same-symbol read on the RHS still renders as a read.
                if (SymbolEqualityComparer.Default.Equals(symbol, _suppressRead))
                {
                    _suppressRead = null;
                    return Ref(slot, write: true) + named;
                }
                return Ref(slot, write: false) + named;
            }
            if (named.Length > 0) return base.TranslateIdentifier(id) + named;
        }
        return base.TranslateIdentifier(id);
    }

    // A simple `x = ...` assignment to a framed local: its target is a definite write
    // (a kill). Compound and non-identifier targets stay reads via the base path.
    protected override CppExpr Assignment(AssignmentExpressionSyntax assign) => RecordingWrite(assign, () => base.Assignment(assign));

    // A simple store into a framed local is its write, not a read: the target's render records it so.
    private CppExpr RecordingWrite(AssignmentExpressionSyntax assign, Func<CppExpr> store)
    {
        if (!(_recording && assign.OperatorToken.IsKind(SyntaxKind.EqualsToken)
            && assign.Left is IdentifierNameSyntax
            && _model.GetSymbolInfo(assign.Left).Symbol is { } lsym
            && _frameLocals.Contains(lsym)))
            return store();
        var prev = _suppressRead;
        _suppressRead = lsym;
        var s = store();   // LHS render records the write
        _suppressRead = prev;
        return s;
    }

    // A store's target outside its assignment: the same write the walk records.
    private string Target(ExpressionSyntax lhs)
        => _recording && lhs is IdentifierNameSyntax { Parent: AssignmentExpressionSyntax a }
            && a.Left == lhs && a.OperatorToken.IsKind(SyntaxKind.EqualsToken)
            && _model.GetSymbolInfo(lhs).Symbol is { } sym && _frameLocals.Contains(sym)
            ? Ref(Slot(sym), write: true)
            : Expr(lhs).Under(CppPrec.Or);

    // break/continue that bind to a *state-lowered* loop must jump between
    // states - a plain break/continue would bind to the emitted state-machine
    // switch (continue replays the current state forever). A loop without
    // awaits is emitted as real C++, where the plain forms are correct.
    protected override void GenerateBreak(BreakStatementSyntax stmt)
    {
        if (_inAsync && BodyIrBuilder.BindsToLoweredLoop(stmt, _model) && _loops.Count > 0)
            WriteLine($"{{ {Trans(_loops.Peek().brk)} }}");   // edge: DeferStatement's pre-scan
        else
            base.GenerateBreak(stmt);
    }

    protected override void GenerateContinue(ContinueStatementSyntax stmt)
    {
        if (_inAsync && BodyIrBuilder.BindsToLoweredLoop(stmt, _model) && _loops.Count > 0)
            WriteLine($"{{ {Trans(_loops.Peek().cont)} }}");   // edge: DeferStatement's pre-scan
        else
            base.GenerateContinue(stmt);
    }


    // While lowering a state machine, generated lines are routed to the state sink.
    protected override void WriteLine(string line)
    {
        if (_stateSink != null)
            SinkAdd($"{new string(' ', _indent * 4)}{line}");
        else
            base.WriteLine(line);
    }

    protected override void WriteDirective(string line)
    {
        if (_stateSink != null)
            SinkAdd(line);
        else
            base.WriteDirective(line);
    }

    private static bool HasNonTrivialAccessor(PropertyDeclarationSyntax prop)
        => prop.AccessorList?.Accessors.Any(a => a.Body != null) == true;
}
