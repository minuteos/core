using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

class CppImplementationGenerator : CppCodeGenerator
{
    private readonly TranspilerOptions _options;

    // Async translation state: inside an async body, framed locals are referenced
    // via 'f.'; everything else stays a plain C++ local or parameter.
    private bool _inAsync;
    private bool _syncBody;         // synchronous body built through the per-body IR (no frame, no await cut)
    private bool _framelessAsync;   // frameless specialization: returns emit Complete inline
    private bool _forwardAsync;     // bare Task-returning forwarder: returns forward the task
    private bool _bareTaskMethod;   // framed bare-Task method: `return <task>` is a return-await
    private string? _packedReturnType;   // inside a packed impl: returns are packed
    private ITypeSymbol? _packedReturnSymbol;
    private int _packedReturnWords;
    private HashSet<ISymbol> _frameLocals = new(SymbolEqualityComparer.Default);
    private Dictionary<ISymbol, string> _frameSlot = new(SymbolEqualityComparer.Default);

    // The frame field a framed variable lives in (a shared slot after coloring, or
    // its own name before/without coloring).
    private string Slot(ISymbol sym) => _frameSlot.TryGetValue(sym, out var n) ? n : sym.Name;

    // Async CFG lowering state (see BuildStates).
    private bool _closed;                   // current state ended in a return/transition
    // A state-body instruction: a rendered line (Text), a deferred await-free
    // statement (Stmt) the backend renders after analysis, a deferred parts line
    // (Line), or a typed terminator (Term - docs/tac-ir.md M3). A text
    // instruction's refs are parsed out of the rendered text itself (see
    // Ref/ScanRefs); a deferred statement's refs come from a syntax walk
    // (WalkRefs); a parts/terminator instruction's from its parts - rendering
    // happens once, at emission, when the slot coloring is final. Loop carries
    // the enclosing lowered loop's transition targets for break/continue
    // rendered inside the statement. Edges carries transition targets embedded
    // in the instruction (break/continue jumps, await linkage) - the state CFG
    // derives from Edges plus the terminators (DeriveCfg), nowhere else. Src
    // carries the source statement of a statement-position parts/terminator
    // instruction: its render owes the statement disciplines (#line directive,
    // the jump-scope wrap) the deferred path gets from GenerateStatement.
    private readonly record struct Instr(string? Text, FrameRef[] Refs, StatementSyntax? Stmt = null,
        (int brk, int cont)? Loop = null, object[]? Line = null, DrTerm? Term = null, int[]? Edges = null,
        SyntaxNode? Src = null);

    // A deferred-line part: a raw frame-slot access (rendered as its colored slot) or
    // an expression rendered by the backend in the given mode. Strings pass verbatim.
    private readonly record struct SlotPart(string Raw, bool Write);
    // A declaration target whose shape depends on the (post-walk) framing decision:
    // a framed local renders as its slot access, an unframed one as a typed local.
    private readonly record struct DeclPart(ISymbol Sym, string Unframed);
    // A bare declaration (no initializer): a framed local needs no statement at all
    // (the slot lives in the frame), an unframed one declares the typed local.
    private readonly record struct BareDeclPart(ISymbol Sym, string Unframed);
    private readonly record struct ExprPart(SyntaxNode Node, PartMode Mode);
    private enum PartMode
    {
        Operand,      // SplitOperand: TAC-lowered, parenthesized if non-primary
        Root,         // SplitExpr: TAC-lowered, unparenthesized root
        Stmt,         // statement-position expression: the statement-level split set applies
        Plain,        // TranslateExpression as-is
        AwaitCallee,  // TranslateAwaitCallee
        AwaitArgs,    // ", " + joined TranslateArguments (empty when no args)
        CallArgs,     // joined TranslateArguments, no leading comma (frameless call)
        Result,       // an async result value: folded (Plain) for worker/frameless, split (Root) for framed
    }
    private List<List<Instr>> _stateBodies = new();
    private List<int> _group = new();       // per state: its inline group root (own id for a root/plain state)
    private readonly Dictionary<int, int> _joinOf = new();   // branch-holding state -> structured join (inline if)
    private readonly Dictionary<int, bool> _whileOf = new(); // loop-header block -> rewrite style (call condition)
    private readonly Dictionary<int, (int Header, int Inc, bool HasCond)> _forOf = new();   // init block -> for shape
    private readonly Dictionary<int, (int Footer, int After, bool Rewrite)> _doOf = new();  // body block -> do shape
    private readonly Dictionary<int, string> _foreachOf = new();   // header block -> iteration variable name
    private readonly Dictionary<int, int> _blockOf = new();   // bare-block body entry -> after block (braced print)
    private readonly Dictionary<ISymbol, int> _labelBlocks = new(SymbolEqualityComparer.Default);   // label symbol -> its block
    private readonly Dictionary<int, string> _labelOf = new();     // label block -> printed label name
    private readonly Stack<(int brk, int cont)> _blockLoops = new();   // enclosing dissolved loops (break/continue edges)
    private readonly Stack<(int After, Dictionary<string, int> Cases)> _blockSwitches = new();   // enclosing dissolved switches
    private List<Instr>? _stateSink;        // when set, WriteLine routes here
    private readonly HashSet<int> _backedgeStates = new();   // states with an await-free loop/goto (intra-state backedge)
    private int _curState;

    // ---- Structural liveness analysis (pass 2a) ----
    // The frame-slot analysis reads roles and control-flow directly from the state
    // walk instead of regex-scraping the emitted C++: as each state line is appended
    // its framed reads/writes are captured onto the instruction; the successor
    // edges derive from the recorded instruction stream itself (DeriveCfg).
    // `_recording` is on only during the analysis pass.
    private bool _recording;
    private List<HashSet<int>> _succ = new();                            // per state: successor edges (derived)
    private readonly HashSet<int> _resumeStates = new();                 // states entered by a suspension resume (their __in is a result)
    private ISymbol? _suppressRead;   // a simple-assignment target: its identifier render is the write we record
    private string? _frameType;         // the active framed-async frame struct (pool + linkage sites)

    /// <summary>Whole-program can-throw closure; when absent (a directly
    /// constructed generator), every callee is conservatively throwing.</summary>
    public ThrowAnalyzer? ThrowAnalysis { get; init; }
    private readonly record struct FrameRef(string Name, bool Write, bool Cond);
    private Dictionary<ISymbol, HashSet<int>> _localStates = new(SymbolEqualityComparer.Default);
    private readonly Stack<(int brk, int cont)> _loops = new();
    private ExpressionSyntax? _exprBodyReturn;
    private readonly StatementSyntax _exprBodyMarker = SyntaxFactory.EmptyStatement();

    // Maps each source file's relative path to its generated header path, so a
    // non-primary partial's .cpp can include the header that declares the class.
    public IReadOnlyDictionary<string, string>? SourceHeaders { get; init; }
    private readonly SortedSet<string> _extraIncludes = new();

    public CppImplementationGenerator(TranspilerOptions options, CppTypeMapper typeMapper, SemanticModel model)
        : base(typeMapper, model, options.LineDirectives)
    {
        _options = options;
    }

    public string Generate(CompilationUnitSyntax root, string baseName, string? headerPath = null)
    {
        _sb.Clear();

        var methods = new List<(string Ns, string ClassName, MethodDeclarationSyntax Method)>();
        var ctors = new List<(string Ns, string ClassName, ConstructorDeclarationSyntax Ctor)>();
        var properties = new List<(string Ns, string ClassName, PropertyDeclarationSyntax Prop)>();
        var operators = new List<(string Ns, OperatorDeclarationSyntax Op)>();
        var fields = new List<(string Ns, string ClassName, FieldDeclarationSyntax Field)>();
        var exceptions = new List<(string Ns, string Name)>();

        CollectImplementations(root.Members, "", "", methods, ctors, properties, operators, fields, exceptions);

        if (methods.Count == 0 && ctors.Count == 0 && properties.Count == 0 && operators.Count == 0 && fields.Count == 0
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
        if (methods.Any(m => AsyncClassifier.IsAsync(m.Method, _model)))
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
            .Concat(operators.Select(o => o.Ns))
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
                var pp = MemberMarkers.PlacementParts(field, _model);
                var placement = _options.Backend.Placement(pp.Used, pp.Weak, pp.Section);
                foreach (var v in field.Declaration.Variables)
                {
                    var init = v.Initializer != null ? $" = {TranslateExpression(v.Initializer.Value)}" : "";
                    _sb.AppendLine($"{placement}{ftype} {className}::{v.Identifier.Text}{suffix}{init};");
                }
                _sb.AppendLine();
            }

            foreach (var (_, className, ctor) in ctors.Where(c => c.Ns == nsName))
                GenerateConstructorImpl(className, ctor);
            foreach (var (_, className, method) in methods.Where(m => m.Ns == nsName))
                GenerateMethodImpl(className, method);
            foreach (var (_, op) in operators.Where(o => o.Ns == nsName))
                GenerateOperatorImpl(op);
            foreach (var (_, className, prop) in properties.Where(p => p.Ns == nsName))
                GeneratePropertyImpl(className, prop);

            if (wrapped) { _sb.AppendLine("}"); _sb.AppendLine(); }
        }

        return _sb.ToString();
    }

    private void CollectImplementations(
        SyntaxList<MemberDeclarationSyntax> members,
        string ns,
        string prefix,
        List<(string, string, MethodDeclarationSyntax)> methods,
        List<(string, string, ConstructorDeclarationSyntax)> ctors,
        List<(string, string, PropertyDeclarationSyntax)> properties,
        List<(string, OperatorDeclarationSyntax)> operators,
        List<(string, string, FieldDeclarationSyntax)> fields,
        List<(string, string)> exceptions)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                case NamespaceDeclarationSyntax nsDecl:
                    CollectImplementations(nsDecl.Members, Join(ns, nsDecl.Name), prefix, methods, ctors, properties, operators, fields, exceptions);
                    break;

                case FileScopedNamespaceDeclarationSyntax nsDecl:
                    CollectImplementations(nsDecl.Members, Join(ns, nsDecl.Name), prefix, methods, ctors, properties, operators, fields, exceptions);
                    break;

                case ClassDeclarationSyntax cls:
                    CollectClass(cls, ns, prefix, methods, ctors, properties, operators, fields, exceptions);
                    break;

                case StructDeclarationSyntax str:
                    if (MemberMarkers.IsException(str, _model))
                    {
                        if (!MemberMarkers.IsNativeStub(str, _model))
                            exceptions.Add((ns, str.Identifier.Text));
                        break;
                    }
                    CollectStruct(str, ns, prefix, methods, ctors);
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
        List<(string, OperatorDeclarationSyntax)> operators,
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
        // A partial class is declared in full only in its primary header (the half
        // with the base clause). If this file is a different half, its .cpp must
        // include that primary header or the emitted definitions see no declaration.
        if (SourceHeaders != null && _model.GetDeclaredSymbol(cls) is { } sym
            && sym.DeclaringSyntaxReferences.Length > 1)
        {
            var decls = sym.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<ClassDeclarationSyntax>().ToList();
            var primary = decls.FirstOrDefault(d => d.BaseList != null) ?? decls[0];
            if (primary != cls && SourceHeaders.TryGetValue(primary.SyntaxTree.FilePath, out var ph))
                _extraIncludes.Add(ph);
        }
        var className = prefix + cls.Identifier.Text;
        foreach (var m in cls.Members)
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
                            case MethodDeclarationSyntax method when method.Body is { Statements.Count: > 0 } && method.TypeParameterList == null && !MemberMarkers.ForcesHeaderBody(method, _model) && (!MemberMarkers.IsInlinableBody(method, _model) || MemberMarkers.IsExternC(method, _model)) && !MemberMarkers.IsDeferInline(method, _model):
                                methods.Add((ns, className, method));
                                break;

                            case ConstructorDeclarationSyntax ctor when ctor.Body is { Statements.Count: > 0 } && !MemberMarkers.ForcesHeaderBody(ctor, _model):
                                ctors.Add((ns, className, ctor));
                                break;

                            // Operators are free friend functions; statement bodies go to the .cpp.
                            case OperatorDeclarationSyntax op when op.Body is { Statements.Count: > 0 }:
                                operators.Add((ns, op));
                                break;

                            case PropertyDeclarationSyntax prop when HasNonTrivialAccessor(prop):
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
                                CollectClass(nested, ns, className + "::", methods, ctors, properties, operators, fields, exceptions);
                                break;

                            // A nested struct's statement-bodied members also need
                            // out-of-line definitions; reuse the top-level struct path.
                            case StructDeclarationSyntax nestedStruct:
                                CollectStruct(nestedStruct, ns, className + "::", methods, ctors);
                                break;
                        }
                    }
    }

    private void CollectStruct(
        StructDeclarationSyntax str, string ns, string prefix,
        List<(string, string, MethodDeclarationSyntax)> methods,
        List<(string, string, ConstructorDeclarationSyntax)> ctors)
    {
        if (MemberMarkers.IsNativeStub(str, _model) || str.TypeParameterList != null) return;
        var structName = prefix + str.Identifier.Text;
        foreach (var m in str.Members)
        {
            if (m is MethodDeclarationSyntax method && method.Body is { Statements.Count: > 0 } && method.TypeParameterList == null && !MemberMarkers.ForcesHeaderBody(method, _model) && (!MemberMarkers.IsInlinableBody(method, _model) || MemberMarkers.IsExternC(method, _model)) && !MemberMarkers.IsDeferInline(method, _model))
                methods.Add((ns, structName, method));
            else if (m is ConstructorDeclarationSyntax ctor && ctor.Body is { Statements.Count: > 0 } && !MemberMarkers.ForcesHeaderBody(ctor, _model))
                ctors.Add((ns, structName, ctor));
        }
    }

    // Accumulates a C++ namespace path, mapping C# dotted names to ::.
    private static string Join(string outer, NameSyntax inner)
    {
        var name = inner.ToString().Replace(".", "::");
        return string.IsNullOrEmpty(outer) ? name : $"{outer}::{name}";
    }

    private void GenerateMethodImpl(string className, MethodDeclarationSyntax method)
    {
        if (AsyncClassifier.IsAsync(method, _model))
        {
            GenerateAsyncMethodImpl(className, method);
            return;
        }

        // [ExternC]: a free extern "C" function, the C# identifier as the symbol.
        if (MemberMarkers.IsExternC(method, _model))
        {
            BeginBody(method.Body);
            ResetLineDirective();
            EmitLineDirective(method);
            WriteLine($"__minute_externc {MapType(method.ReturnType)} {method.Identifier.Text}({GenerateParameterList(method.ParameterList)})");
            WriteLine("{");
            _indent++;
            _inFreeFunction = true;
            if (method.Body != null) GenerateBlock(method.Body);
            _inFreeFunction = false;
            _indent--;
            WriteLine("}");
            _sb.AppendLine();
            return;
        }

        // [Operator("op")] escape hatch: a free friend operator, not a Class::method.
        if (MemberMarkers.OperatorToken(method, _model) is string op)
        {
            BeginBody(method.Body);
            ResetLineDirective();
            EmitLineDirective(method);
            WriteLine($"{MapType(method.ReturnType)} operator{op}({GenerateParameterList(method.ParameterList)})");
            WriteLine("{");
            _indent++;
            _inFreeFunction = true;
            if (method.Body != null) EmitSyncBodyViaIr(method.Body);
            _inFreeFunction = false;
            _indent--;
            WriteLine("}");
            _sb.AppendLine();
            return;
        }

        var ret = MapType(method.ReturnType);
        var parms = GenerateParameterList(method.ParameterList);
        var constSuffix = MemberMarkers.IsConst(method, _model) ? " const" : "";
        // The packed split: this is the private impl half; returns are packed.
        int? packedWords = method.ReturnType is NullableTypeSyntax ? null
            : MemberMarkers.PackedWords(_model.GetTypeInfo(method.ReturnType).Type);
        var name = packedWords is int ? $"_{method.Identifier.Text}_impl" : method.Identifier.Text;
        if (packedWords is int and not 2)
            throw new TranspileException(
                $"[Packed({packedWords})]: only 2-word packed returns are supported ({method.Identifier.Text})");
        var retDecl = packedWords is int ? "__minute_packed2" : ret;
        _packedReturnType = packedWords is int ? ret : null;
        _packedReturnSymbol = packedWords is int ? _model.GetTypeInfo(method.ReturnType).Type : null;
        _packedReturnWords = packedWords ?? 0;
        BeginBody(method.Body);
        ResetLineDirective();
        EmitLineDirective(method);
        var mp = MemberMarkers.PlacementParts(method, _model);
        WriteLine($"{_options.Backend.Placement(mp.Used, mp.Weak, mp.Section)}{retDecl} {className}::{name}({parms}){constSuffix}");
        WriteLine("{");
        _indent++;
        if (method.Body != null)
            EmitSyncBodyViaIr(method.Body);
        _indent--;
        WriteLine("}");
        _sb.AppendLine();
        _packedReturnType = null;
    }

    // Builds any synchronous body (method, constructor, operator, accessor)
    // through the same per-body IR the async lowering uses, then prints it in
    // place (docs/tac-ir.md). One group (no await cut), no framing (a used
    // parameter is a real argument, a local a plain C++ local), terminators
    // rendered as plain returns - so the emitted text matches the base
    // emitter's, but every evaluation step and control-flow edge is now an IR
    // node the whole-program analyses can read.
    private void EmitSyncBodyViaIr(BlockSyntax body)
    {
        _syncBody = true;
        BuildAndPrintIr(body, null);
        _syncBody = false;
    }

    // Builds a body into the per-body IR and prints it in place. The ambient
    // flags (_syncBody / _workerType / _framelessAsync / _forwardAsync) select
    // how the terminators render; the build itself is framing-free and the same
    // for every non-framed body.
    private void BuildAndPrintIr(BlockSyntax? body, ExpressionSyntax? exprBody, DrTerm? tailClose = null)
    {
        _localStates = new(SymbolEqualityComparer.Default);
        _tempSlot.Clear();
        _recording = true;
        BuildStates(body, exprBody, tailClose);
        _recording = false;
        _stateSink = null;
        _frameLocals = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        PrintChain(0, stop: -1);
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
        // [Worker]: the stackful lowering - linear body on a private stack.
        if (MemberMarkers.IsWorker(method, _model))
        {
            GenerateWorkerImpl(className, method);
            return;
        }

        // A method that needs no persistent state runs frameless - no pool allocation,
        // no state machine, no step thunk (the MCU-relevant `once` win).
        var shape = AsyncClassifier.Classify(method, _model, _options);
        if (shape != AsyncShape.Framed)
        {
            GenerateFramelessAsyncImpl(className, method, shape);
            return;
        }

        var name = method.Identifier.Text;
        var frameType = $"__frame_{className.Replace("::", "_")}_{name}";
        bool isStatic = HasModifier(method, SyntaxKind.StaticKeyword);
        _frameType = frameType;

        _inAsync = true;
        // A framed bare-Task method: its `return <task>` statements are lowered
        // as return-awaits.
        _bareTaskMethod = !HasModifier(method, SyntaxKind.AsyncKeyword);

        // State bodies run in static frame functions - implicit-this member
        // references render through the captured __self, and static members get
        // class qualification (the free-function rule).
        _asyncSelf = !isStatic ? "__self" : null;
        _inFreeFunction = true;

        // The build walk: lower the statements into state-body instructions - deferred
        // syntax plus parts lines keyed on unique raw slot names (PopulateRawSlots
        // keeps two same-named locals in disjoint scopes distinct) - recording the CFG
        // structurally (successor edges, backedges) and, per local, the states that
        // reference it (_localStates) as it runs.
        _localStates = new(SymbolEqualityComparer.Default);
        PopulateRawSlots(method);
        _tempSlot.Clear();
        _recording = true;
        BuildStates(method.Body, method.ExpressionBody?.Expression);
        _recording = false;
        _stateSink = null;
        DeriveCfg();

        // The framing decision falls out of the walk: a local referenced in >= 2
        // state GROUPS cannot live in one state function (blocks of a group print
        // inline in their root's function, so crossing blocks costs nothing); a
        // used parameter is always framed (the body runs in a separate function,
        // so the entry snapshots it).
        _frameLocals = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var (sym, states) in _localStates)
            if (states.Select(s => _group[s]).Distinct().Count() >= (sym is IParameterSymbol ? 1 : 2))
                _frameLocals.Add(sym);
        if (Environment.GetEnvironmentVariable("CHECK_REFS") != null) ValidateRefs();

        // Analyze: liveness over the recorded refs (filtered to the framed set), then
        // slot coloring - framed variables of the same type whose live ranges never
        // overlap share one slot. Emission renders each instruction post-coloring.
        var frameDecls = ComputeFrameSlots(method);

        // The reachable states, from the structural CFG (state 0 is the entry). Split
        // mode keeps a referenced-but-empty state as an unreachable stub.
        var referenced = new HashSet<int> { 0 };
        foreach (var e in _succ) referenced.UnionWith(e);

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
        var name = method.Identifier.Text;
        var states = _stateBodies;

        // frame struct: global namespace (befriended by the class), states as statics
        WriteLine($"struct {frameType}");
        WriteLine("{");
        _indent++;
        WriteLine($"_DrLink __dr;{selfDecl}{extra}");
        for (int i = 0; i < states.Count; i++)
            if (_group[i] == i && (states[i].Count > 0 || referenced.Contains(i)))
                WriteLine($"static async_res_t s{i}(void* __base, async_res_t __in);");
        _indent--;
        WriteLine("};");
        _sb.AppendLine();

        // Only group roots become state functions; member blocks print inline
        // through the chain (PrintChain re-folds the structured shapes).
        for (int i = 0; i < states.Count; i++)
        {
            if (_group[i] != i) continue;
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
        WriteLine($"auto* __f = ({frameType}*)_drEnter(MemPoolGet<{frameType}>(), __ret, __retf);");
        if (!isStatic) WriteLine("__f->__self = this;");
        foreach (var p in method.ParameterList.Parameters)
            if (_model.GetDeclaredSymbol(p) is IParameterSymbol ps && _frameLocals.Contains(ps))
            {
                if (_typeMapper.MapType(ps.Type) == "va_list")
                    WriteLine($"va_copy(__f->{Slot(ps)}, {ps.Name});");
                else
                    WriteLine($"__f->{Slot(ps)} = {ps.Name};");
            }
        WriteLine($"return {frameType}::s0(__f, {{}});");
        _indent--;
        WriteLine("}");
        _sb.AppendLine();
    }

    // Frameless async: the entry runs the body directly (no frame, no state machine).
    // No-suspend returns Complete inline; a tail suspend returns the wait directly, and
    // the caller's next2 continuation completes it on resume.
    private void GenerateFramelessAsyncImpl(string className, MethodDeclarationSyntax method, AsyncShape shape)
    {
        _inAsync = true;
        _framelessAsync = true;
        _frameLocals = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        BeginBody(method.Body);   // else temp numbering/jump-scope leak from the previous member

        var entryParms = GenerateParameterList(method.ParameterList);
        // A forwarder passes its call linkage through, so it names the parameters.
        var callerParam = shape == AsyncShape.Forward ? "_drState __ret, void* __retf" : "_drState, void*";
        var sig = string.IsNullOrEmpty(entryParms) ? callerParam : $"{callerParam}, {entryParms}";
        ResetLineDirective();
        EmitLineDirective(method);
        WriteLine($"async_res_t {className}::{method.Identifier.Text}({sig})");
        WriteLine("{");
        _indent++;

        // Every frameless body builds the per-body IR (docs/tac-ir.md): no frame
        // and no await cut - NoSuspend/Forward have no await at all, TailSuspend's
        // single await is its tail terminator - so the await-free walk covers the
        // whole body and the shape only picks the terminator.
        if (shape == AsyncShape.Forward)
        {
            _forwardAsync = true;
            if (method.ExpressionBody != null)
                WriteLine(ForwardReturn(method.ExpressionBody.Expression));   // arrow: no body
            else
                BuildAndPrintIr(method.Body, null);   // returns close as DrRaw(ForwardReturn)
            _forwardAsync = false;
        }
        else if (shape == AsyncShape.TailSuspend)
        {
            // The sole tail await is the last statement's expression, or the arrow
            // body; the leading statements (if any) build the IR before it.
            var inv = method.Body is { Statements: [.., ExpressionStatementSyntax last] }
                ? (InvocationExpressionSyntax)((AwaitExpressionSyntax)last.Expression).Expression
                : (InvocationExpressionSyntax)((AwaitExpressionSyntax)method.ExpressionBody!.Expression).Expression;
            var kind = AsyncClassifier.SuspendKind(inv, _model, _options);
            BuildAndPrintIr(method.Body, null, new DrRaw(P("return _ASYNC_RES(", IntrinsicArgParts(inv, kind),
                $", AsyncResult::{SuspendLowering(kind).Result});")));
        }
        else if (method.ExpressionBody != null)
        {
            // A void-typed body expression (e.g. `=> Toggle();`) can't be cast to the
            // result word; run it as a statement, then complete with 0.
            var bodyExpr = method.ExpressionBody.Expression;
            if (_model.GetTypeInfo(bodyExpr).Type is { SpecialType: SpecialType.System_Void })
            {
                WriteLine($"{TranslateExpression(bodyExpr)};");
                WriteLine("return _ASYNC_RES(0, AsyncResult::Complete);");
            }
            else
                WriteLine($"return _ASYNC_RES((intptr_t)({TranslateExpression(bodyExpr)}), AsyncResult::Complete);");
        }
        else
            BuildAndPrintIr(method.Body, null);   // NoSuspend block; fall-off closes as Complete

        _indent--;
        WriteLine("}");
        _sb.AppendLine();
        _framelessAsync = false;
        _inAsync = false;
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
        var name = method.Identifier.Text;
        var wkType = $"__wk_{className.Replace("::", "_")}_{name}";
        bool isStatic = HasModifier(method, SyntaxKind.StaticKeyword);
        BeginBody(method.Body);   // else temp numbering/jump-scope leak from the previous member
        _workerType = wkType;
        _inFreeFunction = true;
        _asyncSelf = isStatic ? null : "__self";

        var selfDecl = isStatic ? "" : $" {className}* __self;";
        var paramDecls = string.Concat(method.ParameterList.Parameters.Select(p =>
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
        EmitWorkerBodyViaIr(method);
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
        WriteLine($"auto* __w = ({wkType}*)_wkEnter(MemPoolGet<{wkType}>(), __ret, __retf, &{wkType}::__body);");
        if (!isStatic) WriteLine("__w->__self = this;");
        foreach (var p in method.ParameterList.Parameters)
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

    // Builds a worker body through the per-body IR: like the sync path (one
    // group, no framing, the body's awaits stay inline via TranslateAwait), but
    // its terminators pack the worker result (RenderTerm's _workerType branch),
    // and the fall-off close is the worker's `_ASYNC_RES(0, Complete)`.
    private void EmitWorkerBodyViaIr(MethodDeclarationSyntax method)
        => BuildAndPrintIr(method.Body, method.ExpressionBody?.Expression);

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

        if (TryGetSuspendIntrinsic(inv, out var kind))
            return $"_wkYield(_ASYNC_RES({IntrinsicArg(inv, kind)}, AsyncResult::{SuspendLowering(kind).Result}))";

        var sym = _model.GetSymbolInfo(inv).Symbol as IMethodSymbol;
        bool asyncOnce = AsyncClassifier.IsAsyncOnceCallee(inv, _model);
        if (!asyncOnce && !IsTranspiledCallee(inv))
            throw new TranspileException(
                $"awaiting a native method '{inv.Expression}' at {inv.GetLocation().GetLineSpan()} is not supported - "
                + "v2 has no native async ABI; awaitables must be transpiled source, a suspend intrinsic, or an [AsyncOnce] wait");

        var callee = TranslateAwaitCallee(inv.Expression);
        var args = string.Join(", ", TranslateArguments(inv));
        string call = asyncOnce && AsyncClassifier.IsAsyncOnce(sym)
            ? $"{callee}({args})"
            : $"{callee}(&_wkResume, __base{(args.Length > 0 ? ", " + args : "")})";
        bool canThrow = !asyncOnce && (ThrowAnalysis?.CanThrow(sym) ?? true);

        var t = _model.GetTypeInfo(awaitExpr).Type;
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
    // called with our caller frame passed through, a suspend intrinsic returns
    // its wait, and a completed-task factory returns Complete.
    private List<object> ForwardReturnParts(ExpressionSyntax expr)
    {
        if (expr is InvocationExpressionSyntax inv && _model.GetSymbolInfo(inv).Symbol is IMethodSymbol m)
        {
            if (AsyncClassifier.IsSuspendIntrinsic(inv, _model, _options))
            {
                var kind = AsyncClassifier.SuspendKind(inv, _model, _options);
                return P("return _ASYNC_RES(", IntrinsicArgParts(inv, kind),
                    $", AsyncResult::{SuspendLowering(kind).Result});");
            }
            if (m is { Name: "FromResult", ContainingType.Name: "Task" or "ValueTask" })
                return P("return _ASYNC_RES((intptr_t)(",
                    new ExprPart(inv.ArgumentList.Arguments[0].Expression, PartMode.Plain), "), AsyncResult::Complete);");
            // An async_once intrinsic is a frameless call - nothing to link.
            if (AsyncClassifier.IsAsyncOnce(m))
                return P("return ", new ExprPart(inv.Expression, PartMode.AwaitCallee),
                    "(", new ExprPart(inv, PartMode.CallArgs), ");");
            // A transpiled async child: pass our call linkage straight through, so
            // the child completes directly into the original caller.
            if (m.DeclaringSyntaxReferences.Length > 0 && (m.IsAsync || m.ReturnType.Name is "Task" or "ValueTask"))
                return P("return ", new ExprPart(inv.Expression, PartMode.AwaitCallee),
                    "(__ret, __retf", new ExprPart(inv, PartMode.AwaitArgs), ");");
        }
        if (_model.GetSymbolInfo(expr).Symbol is { Name: "CompletedTask" })
            return P("return _ASYNC_RES(0, AsyncResult::Complete);");

        throw new TranspileException(
            $"unsupported Task return at {expr.GetLocation().GetLineSpan()} - a bare Task-returning "
            + "method must forward to an async method, a suspend intrinsic, or Task.FromResult/CompletedTask");
    }

    private string ForwardReturn(ExpressionSyntax expr) => ComposeParts(ForwardReturnParts(expr).ToArray());

    // Assigns each framed variable to a frame slot, sharing a slot between same-typed
    // variables whose live ranges never overlap (interference-graph coloring over the
    // state CFG). Fills _frameSlot and returns the frame field declarations.
    // Gives each framed variable a unique raw slot name (its C# name, suffixed on a
    // collision) into _frameSlot before the analysis pass. Two locals of the same name
    // in disjoint scopes are distinct symbols but share a name, so keying the liveness
    // on the bare name would conflate them (and crash the vars->symbol map); the raw
    // name disambiguates them. Same declaration order as ComputeFrameSlots.
    private void PopulateRawSlots(MethodDeclarationSyntax method)
    {
        _frameSlot = new(SymbolEqualityComparer.Default);
        var used = new HashSet<string>();
        void Assign(ISymbol sym)
        {
            var name = sym.Name;
            for (int i = 2; !used.Add(name); i++) name = $"{sym.Name}_{i}";
            _frameSlot[sym] = name;
        }
        foreach (var p in method.ParameterList.Parameters)
            if (_model.GetDeclaredSymbol(p) is IParameterSymbol ps) Assign(ps);
        if (method.Body != null)
            foreach (var d in method.Body.DescendantNodes().OfType<VariableDeclaratorSyntax>())
                if (_model.GetDeclaredSymbol(d) is ILocalSymbol l) Assign(l);
    }

    private List<string> ComputeFrameSlots(MethodDeclarationSyntax method)
    {
        // Framed variables in declaration order (params, then locals), with C++ type.
        // The analysis keyed each ref on Slot(sym) - the disambiguated raw name from
        // PopulateRawSlots - so vars key on the same, letting two same-named locals in
        // disjoint scopes get their own slots instead of colliding.
        var vars = new List<(ISymbol? sym, string name, string type)>();
        foreach (var p in method.ParameterList.Parameters)
            if (_model.GetDeclaredSymbol(p) is IParameterSymbol ps && _frameLocals.Contains(ps))
                vars.Add((ps, Slot(ps), MemberMarkers.CppTypeOf(p, _model) ?? _typeMapper.MapType(ps.Type)));
        if (method.Body != null)
            foreach (var d in method.Body.DescendantNodes().OfType<VariableDeclaratorSyntax>())
                if (_model.GetDeclaredSymbol(d) is ILocalSymbol l && _frameLocals.Contains(l))
                    vars.Add((l, Slot(l), _typeMapper.MapType(l.Type)));
        // decomposition temps color exactly like locals: their reads and writes are
        // parsed out of the instruction text as `__xN` refs like any other slot.
        foreach (var (name, type) in _exprTempDecls)
            vars.Add((null, name, type));

        _frameSlot = new(SymbolEqualityComparer.Default);
        _tempSlot.Clear();
        _slotByRaw.Clear();
        if (vars.Count == 0) return new();

        var names = vars.Select(v => v.name).ToHashSet();
        int n = _succ.Count;

        // The CFG (successor edges) and per-instruction framed refs were captured
        // structurally by the analysis pass (2a) as it walked - edges at each
        // transition, roles at each reference. Per state, the ordered instructions
        // that carry any framed refs are the def/use substrate the liveness and
        // interference run on. An instruction is atomic: a deferred statement may
        // interleave reads and writes of several variables internally, so its refs
        // stand together.
        var succ = _succ;
        var stateRefs = new List<FrameRef[][]>();
        for (int s = 0; s < n; s++)
            stateRefs.Add(_stateBodies[s]
                .Select(i => i.Refs.Where(r => names.Contains(r.Name)).ToArray())
                .Where(rs => rs.Length > 0).ToArray());

        // Per-state gen/kill from the instruction walk. A write kills only when it
        // definitely executes (not under await-free conditional control flow); a
        // read generates upstream liveness unless an earlier instruction already
        // killed its name. In a backedge state (an intra-state loop/goto re-executes
        // earlier instructions) order is meaningless, so every use generates.
        var gen = new List<HashSet<string>>();
        var kill = new List<HashSet<string>>();
        for (int s = 0; s < n; s++)
        {
            gen.Add(new()); kill.Add(new());
            bool ordered = !_backedgeStates.Contains(s);
            foreach (var refs in stateRefs[s])
            {
                foreach (var r in refs)
                    if ((!r.Write || r.Cond) && !(ordered && kill[s].Contains(r.Name))) gen[s].Add(r.Name);
                foreach (var r in refs)
                    if (r.Write && !r.Cond) kill[s].Add(r.Name);
            }
        }

        // Backward liveness fixpoint.
        var liveIn = new List<HashSet<string>>();
        var liveOut = new List<HashSet<string>>();
        for (int s = 0; s < n; s++) { liveIn.Add(new()); liveOut.Add(new()); }
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int s = 0; s < n; s++)
            {
                var outSet = new HashSet<string>();
                foreach (var t in succ[s]) outSet.UnionWith(liveIn[t]);
                var inSet = new HashSet<string>(gen[s]);
                foreach (var v in outSet) if (!kill[s].Contains(v)) inSet.Add(v);
                if (!outSet.SetEquals(liveOut[s])) { liveOut[s] = outSet; changed = true; }
                if (!inSet.SetEquals(liveIn[s])) { liveIn[s] = inSet; changed = true; }
            }
        }

        if (Environment.GetEnvironmentVariable("DUMP_COLOR") != null)
        {
            for (int s = 0; s < n; s++)
                Console.Error.WriteLine($"s{s}{(_resumeStates.Contains(s) ? "(resume)" : "")}: succ=[{string.Join(",", succ[s])}] gen=[{string.Join(",", gen[s])}] kill=[{string.Join(",", kill[s])}] liveIn=[{string.Join(",", liveIn[s])}] liveOut=[{string.Join(",", liveOut[s])}]");
        }

        // Interference from per-instruction defs and uses (replacing the M1 line-
        // interval heuristic): walking a state's instructions backward from its
        // live-out, every write conflicts with what is live after its instruction
        // and with the instruction's other refs (atomicity again), then
        // unconditional writes kill and uses revive. A kill splits a live range, so
        // a value redefined after another dies can share its slot even with
        // references between them; a dead store still conflicts with everything
        // live across it (the store executes regardless of who reads it).
        var conflict = names.ToDictionary(x => x, _ => new HashSet<string>());
        void Interfere(string a, string b)
        {
            if (a != b) { conflict[a].Add(b); conflict[b].Add(a); }
        }
        void InterfereAll(HashSet<string> set)
        {
            var arr = set.ToList();
            for (int i = 0; i < arr.Count; i++)
                for (int j = i + 1; j < arr.Count; j++)
                    Interfere(arr[i], arr[j]);
        }
        for (int s = 0; s < n; s++)
        {
            if (_backedgeStates.Contains(s))
            {
                // re-execution defeats the ordered walk: everything referenced or
                // live in the state interferes pairwise
                var all = new HashSet<string>(liveIn[s]);
                all.UnionWith(liveOut[s]);
                foreach (var refs in stateRefs[s]) foreach (var r in refs) all.Add(r.Name);
                InterfereAll(all);
                continue;
            }
            var live = new HashSet<string>(liveOut[s]);
            for (int k = stateRefs[s].Length - 1; k >= 0; k--)
            {
                var refs = stateRefs[s][k];
                foreach (var w in refs)
                {
                    if (!w.Write) continue;
                    foreach (var v in live) Interfere(w.Name, v);
                    foreach (var o in refs) Interfere(w.Name, o.Name);
                }
                foreach (var r in refs) if (r.Write && !r.Cond) live.Remove(r.Name);
                foreach (var r in refs) if (!r.Write || r.Cond) live.Add(r.Name);
            }
        }

        // The entry seeds every framed parameter into the frame before state 0
        // runs - each seeding store is a def at entry, so parameters interfere
        // with each other and with everything live into state 0 (a parameter dead
        // at entry must still not land in a slot the seeding order then clobbers).
        var entryLive = new HashSet<string>(liveIn[0]);
        foreach (var (sym, name, _) in vars)
            if (sym is IParameterSymbol) entryLive.Add(name);
        InterfereAll(entryLive);

        // Greedy coloring: reuse the first same-typed slot with no conflicting member.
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
        }
        return decls;
    }

    // ===== Async control-flow lowering (CFG -> states) =====
    // One walk builds the states; the framing decision and slot coloring run over
    // record which states each local is referenced in, then again to emit. Both
    // passes allocate states in the same order, so state numbers match.

    private void BuildStates(BlockSyntax? body, ExpressionSyntax? exprBody, DrTerm? tailClose = null)
    {
        _stateBodies = new();
        _group = new();
        _joinOf.Clear();
        _whileOf.Clear();
        _forOf.Clear();
        _doOf.Clear();
        _foreachOf.Clear();
        _blockOf.Clear();
        _labelBlocks.Clear();
        _labelOf.Clear();
        _blockLoops.Clear();
        _blockSwitches.Clear();
        _backedgeStates.Clear();
        _resumeStates.Clear();
        BeginBody(body);   // per pass, so 2a and 2b emit identical temp names
        _condDepth = 0;
        _loops.Clear();
        _exprTempDecls.Clear();
        _exprTempN = 0;
        SwitchTo(NewState());   // state 0

        // Used parameters are snapshotted into the frame by the entry, not here, so
        // the body needs no parameter handling - references to framed parameters go
        // through the frame like any other framed symbol.

        if (body != null && tailClose != null)
            // a frameless tail suspend: the last statement IS the tail the caller
            // closes with, so only the leading (await-free) statements build here
            for (int i = 0; i < body.Statements.Count - 1; i++)
                EmitStatement(body.Statements[i]);
        else if (body != null)
            EmitStmts(body.Statements);
        else if (_workerType != null && exprBody != null)
        {
            // a worker's expression body packs the value like a worker return
            // (its await stays inline); built from the in-tree expression - a
            // synthesized ReturnStatement would reparent it out of the tree
            RecordRefs(exprBody, _curState);
            CloseTerm(new DrComplete(P("(intptr_t)(", new ExprPart(exprBody, PartMode.Plain), ")")));
        }
        else if (exprBody != null)
            EmitStatement(SyntaxFactoryReturn(exprBody));

        if (!_closed && tailClose != null)
            CloseTerm(tailClose);
        // A sync body falls off its end like the base emitter (no trailing
        // return); only the framed/frameless async lowerings must complete.
        else if (!_closed && !_syncBody)
            CloseTerm(new DrComplete(P("0")));
    }

    // Expression-bodied async: handle its single expression as a return.
    private StatementSyntax SyntaxFactoryReturn(ExpressionSyntax expr)
    {
        // The expression stays in the original tree; we only need to route it
        // through the await/return handling, which reads the expression directly.
        _exprBodyReturn = expr;
        return _exprBodyMarker;
    }

    private int NewState()
    {
        _stateBodies.Add(new List<Instr>());
        _group.Add(_stateBodies.Count - 1);
        return _stateBodies.Count - 1;
    }

    // A sub-state block (docs/tac-ir.md M3): a state in the CFG - the analyses
    // see it as any other node - but printed inline in its group root's state
    // function, so it costs no transition. Group membership is transitive: a
    // block opened while lowering inside a block joins the same function.
    private int NewBlock()
    {
        int s = NewState();
        _group[s] = _group[_curState];
        return s;
    }

    // The state CFG, derived from the recorded instruction stream: terminator
    // targets plus per-instruction embedded edges (break/continue jumps, await
    // linkage). Derivation - instead of recording at build sites - attaches
    // every edge to the instruction that carries it, so an edge can never land
    // on the wrong state (decomposition moves branches across states).
    private void DeriveCfg()
    {
        _succ = _stateBodies.Select(_ => new HashSet<int>()).ToList();
        for (int s = 0; s < _stateBodies.Count; s++)
            foreach (var i in _stateBodies[s])
            {
                if (i.Edges != null) _succ[s].UnionWith(i.Edges);
                switch (i.Term)
                {
                    case DrJump j: _succ[s].Add(j.Target); break;
                    case DrGoto g: _succ[s].Add(g.Target); break;
                    case DrBranch b: _succ[s].Add(b.True); _succ[s].Add(b.False); break;
                    case DrDispatch d:
                        foreach (var (_, t) in d.Sections) _succ[s].Add(t);
                        if (!d.HasDefault) _succ[s].Add(d.After);
                        break;
                    case DrSuspend sp: _succ[s].Add(sp.Resume); break;
                }
            }
    }

    private void SwitchTo(int state)
    {
        _curState = state;
        _stateSink = _stateBodies[state];
        _closed = false;
        ResetLineDirective();
    }

    // Appends an emitted line as an instruction, parsing the refs it carries out of
    // its own text. The text keeps its ref sentinels - the analysis colors the slots,
    // then emission expands each sentinel to its final slot (ExpandRefs).
    private void SinkAdd(string line) => _stateSink!.Add(new Instr(line, ScanRefs(line)));

    // Defers an await-free statement as an instruction the backend renders after
    // analysis. Its analysis-relevant facts are captured now, from the syntax: the
    // framed refs (WalkRefs), the transition edges of break/continue statements that
    // bind to a lowered loop, and the backedge flag when it contains an intra-state
    // loop or jump (mirroring the base generator's NoteBackedge sites).
    private void DeferStatement(StatementSyntax stmt)
    {
        var edges = new HashSet<int>();
        foreach (var j in stmt.DescendantNodesAndSelf().OfType<StatementSyntax>())
        {
            if (_loops.Count == 0) break;
            if (j is BreakStatementSyntax && BindsToLoweredLoop(j)) edges.Add(_loops.Peek().brk);
            else if (j is ContinueStatementSyntax && BindsToLoweredLoop(j)) edges.Add(_loops.Peek().cont);
        }
        // Inside a dissolved (block) loop, a contained break/continue renders
        // plain but transfers control across blocks - over-approximated edges
        // (an internal break adds a spurious one; conservative, never unsound).
        if (_blockLoops.Count > 0)
        {
            if (stmt.DescendantNodesAndSelf().OfType<BreakStatementSyntax>().Any()) edges.Add(_blockLoops.Peek().brk);
            if (stmt.DescendantNodesAndSelf().OfType<ContinueStatementSyntax>().Any()) edges.Add(_blockLoops.Peek().cont);
        }
        // Inside a dissolved switch, a rendered break exits to its after block
        // and a goto-case enters the matching section - over-approximate like
        // the loop edges (a break bound to a nested construct adds a spurious
        // outer edge; conservative).
        if (_blockSwitches.Count > 0)
        {
            var (after, cases) = _blockSwitches.Peek();
            if (stmt.DescendantNodesAndSelf().OfType<BreakStatementSyntax>().Any()) edges.Add(after);
            foreach (var g in stmt.DescendantNodesAndSelf().OfType<GotoStatementSyntax>())
                if (g.IsKind(SyntaxKind.GotoCaseStatement) || g.IsKind(SyntaxKind.GotoDefaultStatement))
                {
                    var name = g.Expression != null ? CaseLabelName(TranslateExpression(g.Expression)) : "__case_default";
                    if (cases.TryGetValue(name, out var target)) edges.Add(target);
                }
        }
        // A goto rendered inside this statement can target an OUTER label - one
        // lowered (or about to be) to a label block; the edge rides here. A
        // label declared within the statement itself is internal text.
        foreach (var g in stmt.DescendantNodesAndSelf().OfType<GotoStatementSyntax>())
            if (g.IsKind(SyntaxKind.GotoStatement)
                && _model.GetSymbolInfo(g.Expression!).Symbol is ILabelSymbol ls
                && !(ls.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is { } decl
                     && decl.Span.Start >= stmt.Span.Start && decl.Span.End <= stmt.Span.End))
                edges.Add(LabelBlock(ls, g));
        if (stmt.DescendantNodesAndSelf().Any(n => n is WhileStatementSyntax or DoStatementSyntax
                or ForStatementSyntax or ForEachStatementSyntax or GotoStatementSyntax or LabeledStatementSyntax))
            NoteBackedge();
        RecordRefs(stmt, _curState);   // per-local state counts for the framing decision
        _stateSink!.Add(new Instr(null, WalkRefs(stmt), stmt, _loops.Count > 0 ? _loops.Peek() : null,
            Edges: edges.Count > 0 ? edges.ToArray() : null));
    }

    // The framed refs a statement will render, derived from its syntax. The write
    // role mirrors the render rules: a framed identifier that is the target of a
    // simple `=`, or a framed declarator with an initializer, is a write; everything
    // else (compound targets, ++/--, ref args) reads. The conditional flag mirrors
    // GenerateEmbeddedStatement: a ref inside the embedded body of an if/loop or a
    // switch section may not execute. nameof arguments never render, so no refs.
    private FrameRef[] WalkRefs(SyntaxNode stmt)
    {
        // Unfiltered: framing is decided after the walk, and the coloring filters the
        // refs to the framed names anyway. Ref names are the unique raw slot names.
        bool outerCond = _condDepth > 0;
        var refs = new List<FrameRef>();
        foreach (var node in stmt.DescendantNodesAndSelf(n => !IsNameofCall(n)))
        {
            if (node is IdentifierNameSyntax id)
            {
                if (_model.GetSymbolInfo(id).Symbol is not { } sym
                    || sym is not (ILocalSymbol or IParameterSymbol)) continue;
                bool write = id.Parent is AssignmentExpressionSyntax a && a.Left == id
                    && a.OperatorToken.IsKind(SyntaxKind.EqualsToken);
                refs.Add(new FrameRef(Slot(sym), write, outerCond || UnderConditional(id, stmt)));
            }
            else if (node is VariableDeclaratorSyntax { Initializer: not null } d
                && _model.GetDeclaredSymbol(d) is ILocalSymbol ds)
                refs.Add(new FrameRef(Slot(ds), true, outerCond || UnderConditional(d, stmt)));
        }
        return refs.ToArray();
    }

    private bool IsNameofCall(SyntaxNode n)
        => n is InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } } inv
        && _model.GetConstantValue(inv).HasValue;

    // Whether `node` sits in a conditionally-executed position within `root`: the
    // embedded body of an if/else/loop, or a switch section.
    private static bool UnderConditional(SyntaxNode node, SyntaxNode root)
    {
        for (var n = node; n != root && n != null; n = n.Parent)
        {
            bool embedded = n.Parent switch
            {
                IfStatementSyntax i => n == i.Statement,
                ElseClauseSyntax => true,
                WhileStatementSyntax w => n == w.Statement,
                DoStatementSyntax d => n == d.Statement,
                ForStatementSyntax f => n == f.Statement,
                ForEachStatementSyntax fe => n == fe.Statement,
                SwitchSectionSyntax => true,
                _ => false,
            };
            if (embedded) return true;
        }
        return false;
    }

    private const char RefOpen = '\x01', RefClose = '\x02';

    // Renders a framed-slot access. At emission (recording off) it is the plain
    // colored slot access. During the build walk it renders a sentinel carrying the
    // ref - which, after the parts conversion, only happens inside the CHECK_REFS
    // scratch renders, where ScanRefs compares the rendered refs against the walked
    // ones. The sentinel is a validation harness, not a carrier.
    private string Ref(string slot, bool write)
        => _recording
            ? $"{RefOpen}{(write ? (_condDepth > 0 ? 'W' : 'w') : (_condDepth > 0 ? 'R' : 'r'))}{slot}{RefClose}"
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
            refs.Add(new FrameRef(line[(i + 2)..end], role is 'w' or 'W', role is 'W' or 'R'));
            i = end;
        }
        return refs.ToArray();
    }

    // The refs a deferred line carries: its slot parts, plus a syntax walk of each
    // deferred expression part.
    private FrameRef[] PartsRefs(IReadOnlyList<object> parts)
    {
        var refs = new List<FrameRef>();
        foreach (var p in parts)
        {
            if (p is SlotPart sp) refs.Add(new FrameRef(sp.Raw, sp.Write, _condDepth > 0));
            else if (p is DeclPart dp) refs.Add(new FrameRef(Slot(dp.Sym), true, _condDepth > 0));
            // a bare declaration renders no access, so it carries no ref
            else if (p is ExprPart ep) refs.AddRange(WalkRefs(ep.Node));
        }
        return refs.ToArray();
    }

    // Builds a parts list, splicing nested lists (the Decompose compositions).
    private static List<object> P(params object?[] xs)
    {
        var l = new List<object>();
        foreach (var x in xs)
        {
            if (x is List<object> inner) l.AddRange(inner);
            else if (x != null) l.Add(x);
        }
        return l;
    }

    // Appends a deferred line (rendered at emission, post-coloring). Edges
    // carries transition targets embedded in the line (await call linkage).
    private void EmitParts(List<object> parts, int[]? edges = null, SyntaxNode? src = null)
        => _stateSink!.Add(new Instr(null, PartsRefs(parts), Line: parts.ToArray(), Edges: edges, Src: src));

    private void CloseParts(List<object> parts) { EmitParts(parts); _closed = true; }

    // The operand parts a terminator carries (null for a plain jump).
    private static List<object>? TermParts(DrTerm term) => term switch
    {
        DrBranch b => b.Cond,
        DrComplete c => c.Value,
        DrRaw r => r.Value,
        DrThrow t => t.Value,
        DrSuspend s => s.Wait,
        DrDispatch d => d.Value,
        _ => null,
    };

    // Closes the state with a typed terminator (docs/tac-ir.md M3); its operand
    // parts carry the refs, its targets feed the derived CFG.
    private void CloseTerm(DrTerm term, SyntaxNode? src = null)
    {
        var parts = TermParts(term);
        _stateSink!.Add(new Instr(null, parts != null ? PartsRefs(parts) : Array.Empty<FrameRef>(), Term: term, Src: src));
        _closed = true;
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
                RenderLine(P("if (", b.Cond, $") {{ {_options.Backend.MustTail} return s{b.True}(__base, __in); }} else {{ {_options.Backend.MustTail} return s{b.False}(__base, __in); }}").ToArray(), src);
                break;
            case DrRaw r:   // a full return statement, already spelled by its parts
                RenderLine(r.Value.ToArray(), src);
                break;
            case DrComplete c when _syncBody:
                RenderLine(c.Value.Count == 0 ? new object[] { "return;" } : P("return ", c.Value, ";").ToArray(), src);
                break;
            case DrComplete c when _workerType != null || _framelessAsync:
                // a worker or frameless body completes with the packed result word
                RenderLine(P("return _ASYNC_RES(", c.Value, ", AsyncResult::Complete);").ToArray(), src);
                break;
            case DrComplete c:
                RenderLine(P($"return _drComplete(MemPoolGet<{_frameType}>(), __base, ", c.Value, ");").ToArray(), src);
                break;
            case DrThrow t when _workerType != null || _framelessAsync:
                RenderLine(P("return _ASYNC_RES(", t.Value, $", (AsyncResult)::kernel::ExceptionType({t.Type}));").ToArray(), src);
                break;
            case DrThrow t:
                RenderLine(P($"return _drThrow(MemPoolGet<{_frameType}>(), __base, ", t.Value, $", ::kernel::ExceptionType({t.Type}));").ToArray(), src);
                break;
            case DrSuspend s:
                // the leaf suspend marks the frame before parking (the realization
                // text of a framed intrinsic suspension - see EmitIntrinsicSuspend)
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
                _ => throw new InvalidOperationException(),
            });
        return sb.ToString();
    }

    private string SlotText(string raw)
        => "f." + (_slotByRaw.TryGetValue(raw, out var slot) ? slot : raw);

    private string RenderPart(ExprPart ep) => ep.Mode switch
    {
        PartMode.Operand => SplitOperand((ExpressionSyntax)ep.Node),
        PartMode.Root => SplitExpr((ExpressionSyntax)ep.Node),
        PartMode.Stmt => StmtExpr((ExpressionSyntax)ep.Node),
        PartMode.Plain => TranslateExpression((ExpressionSyntax)ep.Node),
        PartMode.AwaitCallee => TranslateAwaitCallee((ExpressionSyntax)ep.Node),
        PartMode.AwaitArgs => ((InvocationExpressionSyntax)ep.Node).ArgumentList.Arguments.Count > 0
            ? ", " + string.Join(", ", TranslateArguments((InvocationExpressionSyntax)ep.Node))
            : "",
        PartMode.CallArgs => string.Join(", ", TranslateArguments((InvocationExpressionSyntax)ep.Node)),
        PartMode.Result => _workerType != null || _framelessAsync
            ? TranslateExpression((ExpressionSyntax)ep.Node) : SplitExpr((ExpressionSyntax)ep.Node),
        _ => throw new InvalidOperationException(),
    };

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
                _ => "",
            });
        return sb.ToString();
    }

    // CHECK_REFS=1: after the walk and the framing decision (slots still raw),
    // scratch-renders every instruction with ref sentinels and asserts the refs the
    // instruction carries match what rendering produces. Compared by name+role,
    // filtered to the framed names (only those render as slot accesses); the
    // conditional flag is a build-context fact the scratch render cannot reproduce
    // here, so it is not compared.
    private void ValidateRefs()
    {
        var framed = new HashSet<string>(_frameLocals.Select(Slot));
        var backSnap = new HashSet<int>(_backedgeStates);
        var prevTemp = _tempN;
        var prevLabel = _condLabelN;
        _recording = true;
        foreach (var state in _stateBodies)
            foreach (var instr in state)
            {
                // a terminator's operand parts validate exactly like a line's
                var parts = instr.Line ?? (instr.Term != null ? TermParts(instr.Term)?.ToArray() : null);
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
                    .Select(Key).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                var rendered = scratch.SelectMany(i => i.Refs).Concat(ScanRefs(line))
                    .Where(r => framed.Contains(r.Name))
                    .Select(Key).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                if (!walked.SequenceEqual(rendered))
                    throw new TranspileException(
                        $"ref mismatch: walked=[{string.Join(",", walked)}] rendered=[{string.Join(",", rendered)}]");
            }
        _recording = false;
        _tempN = prevTemp;
        _condLabelN = prevLabel;
        _backedgeStates.Clear();
        _backedgeStates.UnionWith(backSnap);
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
            foreach (var instr in _stateBodies[s])
            {
                if (instr.Term is DrGoto gt)
                {
                    if (instr.Src != null) EmitLineDirective(instr.Src);
                    WriteLine($"goto {_labelOf[gt.Target]};");
                    continue;   // anything after is source-level dead code
                }
                if (instr.Term is DrDispatch disp)
                {
                    s = PrintFoldedSwitch(instr, disp);
                    goto next;
                }
                if (instr.Term is DrBranch w && _whileOf.TryGetValue(s, out var rewrite))
                {
                    PrintFoldedWhile(instr, w, header: s, rewrite);
                    s = w.False;   // the after block
                    goto next;
                }
                if (instr.Term is DrBranch fe && _foreachOf.TryGetValue(s, out var iterName))
                {
                    if (instr.Src != null) EmitLineDirective(instr.Src);
                    WriteLine($"for (auto {iterName} : {ComposeParts(fe.Cond.ToArray())})");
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
                if (instr.Term is DrBranch b && _joinOf.TryGetValue(s, out var join))
                {
                    PrintFoldedIf(instr, b, join);
                    s = join;
                    goto next;
                }
                if (instr.Term is DrJump j && _group[j.Target] == _group[s])
                {
                    if (j.Target == stop) return;
                    if (_forOf.TryGetValue(j.Target, out var ff)) { s = PrintFoldedFor(j.Target, ff); goto next; }
                    if (_doOf.TryGetValue(j.Target, out var dd)) { s = PrintFoldedDo(j.Target, dd); goto next; }
                    if (_blockOf.TryGetValue(j.Target, out var ba)) { s = PrintFoldedBlock(j.Target, ba); goto next; }
                    // the unique fallthrough entry of a label block prints the label
                    if (_labelOf.TryGetValue(j.Target, out var ln)) WriteLine($"{ln}:;");
                    s = j.Target;
                    goto next;
                }
                if (instr.Stmt != null) RenderDeferred(instr);
                else if (instr.Line != null || instr.Term != null) RenderInstr(instr);
                else if (instr.Text != null) WriteLine(ExpandRefs(instr.Text));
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
    private void PrintFoldedIf(Instr instr, DrBranch b, int join)
    {
        if (instr.Src != null) EmitLineDirective(instr.Src);
        int mark = _sb.Length, n0 = _tempN;
        var cond = ComposeParts(b.Cond.ToArray());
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
            WriteLine($"while ({ComposeParts(b.Cond.ToArray())})");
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
        var hInstr = _stateBodies[f.Header].First(i => i.Term is DrBranch);
        var hb = (DrBranch)hInstr.Term!;

        WriteLine("{");
        _indent++;
        foreach (var instr in _stateBodies[init])
            if (instr.Term == null) RenderInstr(instr);
        var incs = string.Join(", ", _stateBodies[f.Inc].Where(i => i.Line != null)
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
        WriteLine($"switch ({ComposeParts(d.Value.ToArray())})");
        WriteLine("{");
        _indent++;
        var jump = _jumpScope;
        _jumpScope = true;
        foreach (var (labels, target) in d.Sections)
        {
            foreach (var label in labels)
            {
                WriteLine(label == "default" ? "default:" : $"case {label}:");
                var caseName = label == "default" ? "__case_default" : CaseLabelName(label);
                if (d.GotoTargets.Contains(caseName))
                    WriteLine($"{caseName}:;");
            }
            _indent++;
            PrintChain(target, stop: -1);
            _indent--;
        }
        _jumpScope = jump;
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
        var fInstr = _stateBodies[d.Footer].First(i => i.Term is DrBranch);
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
            WriteLine($"while ({ComposeParts(fb.Cond.ToArray())});");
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
            WriteLine($"{label}:;");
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
    // prints without the jump-scope disciplines. Returns the after block.
    private int PrintFoldedBlock(int body, int after)
    {
        var jump = _jumpScope;
        _jumpScope = false;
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
        _bareTaskMethod = false;
    }

    // Renders an instruction for emission: each ref sentinel becomes the final
    // (colored) slot access.
    private string ExpandRefs(string line)
    {
        if (!line.Contains(RefOpen)) return line;
        var sb = new System.Text.StringBuilder(line.Length);
        for (int i = 0; i < line.Length; i++)
        {
            int end;
            if (line[i] != RefOpen || (end = line.IndexOf(RefClose, i + 1)) < 0) { sb.Append(line[i]); continue; }
            var name = line[(i + 2)..end];
            sb.Append("f.").Append(_slotByRaw.TryGetValue(name, out var slot) ? slot : name);
            i = end;
        }
        return sb.ToString();
    }

    // Raw (analysis) slot name -> final colored slot, filled by ComputeFrameSlots.
    private readonly Dictionary<string, string> _slotByRaw = new();

    // The base generator emits an await-free loop/goto into the current state: its
    // backedge re-executes earlier instructions, so ordered def/use reasoning is
    // unsound there.
    protected override void NoteBackedge()
    {
        if (_stateSink != null) _backedgeStates.Add(_curState);
    }

    // Emits a rendered text line (its edges, if any, embedded transitions).
    private void Emit(string line, int[]? edges = null)
        => _stateSink!.Add(new Instr(line, ScanRefs(line), Edges: edges));

    // The rendered transition string (see RenderTerm for the musttail rationale);
    // used by the terminator printer and by break/continue jumps embedded inside
    // deferred statement renders.
    private string Trans(int t)
        => $"{_options.Backend.MustTail} return s{t}(__base, __in);";
    private string ContRef(int t)
        => $"&s{t}";

    // An unconditional transition to `target`.
    private void Goto(int target) => CloseTerm(new DrJump(target));

    private void EmitStmts(IEnumerable<StatementSyntax> stmts)
    {
        foreach (var s in stmts)
            EmitStatement(s);
    }

    private void EmitStatement(StatementSyntax stmt)
    {
        // The synthetic marker for an expression body.
        if (ReferenceEquals(stmt, _exprBodyMarker))
        {
            EmitReturnExpr(_exprBodyReturn!);
            return;
        }

        // In a bare-Task method every `return <task>` is lowered as a return-await.
        if (_bareTaskMethod && stmt is ReturnStatementSyntax { Expression: { } re })
        {
            EmitReturnExpr(re);
            return;
        }

        // Await-free statements are emitted as ordinary C++ within the current
        // state. In a bare-Task method a `return <task>` is a return-await (a
        // suspend point), so a statement wrapping one must be state-lowered, not
        // emitted whole - otherwise the nested return reaches the plain generator
        // and mis-calls the child with the wrong ABI. A worker runs linearly on
        // its own stack, so its awaits are inline expressions (TranslateAwait),
        // never state cuts - the whole body takes the await-free path.
        if ((_workerType != null || !StatementContainsAwait(stmt)) && !(_bareTaskMethod && ContainsReturnStatement(stmt)))
        {
            // Straight-line statements are typed/parts instructions (docs/
            // tac-ir.md M3): a statement-position return closes the state as
            // DrComplete, a throw as DrThrow, an expression statement is a
            // rendered parts line. Control-flow statements stay deferred syntax
            // until statement-level blocks land.
            switch (stmt)
            {
                case IfStatementSyntax i:
                    EmitInlineIf(i);
                    return;
                case WhileStatementSyntax w:
                    EmitInlineWhile(w);
                    return;
                case ForStatementSyntax fr:
                    EmitInlineFor(fr);
                    return;
                case DoStatementSyntax d:
                    EmitInlineDo(d);
                    return;
                case ForEachStatementSyntax fe:
                    EmitInlineForeach(fe);
                    return;
                case LabeledStatementSyntax lab:
                    EmitInlineLabel(lab);
                    return;
                case GotoStatementSyntax g when g.IsKind(SyntaxKind.GotoStatement):
                    EmitInlineGoto(g);
                    return;
                case SwitchStatementSyntax sw:
                    EmitInlineSwitch(sw);
                    return;
                case BlockSyntax bl:
                    EmitInlineBlock(bl);
                    return;
                case ExpressionStatementSyntax es:
                    RecordRefs(es, _curState);
                    EmitParts(P(new ExprPart(es.Expression, PartMode.Stmt), ";"), src: es);
                    return;
                case ReturnStatementSyntax r:
                    RecordRefs(r, _curState);
                    if (_syncBody && _packedReturnType != null && r.Expression != null)
                        // a packed impl: DrRaw prints the pack2/memcpy shape verbatim,
                        // matching the base PackedReturn
                        CloseTerm(new DrRaw(PackedReturnParts(r.Expression)), src: r);
                    else if (_syncBody)
                        // a plain return: `return;` or `return <split>;` - the base
                        // emitter's shape, no frame completion (RenderTerm folds it)
                        CloseTerm(r.Expression == null ? new DrComplete(P())
                            : new DrComplete(P(new ExprPart(r.Expression, PartMode.Root))), src: r);
                    else if (_forwardAsync)
                        // a bare-Task forwarder: DrRaw prints the whole forward
                        // statement (child passthrough / intrinsic / completed task)
                        CloseTerm(new DrRaw(ForwardReturnParts(r.Expression!)), src: r);
                    else
                        // the async result value: Result mode resolves at render -
                        // folded for a worker/frameless body (the base emitter's
                        // shape, awaits stay inline), TAC-split for a framed one
                        CloseTerm(r.Expression == null ? new DrComplete(P("0"))
                            : new DrComplete(P("(intptr_t)(", new ExprPart(r.Expression, PartMode.Result), ")")), src: r);
                    return;
                case ThrowStatementSyntax th:
                    if (_syncBody)
                        // kernel exceptions are async results; a sync throw is the
                        // same loud rejection the base emitter raises
                        throw new TranspileException(
                            $"throw outside an async method at {th.GetLocation().GetLineSpan()} - kernel exceptions are async results");
                    EmitSyncThrow(th);
                    return;
                case LocalDeclarationStatementSyntax ld:
                    EmitSyncDecl(ld);
                    return;
            }
            DeferStatement(stmt);
            return;
        }

        switch (stmt)
        {
            case BlockSyntax b: EmitStmts(b.Statements); return;
            case IfStatementSyntax i: EmitIf(i); return;
            case WhileStatementSyntax w: EmitWhile(w); return;
            case DoStatementSyntax d: EmitDo(d); return;
            case ForStatementSyntax fr: EmitFor(fr); return;
            case ReturnStatementSyntax { Expression: AwaitExpressionSyntax } r: EmitReturnExpr(r.Expression!); return;
            default:
                if (GetAwaitShape(stmt) != null) { EmitAwait(stmt); return; }
                if (TryEmitDecomposedStatement(stmt)) return;
                throw new TranspileException(
                    $"await in this position is not supported by the frame lowering at {stmt.GetLocation().GetLineSpan()}");
        }
    }

    private void EmitReturnExpr(ExpressionSyntax expr)
    {
        if (expr is AwaitExpressionSyntax { Expression: InvocationExpressionSyntax awInv })
        {
            EmitAwaitInvocation(awInv, AwaitKind.Return, lhs: null, declLocal: null);
            return;
        }
        if (expr is AwaitExpressionSyntax)
            throw new TranspileException(
                $"only `return await <call>` is supported at {expr.GetLocation().GetLineSpan()} - a stored task cannot be awaited");
        // In a framed bare-Task method, `return <task>` is lowered like `return await`:
        // a completed-task factory completes with the value, an async child is awaited.
        if (_bareTaskMethod && expr is InvocationExpressionSyntax bi && _model.GetSymbolInfo(bi).Symbol is IMethodSymbol bm)
        {
            if (bm is { Name: "FromResult", ContainingType.Name: "Task" or "ValueTask" })
            {
                var v = bi.ArgumentList.Arguments[0].Expression;
                RecordRefs(v, _curState);
                CloseTerm(new DrComplete(P("(intptr_t)(", new ExprPart(v, PartMode.Plain), ")")));
                return;
            }
            EmitAwaitInvocation(bi, AwaitKind.Return, lhs: null, declLocal: null);
            return;
        }
        if (_bareTaskMethod && _model.GetSymbolInfo(expr).Symbol is { Name: "CompletedTask" })
        {
            CloseTerm(new DrComplete(P("0")));
            return;
        }
        // Any other expression here is a task value, not a result value - completing
        // with it would silently return the handle.
        if (_bareTaskMethod)
            throw new TranspileException(
                $"unsupported Task return at {expr.GetLocation().GetLineSpan()} - a bare Task-returning "
                + "method must forward to an async call or Task.FromResult/CompletedTask");
        if (ExprContainsAwait(expr))
        {
            var v = DecomposeTop(expr);
            CloseTerm(new DrComplete(P("(intptr_t)(", v, ")")));
            return;
        }
        RecordRefs(expr, _curState);
        CloseTerm(new DrComplete(P("(intptr_t)(", new ExprPart(expr, PartMode.Plain), ")")));
    }

    // `throw new ExType(value)` at state scope: the typed close (DrThrow,
    // docs/tac-ir.md M3). The value keeps the folded render, matching the
    // in-control-flow throw path (GenerateThrow).
    private void EmitSyncThrow(ThrowStatementSyntax t)
    {
        var parts = ExceptionParts(t)
            ?? throw new TranspileException(
                $"Only `throw new <[Exception] type>(value)` is supported, at {t.GetLocation().GetLineSpan()}");
        RecordRefs(t, _curState);
        CloseTerm(new DrThrow(parts.Type, parts.Value != null
            ? P("(intptr_t)(", new ExprPart(parts.Value, PartMode.Plain), ")") : P("0")), src: t);
    }

    // Statement-position declarations are parts instructions, the same shape as
    // the for-loop init path (EmitForInit): a framed local renders as its slot
    // store, an unframed one as a typed local. The initializer joins the split
    // set (sync bodies split it since M1; the async deferral had kept it
    // folded) - except in a jump scope, where the declaration must stay one
    // foldable statement (the recorded residue: braces would hide it from the
    // statements that follow).
    private void EmitSyncDecl(LocalDeclarationStatementSyntax ld)
    {
        RejectUsingDeclaration(ld);
        var mode = _jumpScope ? PartMode.Plain : PartMode.Root;
        foreach (var v in ld.Declaration.Variables)
        {
            RecordRefs(v, _curState);
            // `byte* buf = stackalloc byte[16]` is a local array; the C# variable
            // is the decayed pointer (the base decl path's shape).
            if (v.Initializer?.Value is StackAllocArrayCreationExpressionSyntax sa
                && sa.Type is ArrayTypeSyntax saArr)
            {
                EmitParts(P($"{MapType(saArr.ElementType)} {v.Identifier.Text}[",
                    new ExprPart(saArr.RankSpecifiers[0].Sizes[0], PartMode.Plain), "];"), src: ld);
                continue;
            }
            var sym = _model.GetDeclaredSymbol(v);
            var t = ld.Declaration.Type.IsVar ? "auto" : MapType(ld.Declaration.Type);
            var unframed = Declare(t, v.Identifier.Text);   // fn-pointer decls need the name inside the (*)
            if (v.Initializer != null)
                EmitParts(sym != null
                    ? P(new DeclPart(sym, unframed), " = ", new ExprPart(v.Initializer.Value, mode), ";")
                    : P(unframed, " = ", new ExprPart(v.Initializer.Value, mode), ";"), src: ld);
            else if (sym != null)
                EmitParts(P(new BareDeclPart(sym, unframed + ";")), src: ld);
            else
                Emit($"{unframed};");
        }
    }

    // An await-free `if` at state scope dissolves into sub-state blocks
    // (docs/tac-ir.md M3): the same lowering shape as EmitIf, but the branch,
    // arms and join are same-group blocks the printer re-folds into structured
    // C++ - the analyses see real control flow (an arm write kills on its path)
    // instead of an atomic instruction with conditional refs. Sound in
    // goto-carrying bodies too: gotos and labels are typed blocks, and C#
    // label scoping means a goto can never enter the construct's interior.
    private void EmitInlineIf(IfStatementSyntax stmt)
    {
        int thenEntry = NewBlock();
        int elseEntry = stmt.Else != null ? NewBlock() : -1;
        int join = NewBlock();

        RecordRefs(stmt.Condition, _curState);
        _joinOf[_curState] = join;
        CloseTerm(new DrBranch(P(new ExprPart(stmt.Condition, PartMode.Root)),
            thenEntry, elseEntry >= 0 ? elseEntry : join), src: stmt);

        SwitchTo(thenEntry);
        EmitArm(stmt.Statement);
        if (!_closed) Goto(join);

        if (elseEntry >= 0)
        {
            SwitchTo(elseEntry);
            EmitArm(stmt.Else!.Statement);
            if (!_closed) Goto(join);
        }

        SwitchTo(join);
    }

    // An await-free `while` at state scope dissolves like the awaiting one
    // (EmitWhile's shape) into same-group blocks: the header re-evaluates the
    // condition per iteration, the body's backedge is a real CFG cycle - so the
    // all-pairs backedge rule does not apply to a dissolved loop; only a loop
    // still deferred inside a block flags that block. break/continue in the
    // body render as plain C++ (they bind to the printed loop), so their
    // control transfer must ride the CFG as edges: DeferStatement adds them
    // for any deferred statement containing one (over-approximate for an
    // internal break - extra edges are conservative for liveness, never
    // unsound). The condition mirrors the deferred render's M2 choice: a
    // call-free condition stays folded (`while (c)`), a call condition prints
    // as the for(;;)-rewrite with its TAC inside the loop.
    private void EmitInlineWhile(WhileStatementSyntax stmt)
    {
        int header = NewBlock(), body = NewBlock(), after = NewBlock();
        Goto(header);

        SwitchTo(header);
        RecordRefs(stmt.Condition, _curState);
        bool rewrite = ContainsInvocation(stmt.Condition);
        _whileOf[header] = rewrite;
        CloseTerm(new DrBranch(P(new ExprPart(stmt.Condition, rewrite ? PartMode.Root : PartMode.Plain)),
            body, after), src: stmt);

        SwitchTo(body);
        _blockLoops.Push((after, header));
        EmitArm(stmt.Statement);
        _blockLoops.Pop();
        if (!_closed) Goto(header);

        SwitchTo(after);
    }

    // An await-free `for` at state scope: the init gets its own block - the
    // printer braces the whole construct around it, so a for-scoped declaration
    // cannot collide with a sibling loop's - then header/body/inc/after, the
    // incrementors as parts lines in the inc block (the backedge path the
    // analyses see; the printer renders them into the for(;;) header, where
    // plain `continue` runs them). The dissolved for always prints the
    // brace-wrapped rewrite shape - reconstructing the folded for-header from
    // blocks is display sugar the printer does not attempt.
    private void EmitInlineFor(ForStatementSyntax stmt)
    {
        int init = NewBlock();
        Goto(init);
        SwitchTo(init);
        if (stmt.Declaration != null) EmitForInit(stmt.Declaration);
        foreach (var ini in stmt.Initializers)
        {
            RecordRefs(ini, _curState);
            EmitParts(P(new ExprPart(ini, PartMode.Plain), ";"));
        }

        int header = NewBlock(), body = NewBlock(), inc = NewBlock(), after = NewBlock();
        _forOf[init] = (header, inc, stmt.Condition != null);
        Goto(header);

        SwitchTo(header);
        if (stmt.Condition != null)
        {
            RecordRefs(stmt.Condition, _curState);
            CloseTerm(new DrBranch(P(new ExprPart(stmt.Condition,
                ContainsInvocation(stmt.Condition) ? PartMode.Root : PartMode.Plain)), body, after), src: stmt);
        }
        else
            CloseTerm(new DrBranch(P("true"), body, after), src: stmt);

        SwitchTo(body);
        _blockLoops.Push((after, inc));
        EmitArm(stmt.Statement);
        _blockLoops.Pop();
        if (!_closed) Goto(inc);

        SwitchTo(inc);
        foreach (var incr in stmt.Incrementors)
        {
            RecordRefs(incr, _curState);
            EmitParts(P(new ExprPart(incr, PartMode.Plain)));   // no ';' - the printer comma-joins these
        }
        Goto(header);

        SwitchTo(after);
    }

    // An await-free `do` at state scope: body first, the condition in a footer
    // block the backedge branches from - `continue` targets the footer, which
    // the trivial print satisfies with C++'s own do-while continue and the
    // rewrite print with the synthesized-label goto (as the deferred render
    // does), so the tail condition is never skipped.
    private void EmitInlineDo(DoStatementSyntax stmt)
    {
        int body = NewBlock(), footer = NewBlock(), after = NewBlock();
        _doOf[body] = (footer, after, ContainsInvocation(stmt.Condition));
        Goto(body);

        SwitchTo(body);
        _blockLoops.Push((after, footer));
        EmitArm(stmt.Statement);
        _blockLoops.Pop();
        if (!_closed) Goto(footer);

        SwitchTo(footer);
        RecordRefs(stmt.Condition, _curState);
        CloseTerm(new DrBranch(P(new ExprPart(stmt.Condition,
            ContainsInvocation(stmt.Condition) ? PartMode.Root : PartMode.Plain)), body, after), src: stmt);

        SwitchTo(after);
    }

    // An await-free `foreach` at state scope: the range-for's iteration is
    // opaque (the header advances its own iterator), so the header block
    // carries the source expression as its branch operand - the CFG re-reads
    // it per iteration, an over-approximation of the range-for's single
    // evaluation that is conservative for liveness. The iteration variable is
    // declared by the printed header and never crosses the group, so it stays
    // a plain local.
    private void EmitInlineForeach(ForEachStatementSyntax stmt)
    {
        int header = NewBlock(), body = NewBlock(), after = NewBlock();
        Goto(header);

        SwitchTo(header);
        RecordRefs(stmt.Expression, _curState);
        if (_model.GetDeclaredSymbol(stmt) is ILocalSymbol iter) Add(iter, _curState);
        _foreachOf[header] = stmt.Identifier.Text;
        CloseTerm(new DrBranch(P(new ExprPart(stmt.Expression, PartMode.Plain)), body, after), src: stmt);

        SwitchTo(body);
        _blockLoops.Push((after, header));
        EmitArm(stmt.Statement);
        _blockLoops.Pop();
        if (!_closed) Goto(header);

        SwitchTo(after);
    }

    // The block a label symbol lowers to, created on first sight (a forward
    // goto precedes its label). The block joins the group of whoever names it
    // first; when label and goto end up in different groups the construct
    // crosses a suspension point - two C++ functions - and fails loud (the
    // deferred render used to emit that goto silently broken).
    private int LabelBlock(ISymbol label, SyntaxNode at)
    {
        if (!_labelBlocks.TryGetValue(label, out var block))
        {
            block = NewBlock();
            _labelBlocks[label] = block;
            _labelOf[block] = label.Name;
        }
        if (_group[block] != _group[_curState])
            throw new TranspileException(
                $"goto/label '{label.Name}' crosses a suspension point at {at.GetLocation().GetLineSpan()} - "
                + "a label and its gotos must sit between the same awaits");
        return block;
    }

    // A labeled statement at block scope: the label becomes a block entry - a
    // real CFG node, so goto flow is analyzable and the state-scope backedge
    // conservatism drops - printed as `name:;` at its source position. The
    // fallthrough jump is emitted even after a close (`return; done: ...`):
    // the dead edge is conservative for liveness, and it keeps the label at
    // its source position in the printed chain - which arm-scoped labels
    // require, since their statements may reference arm locals.
    private void EmitInlineLabel(LabeledStatementSyntax lab)
    {
        var sym = _model.GetDeclaredSymbol(lab)
            ?? throw new TranspileException($"could not resolve label at {lab.GetLocation().GetLineSpan()}");
        int block = LabelBlock(sym, lab);
        Goto(block);
        SwitchTo(block);
        EmitStatement(lab.Statement);
    }

    // A plain goto at block scope: a typed jump printed as `goto label;`.
    private void EmitInlineGoto(GotoStatementSyntax g)
    {
        var sym = _model.GetSymbolInfo(g.Expression!).Symbol as ILabelSymbol
            ?? throw new TranspileException($"could not resolve goto target at {g.GetLocation().GetLineSpan()}");
        CloseTerm(new DrGoto(LabelBlock(sym, g)), src: g);
    }

    // An await-free `switch` at block scope: the value evaluates once into an
    // N-way DrDispatch, each section a block - real control flow to the
    // analyses (C# sections never fall through, so a section block simply ends;
    // its breaks and goto-cases ride the CFG as scanned edges). Sections share
    // one C# declaration scope and their case labels jump over statements, so
    // section lowering runs under the jump-scope disciplines (declarations keep
    // the fold, splitting statements wrap).
    private void EmitInlineSwitch(SwitchStatementSyntax sw)
    {
        var sections = new List<(string[] Labels, int Target)>();
        var cases = new Dictionary<string, int>();
        bool hasDefault = false;
        foreach (var section in sw.Sections)
        {
            int block = NewBlock();
            var labels = new List<string>();
            foreach (var label in section.Labels)
                switch (label)
                {
                    case CaseSwitchLabelSyntax c:
                        var value = TranslateExpression(c.Value);
                        labels.Add(value);
                        cases[CaseLabelName(value)] = block;
                        break;
                    case DefaultSwitchLabelSyntax:
                        labels.Add("default");
                        hasDefault = true;
                        cases["__case_default"] = block;
                        break;
                    default:
                        // same contract as the deferred render: a pattern label
                        // has no C++ switch equivalent
                        throw new TranspileException(
                            $"Pattern switch label '{label}' at {label.GetLocation().GetLineSpan()} " +
                            "cannot be lowered to a C++ switch");
                }
            sections.Add((labels.ToArray(), block));
        }
        int after = NewBlock();

        var gotoTargets = sw.DescendantNodes().OfType<GotoStatementSyntax>()
            .Where(g => g.IsKind(SyntaxKind.GotoCaseStatement) || g.IsKind(SyntaxKind.GotoDefaultStatement))
            .Select(g => g.Expression != null ? CaseLabelName(TranslateExpression(g.Expression)) : "__case_default")
            .ToHashSet();

        RecordRefs(sw.Expression, _curState);
        CloseTerm(new DrDispatch(P(new ExprPart(sw.Expression, PartMode.Plain)),
            sections, hasDefault, after, gotoTargets), src: sw);

        for (int si = 0; si < sw.Sections.Count; si++)
        {
            SwitchTo(sections[si].Target);
            _blockSwitches.Push((after, cases));
            var jump = _jumpScope;
            _jumpScope = true;
            EmitStmts(sw.Sections[si].Statements);
            _jumpScope = jump;
            _blockSwitches.Pop();
            // C# forbids fallthrough: every path breaks, jumps or closes, so
            // the block ends without a fallthrough terminator
        }

        SwitchTo(after);
    }

    // An arm's own block dissolves into its block state - the printer braces the
    // arm, so its declarations keep their C# scope without a second brace pair.
    // A BARE block statement in a statement list gets its own braced sub-state
    // (EmitInlineBlock) so those declarations keep their scope too.
    private void EmitArm(StatementSyntax s)
    {
        if (s is BlockSyntax b) EmitStmts(b.Statements);
        else EmitStatement(s);
    }

    // A BARE await-free block statement dissolves into its own sub-state block
    // (docs/tac-ir.md M3): the printer braces it, so its locals keep their C#
    // block scope instead of colliding with a sibling block's same-named local
    // in the flattened function scope - the reason a bare block stayed deferred.
    // The braces introduce a fresh scope no outer case label or goto can jump
    // into (C# forbids a goto entering a block), so the body is not itself
    // jump-scoped - its declarations split like any state-scope declaration.
    private void EmitInlineBlock(BlockSyntax b)
    {
        int body = NewBlock(), after = NewBlock();
        _blockOf[body] = after;
        Goto(body);

        SwitchTo(body);
        var jump = _jumpScope;
        _jumpScope = false;
        EmitStmts(b.Statements);
        _jumpScope = jump;
        if (!_closed) Goto(after);

        SwitchTo(after);
    }

    private void EmitIf(IfStatementSyntax stmt)
    {
        int thenEntry = NewState();
        int elseEntry = stmt.Else != null ? NewState() : -1;
        int join = NewState();

        EmitConditionBranch(stmt.Condition, thenEntry, elseEntry >= 0 ? elseEntry : join);

        SwitchTo(thenEntry);
        EmitStatement(stmt.Statement);
        if (!_closed) Goto(join);

        if (elseEntry >= 0)
        {
            SwitchTo(elseEntry);
            EmitStatement(stmt.Else!.Statement);
            if (!_closed) Goto(join);
        }

        SwitchTo(join);
    }

    private void EmitWhile(WhileStatementSyntax stmt)
    {
        int header = NewState(), body = NewState(), after = NewState();
        Goto(header);

        SwitchTo(header);
        EmitConditionBranch(stmt.Condition, body, after);

        SwitchTo(body);
        _loops.Push((after, header));
        EmitStatement(stmt.Statement);
        _loops.Pop();
        if (!_closed) Goto(header);

        SwitchTo(after);
    }

    private void EmitDo(DoStatementSyntax stmt)
    {
        int body = NewState(), footer = NewState(), after = NewState();
        Goto(body);

        SwitchTo(body);
        _loops.Push((after, footer));
        EmitStatement(stmt.Statement);
        _loops.Pop();
        if (!_closed) Goto(footer);

        // the condition runs after the body (continue targets it)
        SwitchTo(footer);
        EmitConditionBranch(stmt.Condition, body, after);

        SwitchTo(after);
    }

    private void EmitFor(ForStatementSyntax stmt)
    {
        // The initializer and incrementors are emitted inline (not state-lowered), so an
        // await in them would reach the sync translator as raw `await(...)` macro text.
        // The condition IS lowered (EmitConditionBranch), so awaits there are fine.
        foreach (var e in stmt.Initializers.Concat(stmt.Incrementors))
            if (ExprContainsAwait(e))
                throw new TranspileException(
                    $"await in a for-loop initializer/incrementor is not supported at "
                    + $"{e.GetLocation().GetLineSpan()} - move it into the loop body");
        if (stmt.Declaration != null)
            foreach (var v in stmt.Declaration.Variables)
                if (v.Initializer != null && ExprContainsAwait(v.Initializer.Value))
                    throw new TranspileException(
                        $"await in a for-loop initializer is not supported at "
                        + $"{v.GetLocation().GetLineSpan()} - declare the variable before the loop");

        // init runs in the current state
        if (stmt.Declaration != null) EmitForInit(stmt.Declaration);
        foreach (var ini in stmt.Initializers)
        {
            RecordRefs(ini, _curState);
            EmitParts(P(new ExprPart(ini, PartMode.Plain), ";"));
        }

        int header = NewState(), body = NewState(), inc = NewState(), after = NewState();
        Goto(header);

        SwitchTo(header);
        if (stmt.Condition != null)
            EmitConditionBranch(stmt.Condition, body, after);
        else
            CloseTerm(new DrBranch(P("true"), body, after));

        SwitchTo(body);
        _loops.Push((after, inc));
        EmitStatement(stmt.Statement);
        _loops.Pop();
        if (!_closed) Goto(inc);

        SwitchTo(inc);
        foreach (var incr in stmt.Incrementors)
        {
            RecordRefs(incr, _curState);
            EmitParts(P(new ExprPart(incr, PartMode.Plain), ";"));
        }
        Goto(header);

        SwitchTo(after);
    }

    private void EmitForInit(VariableDeclarationSyntax decl)
    {
        foreach (var v in decl.Variables)
        {
            RecordRefs(v, _curState);
            var sym = _model.GetDeclaredSymbol(v);
            var t = decl.Type.IsVar ? "auto" : MapType(decl.Type);
            var unframed = $"{t} {v.Identifier.Text}";
            if (v.Initializer != null)
                EmitParts(sym != null
                    ? P(new DeclPart(sym, unframed), " = ", new ExprPart(v.Initializer.Value, PartMode.Root), ";")
                    : P(unframed, " = ", new ExprPart(v.Initializer.Value, PartMode.Root), ";"));
            else if (sym != null)
                EmitParts(P(new BareDeclPart(sym, unframed + ";")));
            else
                Emit($"{unframed};");
        }
    }

    private void EmitAwait(StatementSyntax stmt)
    {
        var shape = GetAwaitShape(stmt)!.Value;
        EmitAwaitInvocation((InvocationExpressionSyntax)shape.aw.Expression, shape.kind, shape.lhs, shape.declLocal, storeOp: shape.op);
    }

    private void EmitAwaitInvocation(InvocationExpressionSyntax inv, AwaitKind kind, ExpressionSyntax? lhs, ILocalSymbol? declLocal, (int T, int F)? branch = null, string? storeTemp = null, string storeOp = "=")
    {
        // An awaited argument to an awaited call has no lowering (the arguments are
        // rendered by the sync translator, which emits raw `await(...)` macro text) -
        // fail loud instead of miscompiling.
        if (inv.ArgumentList.Arguments.Any(a => ExprContainsAwait(a.Expression)))
            throw new TranspileException(
                $"an awaited argument to an awaited call is not supported at {inv.GetLocation().GetLineSpan()} - hoist it to a local first");

        // A suspend intrinsic (Delay/Sleep/Yield) lowers to a direct scheduler suspend,
        // not a child call. These are void (Task); a bare-Task `return Delay(...)`
        // (AwaitKind.Return) has no continuation, so its resume completes the frame
        // rather than falling through into the after-state.
        if (TryGetSuspendIntrinsic(inv, out var suspendKind))
        {
            EmitIntrinsicSuspend(inv, suspendKind);
            if (kind == AwaitKind.Return)
                CloseTerm(new DrComplete(P("0")));
            return;
        }

        bool asyncOnce = AsyncClassifier.IsAsyncOnceCallee(inv, _model);
        bool transpiled = !asyncOnce && IsTranspiledCallee(inv);
        int resume = NewState(), cont = NewState();
        _resumeStates.Add(resume);

        // Per-local state counts: a transpiled/async_once child evaluates its
        // arguments once (first-call state only), the result arrives in our waitResult
        // on resume; a full-frame native child is re-called on resume, so its
        // arguments are evaluated there. The assigned target is written on both paths.
        RecordRefs(inv, transpiled || asyncOnce ? _curState : resume);
        if (declLocal != null) { Add(declLocal, _curState); Add(declLocal, resume); }
        if (lhs != null) { RecordRefs(lhs, _curState); RecordRefs(lhs, resume); }

        EmitLineDirective(inv);
        // The store carries its assignment operator (`target =` / `target +=`), so
        // the shared result tail just appends the value. It is a deferred parts list,
        // so each state the store is emitted into (inline and resume) carries its refs.
        // The role comes from the walk: a framed identifier under a simple `=` is the
        // write (kill); a compound op or a complex lvalue reads its framed parts.
        List<object>? store = null;
        if (kind == AwaitKind.Assign)
            store = storeTemp != null ? P(new SlotPart(storeTemp, true), $" {storeOp}")
                : declLocal != null ? P(new SlotPart(Slot(declLocal), true), $" {storeOp}")
                : P(new ExprPart(lhs!, PartMode.Plain), $" {storeOp}");

        if (asyncOnce)
            EmitAsyncOnceAwait(inv, store, kind, resume, cont, branch);
        else if (transpiled)
        {
            // A transpiled child that suspends without its own frame (TailSuspend /
            // forward-to-intrinsic) does not call _drSuspend, so we register the leaf.
            bool childSelfRegisters = !AsyncClassifier.SuspendsFrameless(
                _model.GetSymbolInfo(inv).Symbol as IMethodSymbol, _model, _options);
            EmitTranspiledAwait(inv, store, kind, resume, cont, branch, childSelfRegisters);
        }
        else
            EmitNativeAwait(inv, store, kind, resume, cont, branch);
        SwitchTo(cont);
    }

    private string Complete(string value) => $"return _drComplete(MemPoolGet<{_frameType}>(), __base, {value});";
    private string Propagate(string res) => $"return _drPropagate(MemPoolGet<{_frameType}>(), __base, {res});";

    // The result-consumption tail every await shape shares: complete with the
    // value, branch on it, or store it and continue. `brace` closes the __r
    // block on the inline path (after a terminator: both terminator paths
    // return, so the trailing brace just closes the scope).
    private void EmitAwaitResult(string value, AwaitKind kind, List<object>? store, (int T, int F)? branch, int cont, bool brace)
    {
        if (kind == AwaitKind.Return) { CloseTerm(new DrComplete(P(value))); if (brace) Emit("}"); return; }
        if (kind == AwaitKind.Branch) { CloseTerm(new DrBranch(P(value), branch!.Value.T, branch.Value.F)); if (brace) Emit("}"); return; }
        if (store != null)
            EmitParts(P(store, $" {value};{(brace ? " }" : "")}"));
        else if (brace) Emit("}");
        Goto(cont);
    }

    // The awaited call line: callee and arguments stay deferred syntax, rendered by
    // the backend (their refs, receiver included, ride on this instruction).
    // linkageArgs carries the call linkage (`&sN, __base`) for a transpiled callee -
    // resumeEdge is the state that linkage targets - or is empty for a frameless
    // intrinsic (async_once) call.
    private void EmitAwaitCall(InvocationExpressionSyntax inv, string linkageArgs, int? resumeEdge = null)
        => EmitParts(linkageArgs.Length > 0
            ? P("{ __async_res_t __r { ", new ExprPart(inv.Expression, PartMode.AwaitCallee),
                $"({linkageArgs}", new ExprPart(inv, PartMode.AwaitArgs), ") };")
            : P("{ __async_res_t __r { ", new ExprPart(inv.Expression, PartMode.AwaitCallee),
                "(", new ExprPart(inv, PartMode.CallArgs), ") };"),
            resumeEdge is int r ? new[] { r } : null);

    // Await of a transpiled child: our resume state and frame ride the call as its
    // linkage (a return address), so the child - never re-called, args evaluated
    // once - completes straight into state s{resume} with the result in `__in`.
    // On suspend just propagate the wait when the child self-registered its leaf;
    // a frameless-suspending child does not, so we register our own resume.
    // Exception propagation is emitted only when the whole-program closure says
    // the callee can actually throw - a throw-free await costs no checks.
    private void EmitTranspiledAwait(InvocationExpressionSyntax inv, List<object>? store, AwaitKind kind, int resume, int cont, (int T, int F)? branch, bool childSelfRegisters = true)
    {
        bool canThrow = ThrowAnalysis?.CanThrow(_model.GetSymbolInfo(inv).Symbol as IMethodSymbol) ?? true;
        var suspend = childSelfRegisters ? "__r.p" : $"_drSuspend({ContRef(resume)}, __base, __r.p)";
        EmitAwaitCall(inv, $"{ContRef(resume)}, __base", resume);
        if (canThrow) Emit($"if (__r.u.IsException()) {Propagate("__r.p")}");
        Emit($"if (__r.u.type != AsyncResult::Complete) {{ f.__dr.suspended = true; return {suspend}; }}");
        EmitAwaitResult("__r.u.value", kind, store, branch, cont, brace: true);

        SwitchTo(resume);
        if (childSelfRegisters)
        {
            // the child delivered its completion result (or exception) in __in
            if (canThrow) Emit($"if (_ASYNC_RES_IS_EXCEPTION(__in)) {Propagate("__in")}");
            EmitAwaitResult("_ASYNC_RES_VALUE(__in)", kind, store, branch, cont, brace: false);
        }
        else
        {
            // an intrinsic-suspending child (tail suspend / forward-to-intrinsic)
            // is void and cannot throw - the wake carries no result
            EmitAwaitResult("0", kind, store, branch, cont, brace: false);
        }
    }

    // Await of an async_once intrinsic (the wait family): a frameless call - the
    // wait subscription goes straight to the TCB, so no frame is involved at all.
    // We are the suspension leaf and register via _drSuspend; the wait outcome
    // arrives inline in __r or, after a suspension, in __in (the scheduler writes
    // TCB.res on wake/timeout). An async_once never yields an exception.
    // A frameless forwarder to an async_once has the transpiled signature, so it
    // takes the linkage args (and drops them - the chain never completes-into).
    private void EmitAsyncOnceAwait(InvocationExpressionSyntax inv, List<object>? store, AwaitKind kind, int resume, int cont, (int T, int F)? branch)
    {
        bool direct = AsyncClassifier.IsAsyncOnce(_model.GetSymbolInfo(inv).Symbol as IMethodSymbol);
        EmitAwaitCall(inv, direct ? "" : $"{ContRef(resume)}, __base", direct ? null : resume);
        Emit($"if (__r.u.type != AsyncResult::Complete) {{ f.__dr.suspended = true; return _drSuspend({ContRef(resume)}, __base, __r.p); }}",
            new[] { resume });
        EmitAwaitResult("__r.u.value", kind, store, branch, cont, brace: true);

        SwitchTo(resume);
        EmitAwaitResult("_ASYNC_RES_VALUE(__in)", kind, store, branch, cont, brace: false);
    }

    // v2 has no native async ABI: every awaitable is transpiled source, a suspend
    // intrinsic, or an async_once. Anything else is a hole in the program.
    private void EmitNativeAwait(InvocationExpressionSyntax inv, List<object>? store, AwaitKind kind, int resume, int cont, (int T, int F)? branch)
    {
        throw new TranspileException(
            $"awaiting a native method '{inv.Expression}' at {inv.GetLocation().GetLineSpan()} is not supported - "
            + "v2 has no native async ABI; awaitables must be transpiled source, a suspend intrinsic, or an [AsyncOnce] wait");
    }

    private bool TryGetSuspendIntrinsic(InvocationExpressionSyntax inv, out string kind)
    {
        kind = "";
        if (_model.GetSymbolInfo(inv).Symbol is not IMethodSymbol m) return false;
        return _options.TypeMap.SuspendIntrinsics.TryGetValue($"{m.ContainingType.ToDisplayString()}.{m.Name}", out kind!);
    }

    // Lowers `await Delay/Sleep/Yield(arg)` to a leaf suspend: register the after-
    // state as the direct resume and return the wait result the scheduler
    // understands. The argument (the delay/sleep amount) is evaluated once.
    private void EmitIntrinsicSuspend(InvocationExpressionSyntax inv, string kind)
    {
        int after = NewState();
        _resumeStates.Add(after);
        RecordRefs(inv, _curState);

        CloseTerm(new DrSuspend(after, P("_ASYNC_RES(", IntrinsicArgParts(inv, kind),
            $", AsyncResult::{SuspendLowering(kind).Result})")), src: inv);
        SwitchTo(after);
    }

    // A suspend intrinsic's TypeMap kind ("DelayMilliseconds") names the
    // scheduler result kind (Delay/Sleep) and the constexpr Timeout factory
    // that raw-encodes its argument AT THE AWAIT SITE - unit conversions fold
    // at C++ compile time and the scheduler decodes exactly one time format.
    private static (string Result, string? Factory) SuspendLowering(string kind) => kind switch
    {
        "DelayTimeout" => ("Delay", null),                 // the argument IS a Timeout
        "SleepTimeout" => ("Sleep", null),
        "DelayUntil" => ("Delay", "Absolute"),
        "SleepUntil" => ("Sleep", "Absolute"),
        "DelayTicks" => ("Delay", "Ticks"),
        "SleepTicks" => ("Sleep", "Ticks"),
        "DelaySeconds" => ("Delay", "Seconds"),
        "SleepSeconds" => ("Sleep", "Seconds"),
        "DelayMilliseconds" => ("Delay", "Milliseconds"),
        "SleepMilliseconds" => ("Sleep", "Milliseconds"),
        _ => throw new TranspileException($"unknown suspend intrinsic kind '{kind}'"),
    };

    // The single argument of a suspend intrinsic, raw-Timeout-encoded, as
    // deferred parts (every realization applies the same encoding).
    private List<object> IntrinsicArgParts(InvocationExpressionSyntax inv, string kind)
    {
        if (inv.ArgumentList.Arguments.Count == 0) return P("0");
        var arg = new ExprPart(inv.ArgumentList.Arguments[0].Expression, PartMode.Plain);
        var factory = SuspendLowering(kind).Factory;
        return factory == null ? P("::Timeout::__raw_value(", arg, ")")
            : P($"::Timeout::__raw_value(::Timeout::{factory}(", arg, "))");
    }

    private string IntrinsicArg(InvocationExpressionSyntax inv, string kind)
        => ComposeParts(IntrinsicArgParts(inv, kind).ToArray());

    // A callee is "transpiled" if it is an async method defined in the source we are
    // transpiling; anything imported from a reference assembly (native C++) is not.
    private bool IsTranspiledCallee(InvocationExpressionSyntax inv)
    {
        if (_model.GetSymbolInfo(inv).Symbol is not IMethodSymbol m)
            throw new TranspileException(
                $"Could not resolve awaited callee '{inv.Expression}' at {inv.GetLocation().GetLineSpan()}");
        // Any Task-returning method defined in this compilation presents the
        // transpiled AsyncFrame& ABI - including bare-Task forwarders without
        // the async keyword (IsAsync is false for those). Native stubs
        // ([CppName] members/types) keep the native AsyncFrame** ABI.
        if (m.DeclaringSyntaxReferences.Length == 0) return false;
        if (MemberMarkers.CppName(m) != null || MemberMarkers.CppName(m.ContainingType) != null) return false;
        if (m.IsAsync) return true;
        return m.DeclaringSyntaxReferences[0].GetSyntax() is MethodDeclarationSyntax decl
            && AsyncClassifier.IsAsync(decl, _model.Compilation.GetSemanticModel(decl.SyntaxTree));
    }

    // ===== General await-expression decomposition =====
    // Any expression containing awaits lowers to a state sequence: awaits hoist
    // into synthesized frame temps (they live across suspensions by definition),
    // C#'s left-to-right evaluation is preserved by hoisting await-free operands
    // that precede a later await, and the short-circuit operators become control
    // flow - `a || b` / `a && b` / `c ? x : y` evaluate their right side in a
    // separate state only when the left side does not decide. Both emission modes
    // share this: the temps are ordinary frame slots and the branches are the
    // standard transition strings.
    private readonly List<(string Name, string Type)> _exprTempDecls = new();
    private readonly Dictionary<string, string> _tempSlot = new();   // colored by ComputeFrameSlots
    private int _exprTempN;

    private string NewExprTemp(ExpressionSyntax e)
    {
        var name = $"__x{_exprTempN++}";
        if (_exprTempDecls.Count < _exprTempN)
        {
            var t = _model.GetTypeInfo(e).Type;
            var cpp = t == null || t.SpecialType == SpecialType.System_Boolean ? "bool"
                : _typeMapper.MapType(t);
            _exprTempDecls.Add((name, cpp));
        }
        // the recording pass uses raw names, the re-emit pass the colored slot -
        // the same discipline as framed locals; callers wrap the name via Ref().
        return _tempSlot.TryGetValue(name, out var slot) ? slot : name;
    }

    private static bool ExprContainsAwait(ExpressionSyntax e)
        => e is AwaitExpressionSyntax
        || e.DescendantNodes(DescendInto).OfType<AwaitExpressionSyntax>().Any();

    // Emit `tmp = rhs;` for a synthesized frame temp as a deferred line: the temp
    // write and the rhs refs are carried structurally.
    private void AssignLive(string tmp, List<object> rhs)
        => EmitParts(P(new SlotPart(tmp, true), " = ", rhs, ";"));

    // Top-level decomposition of a statement/condition expression.
    private List<object> DecomposeTop(ExpressionSyntax e) => Decompose(e, awaitsFollow: false);

    //! Lowers an expression that may contain awaits; returns a C++ rvalue (temps +
    //! rendered pure leaves). `awaitsFollow`: a later await exists in the enclosing
    //! decomposition, so an await-free operand must be hoisted to preserve its
    //! pre-suspension value and C#'s left-to-right side-effect order.
    private List<object> Decompose(ExpressionSyntax e, bool awaitsFollow)
    {
        if (!ExprContainsAwait(e))
        {
            // A pure subexpression stays a deferred leaf, TAC-lowered by the backend:
            // state-local temps when its value is consumed in this state, or - when a
            // later await means the value must survive a suspension - a computation in
            // local temps capped by a store into the frame temp.
            RecordRefs(e, _curState);
            if (!awaitsFollow) return P(new ExprPart(e, PartMode.Operand));
            var t0 = NewExprTemp(e);
            AssignLive(t0, P(new ExprPart(e, PartMode.Root)));
            return P(new SlotPart(t0, false));
        }

        switch (e)
        {
            case ParenthesizedExpressionSyntax par:
                return Decompose(par.Expression, awaitsFollow);

            case AwaitExpressionSyntax { Expression: InvocationExpressionSyntax inv }:
            {
                // The awaited value lands in a synthesized frame temp on both the
                // inline and the resume path; slot coloring merges it with any
                // non-overlapping same-typed slot. (Results travel in registers now,
                // so there is no frame scratch word to park a "final" await in.)
                var tmp = NewExprTemp(e);
                EmitAwaitInvocation(inv, AwaitKind.Assign, lhs: null, declLocal: null, storeTemp: tmp);
                return P(new SlotPart(tmp, false));
            }

            case PrefixUnaryExpressionSyntax pre:
                return P(pre.OperatorToken.Text, "(", Decompose(pre.Operand, awaitsFollow), ")");

            case CastExpressionSyntax cast:
                return P($"({MapType(cast.Type)})(", Decompose(cast.Expression, awaitsFollow), ")");

            case BinaryExpressionSyntax bin when bin.IsKind(SyntaxKind.LogicalAndExpression)
                                              || bin.IsKind(SyntaxKind.LogicalOrExpression):
            {
                bool isAnd = bin.IsKind(SyntaxKind.LogicalAndExpression);
                var tmp = NewExprTemp(bin);
                int rightState = NewState(), done = NewState();
                var l = Decompose(bin.Left, awaitsFollow: false);
                AssignLive(tmp, P("(", l, ")"));   // the left result is consumed here
                // && evaluates the right side only when the left is true; || only
                // when false - the short-circuit branches on the left result (a
                // read of the temp)
                CloseTerm(isAnd ? new DrBranch(P(new SlotPart(tmp, false)), rightState, done)
                    : new DrBranch(P(new SlotPart(tmp, false)), done, rightState));
                SwitchTo(rightState);
                var r = Decompose(bin.Right, awaitsFollow: false);
                AssignLive(tmp, P("(", r, ")"));
                Goto(done);
                SwitchTo(done);
                return P(new SlotPart(tmp, false));
            }

            case ConditionalExpressionSyntax cond:
            {
                var tmp = NewExprTemp(cond);
                int whenTrue = NewState(), whenFalse = NewState(), done = NewState();
                var c = Decompose(cond.Condition, awaitsFollow: false);
                CloseTerm(new DrBranch(P("(", c, ")"), whenTrue, whenFalse));
                SwitchTo(whenTrue);
                AssignLive(tmp, P("(", Decompose(cond.WhenTrue, awaitsFollow: false), ")"));
                Goto(done);
                SwitchTo(whenFalse);
                AssignLive(tmp, P("(", Decompose(cond.WhenFalse, awaitsFollow: false), ")"));
                Goto(done);
                SwitchTo(done);
                return P(new SlotPart(tmp, false));
            }

            case BinaryExpressionSyntax bin:
            {
                var l = Decompose(bin.Left, awaitsFollow: ExprContainsAwait(bin.Right) || awaitsFollow);
                var r = Decompose(bin.Right, awaitsFollow);
                return P(l, $" {bin.OperatorToken.Text} ", r);
            }

            case InvocationExpressionSyntax call:
            {
                // a sync call with awaits among its arguments: hoist each argument
                if (ExprContainsAwait(call.Expression))
                    throw new TranspileException(
                        $"await in the callee of a call is not supported by the expression decomposition at {e.GetLocation().GetLineSpan()}");
                var parts = new List<List<object>>();
                var args = call.ArgumentList.Arguments;
                for (int i = 0; i < args.Count; i++)
                {
                    bool later = awaitsFollow || args.Skip(i + 1).Any(a => ExprContainsAwait(a.Expression));
                    parts.Add(Decompose(args[i].Expression, later));
                }
                // The callee renders in the final state (after all argument awaits),
                // so a receiver local/parameter must be recorded there or it escapes
                // framing and goes out of scope.
                RecordRefs(call.Expression, _curState);
                var composed = P(new ExprPart(call.Expression, PartMode.Plain), "(");
                for (int i = 0; i < parts.Count; i++)
                {
                    if (i > 0) composed.Add(", ");
                    composed.AddRange(parts[i]);
                }
                composed.Add(")");
                return composed;
            }

            default:
                throw new TranspileException(
                    $"await inside a {e.Kind()} is not supported by the expression decomposition at {e.GetLocation().GetLineSpan()}");
        }
    }

    //! Statement forms whose expressions need general decomposition (multiple/nested
    //! awaits). The single-await shapes stay on the optimized store/branch paths.
    private bool TryEmitDecomposedStatement(StatementSyntax stmt)
    {
        switch (stmt)
        {
            case ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax asg }
                when asg.OperatorToken.IsKind(SyntaxKind.SimpleAssignmentExpression) || asg.OperatorToken.Text == "=":
                // A property setter is a method call, not an lvalue; an indexer maps
                // to an assignable operator[], so it stays on the store path.
                if (ExprContainsAwait(asg.Left) || _model.GetSymbolInfo(asg.Left).Symbol is IPropertySymbol { IsIndexer: false })
                    return false;
                {
                    var v = DecomposeTop(asg.Right);
                    RecordRefs(asg.Left, _curState);
                    // The lhs's role comes from the walk: a framed identifier under a
                    // simple `=` is the write (kill), anything else reads its parts.
                    EmitParts(P(new ExprPart(asg.Left, PartMode.Plain), " = ", v, ";"));
                }
                return true;

            case ExpressionStatementSyntax es:
            {
                var v = DecomposeTop(es.Expression);
                EmitParts(P(v, ";"));
                return true;
            }

            case LocalDeclarationStatementSyntax { Declaration.Variables: [{ Initializer: { } init } vd] } ld:
            {
                RejectUsingDeclaration(ld);
                var v = DecomposeTop(init.Value);
                var sym = _model.GetDeclaredSymbol(vd);
                if (sym != null) Add(sym, _curState);
                var unframed = $"{(ld.Declaration.Type.IsVar ? "auto" : MapType(ld.Declaration.Type))} {vd.Identifier.Text}";
                EmitParts(sym != null
                    ? P(new DeclPart(sym, unframed), " = ", v, ";")
                    : P(unframed, " = ", v, ";"));
                return true;
            }

            case ReturnStatementSyntax { Expression: { } re }:
            {
                var v = DecomposeTop(re);
                CloseTerm(new DrComplete(P("(intptr_t)(", v, ")")));
                return true;
            }
        }
        return false;
    }

    // Branch: the awaited value is consumed directly as a branch between two states
    // (a loop/if condition) - no store, no temp slot.
    private enum AwaitKind { Discard, Assign, Return, Branch }

    //! Lowers a loop/if condition (awaiting or not) into the branch between two
    //! states: the single-await fast path, the general decomposition, or a plain
    //! rendered condition.
    private void EmitConditionBranch(ExpressionSyntax cond, int trueState, int falseState)
    {
        if (TryEmitConditionAwait(cond, trueState, falseState)) return;
        if (ExprContainsAwait(cond))
        {
            // the decomposition moves the branch to a later state; the terminator
            // lands there, where the branch actually lives (and so do its edges)
            var c = DecomposeTop(cond);
            CloseTerm(new DrBranch(P("(", c, ")"), trueState, falseState));
        }
        else
        {
            RecordRefs(cond, _curState);
            // Root mode TACs the condition at render time - sound for loop
            // conditions too, because in this lowering a loop condition lives in
            // its own state and re-evaluates per iteration (docs/tac-ir.md).
            CloseTerm(new DrBranch(P("(", new ExprPart(cond, PartMode.Root), ")"), trueState, falseState));
        }
    }

    //! `await X(...)` (optionally under `!`) as a whole loop/if condition: lower the
    //! await with the value branching to the given states. Returns false when the
    //! condition has no such shape (the caller falls back to the no-await guard).
    private bool TryEmitConditionAwait(ExpressionSyntax cond, int trueState, int falseState)
    {
        bool negated = false;
        var e = cond;
        while (e is PrefixUnaryExpressionSyntax pre && pre.IsKind(SyntaxKind.LogicalNotExpression))
        {
            negated = !negated;
            e = pre.Operand;
        }
        if (e is not AwaitExpressionSyntax { Expression: InvocationExpressionSyntax inv })
            return false;
        if (negated) (trueState, falseState) = (falseState, trueState);
        EmitAwaitInvocation(inv, AwaitKind.Branch, lhs: null, declLocal: null, branch: (trueState, falseState));
        return true;
    }

    private (AwaitExpressionSyntax aw, AwaitKind kind, ExpressionSyntax? lhs, ILocalSymbol? declLocal, string op)? GetAwaitShape(StatementSyntax stmt)
    {
        switch (stmt)
        {
            case ExpressionStatementSyntax { Expression: AwaitExpressionSyntax { Expression: InvocationExpressionSyntax } aw }:
                return (aw, AwaitKind.Discard, null, null, "=");

            case ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax { Right: AwaitExpressionSyntax { Expression: InvocationExpressionSyntax } aw } asg }:
                // An awaited value can't be stored into a target that itself awaits;
                // let the general decomposition path handle (and reject) it.
                if (ExprContainsAwait(asg.Left)) return null;
                // A property setter is a method call, not an lvalue; an indexer maps
                // to an assignable operator[], so it is allowed. Compound operators
                // pass through as-is.
                if (_model.GetSymbolInfo(asg.Left).Symbol is IPropertySymbol { IsIndexer: false })
                    throw new TranspileException(
                        $"assigning an awaited value to a property is not supported at {stmt.GetLocation().GetLineSpan()} - store to a local first");
                return (aw, AwaitKind.Assign, asg.Left, null, asg.OperatorToken.Text);

            case LocalDeclarationStatementSyntax { Declaration.Variables: { Count: 1 } vars } ld when vars[0].Initializer?.Value is AwaitExpressionSyntax { Expression: InvocationExpressionSyntax } aw:
                RejectUsingDeclaration(ld);
                return (aw, AwaitKind.Assign, null, _model.GetDeclaredSymbol(vars[0]) as ILocalSymbol, "=");

            case ReturnStatementSyntax { Expression: AwaitExpressionSyntax { Expression: InvocationExpressionSyntax } aw }:
                return (aw, AwaitKind.Return, null, null, "=");

            default:
                return null;
        }
    }

    private void Add(ISymbol sym, int state)
    {
        if (!_localStates.TryGetValue(sym, out var set))
            _localStates[sym] = set = new HashSet<int>();
        set.Add(state);
    }

    private void RecordRefs(SyntaxNode node, int state)
    {
        foreach (var id in node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
        {
            var sym = _model.GetSymbolInfo(id).Symbol;
            if (sym is ILocalSymbol or IParameterSymbol)
                Add(sym, state);
        }
        foreach (var d in node.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>())
            if (_model.GetDeclaredSymbol(d) is ILocalSymbol ds)
                Add(ds, state);
    }

    // Awaits/returns inside a nested lambda or local function belong to that body,
    // not to the enclosing async method - the walk must stop at those boundaries.
    private static bool DescendInto(SyntaxNode n)
        => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax);

    private static bool StatementContainsAwait(StatementSyntax stmt)
        => stmt.DescendantNodes(DescendInto).OfType<AwaitExpressionSyntax>().Any();

    private static bool ContainsReturnStatement(StatementSyntax stmt)
        => stmt is ReturnStatementSyntax
        || stmt.DescendantNodes(DescendInto).OfType<ReturnStatementSyntax>().Any();

    private void GenerateConstructorImpl(string className, ConstructorDeclarationSyntax ctor)
    {
        var parms = GenerateParameterList(ctor.ParameterList);
        var simple = SimpleName(className);
        var init = ctor.Initializer != null ? GenerateConstructorInitializer(ctor.Initializer, className) : "";

        BeginBody(ctor.Body);
        ResetLineDirective();
        EmitLineDirective(ctor);
        WriteLine($"{className}::{simple}({parms}){init}");
        WriteLine("{");
        _indent++;
        if (ctor.Body != null)
            EmitSyncBodyViaIr(ctor.Body);
        _indent--;
        WriteLine("}");
        _sb.AppendLine();
    }

    // Namespace-scope friend operator (declared friend in the class header).
    private void GenerateOperatorImpl(OperatorDeclarationSyntax op)
    {
        var ret = MapType(op.ReturnType);
        var parms = GenerateParameterList(op.ParameterList);
        BeginBody(op.Body);
        ResetLineDirective();
        EmitLineDirective(op);
        WriteLine($"{ret} operator{op.OperatorToken.Text}({parms})");
        WriteLine("{");
        _indent++;
        _inFreeFunction = true;
        if (op.Body != null)
            EmitSyncBodyViaIr(op.Body);
        _inFreeFunction = false;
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
        var args = string.Join(", ", init.ArgumentList.Arguments.Select(a => TranslateExpression(a.Expression)));
        var target = init.IsKind(SyntaxKind.ThisConstructorInitializer) ? SimpleName(className) : BaseClassName(init);
        return target != null ? $" : {target}({args})" : "";
    }

    private string? BaseClassName(SyntaxNode init)
    {
        // Resolve the base through the constructor's SYMBOL, not its syntactic
        // ancestor: a partial class's base clause may live in another file's half.
        if (init.Ancestors().OfType<ConstructorDeclarationSyntax>().FirstOrDefault() is not { } ctor
            || _model.GetDeclaredSymbol(ctor) is not IMethodSymbol m)
            return null;
        return m.ContainingType.BaseType is { TypeKind: TypeKind.Class, SpecialType: SpecialType.None } bt
            ? _typeMapper.MapType(bt) : null;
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
            // Each accessor is its own body: without this, temp/label numbering and
            // the jump-scope fact leak from the previously generated member - a
            // goto-carrying accessor would split unwrapped, and the jump would
            // cross the temp initializations.
            BeginBody(accessor.Body);

            if (accessor.IsKind(SyntaxKind.GetAccessorDeclaration))
            {
                ResetLineDirective();
                EmitLineDirective(accessor);
                WriteLine($"{type} {className}::{prop.Identifier.Text}(){constKw}");
                WriteLine("{");
                _indent++;
                EmitSyncBodyViaIr(accessor.Body);
                _indent--;
                WriteLine("}");
                _sb.AppendLine();
            }
            else if (accessor.IsKind(SyntaxKind.SetAccessorDeclaration))
            {
                ResetLineDirective();
                EmitLineDirective(accessor);
                WriteLine($"void {className}::{prop.Identifier.Text}({type} value)");
                WriteLine("{");
                _indent++;
                EmitSyncBodyViaIr(accessor.Body);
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
        || f.Type is { IsReferenceType: true, NullableAnnotation: NullableAnnotation.Annotated }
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
            if (symbol != null && _frameLocals.Contains(symbol))
            {
                var slot = Slot(symbol);
                // The assignment target renders first; consume the one-shot suppress
                // so a same-symbol read on the RHS still renders as a read.
                if (SymbolEqualityComparer.Default.Equals(symbol, _suppressRead))
                {
                    _suppressRead = null;
                    return Ref(slot, write: true);
                }
                return Ref(slot, write: false);
            }
        }
        return base.TranslateIdentifier(id);
    }

    // A simple `x = ...` assignment to a framed local: its target is a definite write
    // (a kill). Compound and non-identifier targets stay reads via the base path.
    protected override string TranslateAssignment(AssignmentExpressionSyntax assign)
    {
        if (_recording && assign.OperatorToken.IsKind(SyntaxKind.EqualsToken)
            && assign.Left is IdentifierNameSyntax
            && _model.GetSymbolInfo(assign.Left).Symbol is { } lsym
            && _frameLocals.Contains(lsym))
        {
            var prev = _suppressRead;
            _suppressRead = lsym;
            var s = base.TranslateAssignment(assign);   // LHS render records the write
            _suppressRead = prev;
            return s;
        }
        return base.TranslateAssignment(assign);
    }

    // In an async body a return completes the frame via the direct-resume trampoline;
    // in the frameless specialization there is no frame, so it returns Complete inline.
    protected override void GenerateReturn(ReturnStatementSyntax ret)
    {
        if (_workerType != null)
        {
            // a worker body completes by returning the packed result (lands in _wkDone)
            EmitLineDirective(ret);
            if (ret.Expression == null)
                WriteLine("return _ASYNC_RES(0, AsyncResult::Complete);");
            else
                WriteLine($"return _ASYNC_RES((intptr_t)({TranslateExpression(ret.Expression)}), AsyncResult::Complete);");
            return;
        }
        if (_packedReturnType != null && ret.Expression != null)
        {
            WriteLine(PackedReturn(ret.Expression));
            return;
        }
        if (!_inAsync) { base.GenerateReturn(ret); return; }
        if (_forwardAsync)
        {
            WriteLine(ForwardReturn(ret.Expression!));
            return;
        }
        if (_framelessAsync)
        {
            WriteLine(ret.Expression != null
                ? $"return _ASYNC_RES((intptr_t)({TranslateExpression(ret.Expression)}), AsyncResult::Complete);"
                : "return _ASYNC_RES(0, AsyncResult::Complete);");
            return;
        }
        if (ret.Expression == null)
        {
            WriteLine(Complete("0"));
            return;
        }
        int n0 = _tempN;
        var v = SplitExpr(ret.Expression);   // may emit stepping temps into this state
        if (_tempN != n0) EmitLineDirective(ret, force: true);
        WriteLine(Complete($"(intptr_t)({v})"));
    }

    // break/continue that bind to a *state-lowered* loop must jump between
    // states - a plain break/continue would bind to the emitted state-machine
    // switch (continue replays the current state forever). A loop without
    // awaits is emitted as real C++, where the plain forms are correct.
    protected override void GenerateBreak(BreakStatementSyntax stmt)
    {
        if (_inAsync && BindsToLoweredLoop(stmt) && _loops.Count > 0)
            WriteLine($"{{ {Trans(_loops.Peek().brk)} }}");   // edge: DeferStatement's pre-scan
        else
            base.GenerateBreak(stmt);
    }

    protected override void GenerateContinue(ContinueStatementSyntax stmt)
    {
        if (_inAsync && BindsToLoweredLoop(stmt) && _loops.Count > 0)
            WriteLine($"{{ {Trans(_loops.Peek().cont)} }}");   // edge: DeferStatement's pre-scan
        else
            base.GenerateContinue(stmt);
    }

    // The nearest enclosing loop/switch decides what break/continue bind to;
    // state-lowered means that construct contains awaits.
    private bool BindsToLoweredLoop(StatementSyntax stmt)
    {
        foreach (var anc in stmt.Ancestors())
        {
            switch (anc)
            {
                case SwitchStatementSyntax sw when stmt is BreakStatementSyntax:
                    return false;   // binds to the switch (never lowered)
                case ForStatementSyntax or WhileStatementSyntax or DoStatementSyntax or ForEachStatementSyntax:
                    return StatementContainsAwait((StatementSyntax)anc);
                case MethodDeclarationSyntax:
                    return false;
            }
        }
        return false;
    }

    // `throw new ExType(value)` is the transpiled async_throw: complete the frame
    // with the exception-carrying result (frameless methods return it inline).
    protected override void GenerateThrow(ThrowStatementSyntax t)
    {
        if (_workerType != null)
        {
            var wparts = ExceptionParts(t)
                ?? throw new TranspileException(
                    $"Only `throw new <[Exception] type>(value)` is supported, at {t.GetLocation().GetLineSpan()}");
            var wvalue = wparts.Value != null ? $"(intptr_t)({TranslateExpression(wparts.Value)})" : "0";
            WriteLine($"return _ASYNC_RES({wvalue}, (AsyncResult)::kernel::ExceptionType({wparts.Type}));");
            return;
        }
        if (!_inAsync) { base.GenerateThrow(t); return; }
        var parts = ExceptionParts(t)
            ?? throw new TranspileException(
                $"Only `throw new <[Exception] type>(value)` is supported, at {t.GetLocation().GetLineSpan()}");
        var type = parts.Type;
        var value = parts.Value != null ? $"(intptr_t)({TranslateExpression(parts.Value)})" : "0";
        if (_framelessAsync || _forwardAsync)
            WriteLine($"return _ASYNC_RES({value}, (AsyncResult)::kernel::ExceptionType({type}));");
        else
            WriteLine($"return _drThrow(MemPoolGet<{_frameType}>(), __base, {value}, ::kernel::ExceptionType({type}));");
    }

    // Framed locals live in the frame; only their initialization is emitted.
    protected override void GenerateLocalDeclaration(LocalDeclarationStatementSyntax local)
    {
        if (!_inAsync) { base.GenerateLocalDeclaration(local); return; }
        RejectUsingDeclaration(local);   // the async paths must fail as loud as the base
        foreach (var v in local.Declaration.Variables)
        {
            var declared = _model.GetDeclaredSymbol(v);
            if (declared != null && _frameLocals.Contains(declared))
            {
                if (v.Initializer != null)
                {
                    var init = TranslateExpression(v.Initializer.Value);
                    WriteLine($"{Ref(Slot(declared), write: true)} = {init};");
                }
            }
            else
            {
                var t = local.Declaration.Type.IsVar ? "auto" : MapType(local.Declaration.Type);
                var init = v.Initializer != null ? $" = {TranslateExpression(v.Initializer.Value)}" : "";
                WriteLine($"{t} {v.Identifier.Text}{init};");
            }
        }
    }

    // For a base-generated (await-free) loop inside an async body, a counter that
    // lives in the frame is assigned (no type); a non-framed counter - the usual
    // case, since an await-free loop is single-state so its counter never crosses
    // a suspension - is a plain typed local. Gating on _frameLocals mirrors
    // EmitForInit/GenerateLocalDeclaration; force-framing every counter emitted
    // `f.<slot>` for a field that does not exist (and had no `f` at all in a
    // frameless method).
    protected override string ForInit(ForStatementSyntax forStmt)
    {
        if (_inAsync && forStmt.Declaration is { } decl)
        {
            var type = decl.Type.IsVar ? "auto" : MapType(decl.Type);
            return string.Join(", ", decl.Variables.Select(v =>
            {
                var sym = _model.GetDeclaredSymbol(v);
                var init = v.Initializer != null ? $" = {TranslateExpression(v.Initializer.Value)}" : "";
                if (sym != null && _frameLocals.Contains(sym))
                    return v.Initializer != null ? $"{Ref(Slot(sym), write: true)}{init}" : $"f.{Slot(sym)}{init}";
                return $"{type} {v.Identifier.Text}{init}";
            }));
        }
        return base.ForInit(forStmt);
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
