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
    private bool _planning;                 // pass 1: assign states + record refs, no emit
    private bool _closed;                   // current state ended in a return/transition
    // A state-body instruction: the emitted C++ line plus the framed reads/writes it
    // carries. A null Text is a refs-only entry (a state-boundary ref group with no
    // line); emission skips it, the liveness analysis reads its Refs like any other.
    private readonly record struct Instr(string? Text, FrameRef[] Refs);
    private List<List<Instr>> _stateBodies = new();
    private List<Instr>? _stateSink;        // when set, WriteLine routes here
    private readonly HashSet<int> _backedgeStates = new();   // states with an await-free loop/goto (intra-state backedge)
    private int _curState;

    // ---- Structural liveness analysis (pass 2a) ----
    // The frame-slot analysis reads roles and control-flow directly from the state
    // walk instead of regex-scraping the emitted C++: as each state line is appended
    // its framed reads/writes are captured onto the instruction, and every transition
    // records a successor edge. `_recording` is on only during the analysis pass.
    private bool _recording;
    private List<HashSet<int>> _succ = new();                            // per state: successor edges
    private readonly List<FrameRef> _pendingRefs = new();               // refs of the line being assembled
    private ISymbol? _suppressRead;   // a simple-assignment target: its identifier render is the write we record
    private string? _awaitStoreSlot;  // framed slot an await result stores into (recorded per emit site)
    private bool _awaitStoreKill;     // the await store is a simple `=` (a kill), not a compound op
    private IReadOnlyList<string> _awaitStoreReads = Array.Empty<string>();  // framed reads in a complex store lvalue
    private bool _discardToWaitResult;  // a discarded final await whose inline result must land in waitResult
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
            _sb.AppendLine($"#include <{_options.AsyncRuntimeInclude}>");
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
                var placement = MemberMarkers.Placement(field, _model);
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
                            case MethodDeclarationSyntax method when method.Body is { Statements.Count: > 0 } && method.TypeParameterList == null && !MemberMarkers.ForcesHeaderBody(method, _model) && !MemberMarkers.IsInlinableBody(method, _model) && !MemberMarkers.IsDeferInline(method, _model):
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
            if (m is MethodDeclarationSyntax method && method.Body is { Statements.Count: > 0 } && method.TypeParameterList == null && !MemberMarkers.ForcesHeaderBody(method, _model) && !MemberMarkers.IsInlinableBody(method, _model) && !MemberMarkers.IsDeferInline(method, _model))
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
            if (method.Body != null) GenerateBlock(method.Body);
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
        var retDecl = packedWords is int w ? $"Packed<{ret}, {w} * sizeof(intptr_t)>" : ret;
        _packedReturnType = packedWords is int ? ret : null;
        _packedReturnSymbol = packedWords is int ? _model.GetTypeInfo(method.ReturnType).Type : null;
        _packedReturnWords = packedWords ?? 0;
        BeginBody(method.Body);
        ResetLineDirective();
        EmitLineDirective(method);
        WriteLine($"{MemberMarkers.Placement(method, _model)}{retDecl} {className}::{name}({parms}){constSuffix}");
        WriteLine("{");
        _indent++;
        if (method.Body != null)
            GenerateBlock(method.Body);
        _indent--;
        WriteLine("}");
        _sb.AppendLine();
        _packedReturnType = null;
    }

    // Emits the validated direct-resume coroutine lowering (see docs/async-lowering).
    // A transpiled function presents the async_once-style signature (AsyncFrame&),
    // so a caller binds it with contAfter==true and resumes via next2 - arguments
    // are evaluated exactly once, for any caller (transpiled or native). The
    // function owns its frame, registers its resume on the task when it suspends,
    // and trampolines to its caller on completion via AsyncResult::Continue.
    //
    // Three pieces per method: the public entry (allocates and seeds the frame,
    // runs the body from state 0), a body state machine (the for(;;) switch), and a
    // static step thunk installed as the spec's resume (recovers the state from
    // cont and, for instance methods, the object from the frame).
    private void GenerateAsyncMethodImpl(string className, MethodDeclarationSyntax method)
    {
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
        var bodyFn = $"_{name}_body";
        var stepFn = $"_{name}_step";

        _inAsync = true;
        // A framed bare-Task method (a forwarder to a native child): its `return <task>`
        // statements are lowered as return-awaits.
        _bareTaskMethod = !HasModifier(method, SyntaxKind.AsyncKeyword);

        // Pass 1 - plan: walk the control-flow into states and record, per local,
        // which states reference it. A local referenced in >= 2 states cannot live
        // in a single case scope, so it must be framed; one confined to a single
        // state stays a plain C++ local. A parameter is framed whenever it is used
        // at all: the body state machine runs in a separate function with no access
        // to the entry's arguments, so any used parameter is snapshotted into the
        // frame by the entry.
        _planning = true;
        _localStates = new(SymbolEqualityComparer.Default);
        BuildStates(method);
        _planning = false;

        _frameLocals = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var (sym, states) in _localStates)
            if (states.Count >= (sym is IParameterSymbol ? 1 : 2))
                _frameLocals.Add(sym);

        // Split-state bodies run in static frame functions - implicit-this member
        // references render through the captured __self, and static members get
        // class qualification (the free-function rule).
        _asyncSelf = _options.SplitAsyncStates && !isStatic ? "__self" : null;
        if (_options.SplitAsyncStates) _inFreeFunction = true;

        // Pass 2a - the analysis pass: walk the states recording the CFG structurally
        // (successor edges + per-state framed reads/writes with roles) as the walk
        // runs, instead of scraping the emitted C++. Each variable is in its own named
        // slot here (a unique raw name, so two same-named locals in disjoint scopes stay
        // distinct); _tempSlot still holds the previous method's coloring, so it is
        // cleared for the raw temp names the analysis keys on.
        PopulateRawSlots(method);
        _tempSlot.Clear();
        _recording = true;
        BuildStates(method);
        _recording = false;

        // Slot coloring: framed variables of the same type whose live ranges never
        // overlap share one frame slot.
        var frameDecls = ComputeFrameSlots(method);

        // The reachable states, from the structural CFG (state 0 is the entry). Split
        // mode keeps a referenced-but-empty state as an unreachable stub; captured now
        // because the re-emit pass runs with recording off, clearing _succ.
        var referenced = new HashSet<int> { 0 };
        foreach (var e in _succ) referenced.UnionWith(e);

        // Pass 2b - re-emit with the assigned (possibly shared) slot names.
        BuildStates(method);
        _stateSink = null;
        _asyncSelf = null;
        _inFreeFunction = false;


        _inAsync = false;
        _bareTaskMethod = false;

        // Frame struct (file-local to the .cpp). Header, then the caller frame and
        // the suspended flag (used by the completion trampoline), then - for an
        // instance method - the object (so the static step thunk can recover it),
        // then framed variables. The state lives in the AsyncFrame cont slot (opaque
        // to the scheduler), so it needs no word of its own.
        var selfDecl = isStatic ? "" : $" {className}* __self;";
        var extra = frameDecls.Count > 0 ? " " + string.Join(" ", frameDecls.Select(d => d + ";")) : "";

        if (_options.SplitAsyncStates)
        {
            WriteSplitStates(className, method, frameType, isStatic, selfDecl, extra, referenced);
            _packedReturnType = null;
            return;
        }

        WriteLine($"namespace {{ struct {frameType} {{ AsyncFrame __async; AsyncFrame* __caller; bool __suspended;{selfDecl}{extra} }}; }}");
        _sb.AppendLine();

        // Body state machine. __state arrives as 0 from the entry, or the persisted
        // resume state from the step thunk.
        ResetLineDirective();
        EmitLineDirective(method);
        WriteLine($"async_res_t {className}::{bodyFn}(AsyncFrame* __base, int __state)");
        WriteLine("{");
        _indent++;
        WriteLine($"[[maybe_unused]] {frameType}& f = *({frameType}*)__base;");
        WriteLine("for (;;)");
        WriteLine("{");
        _indent++;
        WriteLine("switch (__state)");
        WriteLine("{");
        for (int i = 0; i < _stateBodies.Count; i++)
        {
            WriteLine($"case {i}:");
            WriteLine("{");
            _indent++;
            foreach (var instr in _stateBodies[i])
                if (instr.Text != null) WriteLine(instr.Text);
            _indent--;
            WriteLine("}");
        }
        WriteLine("}");   // switch
        _indent--;
        WriteLine("}");   // for
        _indent--;
        WriteLine("}");   // body
        _sb.AppendLine();

        // Step thunk: the spec's resume entry. Recovers the state from cont and (for
        // instance methods) the object from the frame, then runs the body.
        var dispatch = isStatic
            ? $"{bodyFn}(__base, (int)(intptr_t)__base->cont)"
            : $"(({frameType}*)__base)->__self->{bodyFn}(__base, (int)(intptr_t)__base->cont)";
        WriteLine($"async_res_t {className}::{stepFn}(AsyncFrame* __base) {{ return {dispatch}; }}");
        WriteLine($"static const AsyncSpec {frameType}_spec = {{ MemPoolGet<{frameType}>(), sizeof({frameType}), nullptr, &_async_epilog, &{className}::{stepFn} }};");
        _sb.AppendLine();

        // Public entry: async_res_t M(AsyncFrame&, args). Allocates and seeds the
        // frame, snapshots used parameters, runs the body from state 0.
        var entryParms = GenerateParameterList(method.ParameterList);
        var entrySig = string.IsNullOrEmpty(entryParms)
            ? "AsyncFrame& __caller"
            : $"AsyncFrame& __caller, {entryParms}";
        ResetLineDirective();
        EmitLineDirective(method);
        WriteLine($"async_res_t {className}::{name}({entrySig})");
        WriteLine("{");
        _indent++;
        // The alloc + spec/caller/suspended seed is shared (_drEnter); only the
        // object and param snapshots are method-specific.
        WriteLine($"auto* __f = ({frameType}*)_drEnter(&{frameType}_spec, &__caller);");
        if (!isStatic) WriteLine("__f->__self = this;");
        foreach (var p in method.ParameterList.Parameters)
            if (_model.GetDeclaredSymbol(p) is IParameterSymbol ps && _frameLocals.Contains(ps))
            {
                if (_typeMapper.MapType(ps.Type) == "va_list")
                    WriteLine($"va_copy(__f->{Slot(ps)}, {ps.Name});");
                else
                    WriteLine($"__f->{Slot(ps)} = {ps.Name};");
            }
        WriteLine($"return {bodyFn}(&__f->__async, 0);");
        _indent--;
        WriteLine("}");
        _sb.AppendLine();
    }

    // ===== Split-state emission (--split-async-states) =====
    // Each state becomes a static member function of the frame struct: cont holds
    // the *state function pointer* (a real continuation, like the 1.x native
    // macros), transitions are tail calls, and there is no step thunk and no spec
    // resume - the runtime resumes straight through cont. The frame struct lives in
    // the global namespace (uniquely named) so the class can befriend it, which
    // keeps private-member access working from the static state bodies. The tail-call
    // shape is emitted directly by the transition helpers (Trans/CondTrans/ContRef),
    // so there is no post-hoc line rewriting.

    private void WriteSplitStates(string className, MethodDeclarationSyntax method,
        string frameType, bool isStatic, string selfDecl, string extra, HashSet<int> referenced)
    {
        var name = method.Identifier.Text;
        // The state bodies are already tail-call form (Trans/CondTrans/ContRef emit
        // split transitions directly in split mode), so no line rewrite is needed.
        var states = _stateBodies;

        // frame struct: global namespace (befriended by the class), states as statics
        WriteLine($"struct {frameType}");
        WriteLine("{");
        _indent++;
        WriteLine($"AsyncFrame __async; AsyncFrame* __caller; bool __suspended;{selfDecl}{extra}");
        for (int i = 0; i < states.Count; i++)
            if (states[i].Count > 0 || referenced.Contains(i))
                WriteLine($"static async_res_t s{i}(AsyncFrame* __base);");
        _indent--;
        WriteLine("};");
        _sb.AppendLine();

        for (int i = 0; i < states.Count; i++)
        {
            if (states[i].Count == 0 && !referenced.Contains(i)) continue;   // orphan (e.g. a Return-await's cont)
            ResetLineDirective();
            WriteLine($"async_res_t {frameType}::s{i}(AsyncFrame* __base)");
            WriteLine("{");
            _indent++;
            WriteLine($"[[maybe_unused]] {frameType}& f = *({frameType}*)__base;");
            if (!isStatic) WriteLine($"[[maybe_unused]] auto* __self = f.__self;");
            if (states[i].Count == 0)
                WriteLine("for (;;) { }   // referenced but empty: must be unreachable");
            else
                foreach (var instr in states[i])
                    if (instr.Text != null) WriteLine(instr.Text);
            _indent--;
            WriteLine("}");
            _sb.AppendLine();
        }

        // spec: no resume - the runtime resumes through cont (the state fnptr)
        WriteLine($"static const AsyncSpec {frameType}_spec = {{ MemPoolGet<{frameType}>(), sizeof({frameType}), nullptr, &_async_epilog, nullptr }};");
        _sb.AppendLine();

        // public entry: seed the frame, run state 0
        var entryParms = GenerateParameterList(method.ParameterList);
        var entrySig = string.IsNullOrEmpty(entryParms)
            ? "AsyncFrame& __caller"
            : $"AsyncFrame& __caller, {entryParms}";
        ResetLineDirective();
        EmitLineDirective(method);
        WriteLine($"async_res_t {className}::{name}({entrySig})");
        WriteLine("{");
        _indent++;
        WriteLine($"auto* __f = ({frameType}*)_drEnter(&{frameType}_spec, &__caller);");
        if (!isStatic) WriteLine("__f->__self = this;");
        foreach (var p in method.ParameterList.Parameters)
            if (_model.GetDeclaredSymbol(p) is IParameterSymbol ps && _frameLocals.Contains(ps))
            {
                if (_typeMapper.MapType(ps.Type) == "va_list")
                    WriteLine($"va_copy(__f->{Slot(ps)}, {ps.Name});");
                else
                    WriteLine($"__f->{Slot(ps)} = {ps.Name};");
            }
        WriteLine($"return {frameType}::s0(&__f->__async);");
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

        var entryParms = GenerateParameterList(method.ParameterList);
        // A forwarder passes its caller frame through, so it names the parameter.
        var callerParam = shape == AsyncShape.Forward ? "AsyncFrame& __caller" : "AsyncFrame&";
        var sig = string.IsNullOrEmpty(entryParms) ? callerParam : $"{callerParam}, {entryParms}";
        ResetLineDirective();
        EmitLineDirective(method);
        WriteLine($"async_res_t {className}::{method.Identifier.Text}({sig})");
        WriteLine("{");
        _indent++;

        if (shape == AsyncShape.Forward)
        {
            _forwardAsync = true;
            if (method.ExpressionBody != null)
                WriteLine(ForwardReturn(method.ExpressionBody.Expression));
            else if (method.Body != null)
                GenerateBlock(method.Body);
            _forwardAsync = false;
        }
        else if (shape == AsyncShape.TailSuspend)
        {
            // Leading statements (if any) run first; an arrow body has none. The
            // tail await is the last statement's expression, or the arrow body.
            InvocationExpressionSyntax inv;
            if (method.Body is { } body)
            {
                for (int i = 0; i < body.Statements.Count - 1; i++)
                    GenerateStatement(body.Statements[i]);
                inv = (InvocationExpressionSyntax)((AwaitExpressionSyntax)
                    ((ExpressionStatementSyntax)body.Statements[^1]).Expression).Expression;
            }
            else
            {
                inv = (InvocationExpressionSyntax)((AwaitExpressionSyntax)method.ExpressionBody!.Expression).Expression;
            }
            var kind = AsyncClassifier.SuspendKind(inv, _model, _options);
            WriteLine($"return _ASYNC_RES({IntrinsicArg(inv, kind)}, AsyncResult::{kind});");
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
        {
            if (method.Body != null) GenerateBlock(method.Body);
            if (method.Body?.Statements.LastOrDefault() is not (ReturnStatementSyntax or ThrowStatementSyntax))
                WriteLine("return _ASYNC_RES(0, AsyncResult::Complete);");
        }

        _indent--;
        WriteLine("}");
        _sb.AppendLine();
        _framelessAsync = false;
        _inAsync = false;
    }

    // Translates `return <task>;` in a bare Task-returning method into a frameless
    // forward: a transpiled child is called with our caller frame passed through, a
    // suspend intrinsic returns its wait, and a completed-task factory returns Complete.
    private string ForwardReturn(ExpressionSyntax expr)
    {
        if (expr is InvocationExpressionSyntax inv && _model.GetSymbolInfo(inv).Symbol is IMethodSymbol m)
        {
            if (AsyncClassifier.IsSuspendIntrinsic(inv, _model, _options))
            {
                var kind = AsyncClassifier.SuspendKind(inv, _model, _options);
                return $"return _ASYNC_RES({IntrinsicArg(inv, kind)}, AsyncResult::{kind});";
            }
            if (m is { Name: "FromResult", ContainingType.Name: "Task" or "ValueTask" })
                return $"return _ASYNC_RES((intptr_t)({TranslateExpression(inv.ArgumentList.Arguments[0].Expression)}), AsyncResult::Complete);";
            // A transpiled async child (source-defined) or a native async_once share
            // the AsyncFrame& ABI: pass the caller frame straight through, so the
            // child links directly to the original caller.
            if (AsyncClassifier.IsAsyncOnce(m)
                || (m.DeclaringSyntaxReferences.Length > 0 && (m.IsAsync || m.ReturnType.Name is "Task" or "ValueTask")))
            {
                var callee = TranslateAwaitCallee(inv.Expression);
                var args = TranslateArguments(inv);
                return $"return {callee}({string.Join(", ", new[] { "__caller" }.Concat(args))});";
            }
        }
        if (_model.GetSymbolInfo(expr).Symbol is { Name: "CompletedTask" })
            return "return _ASYNC_RES(0, AsyncResult::Complete);";

        throw new TranspileException(
            $"unsupported Task return at {expr.GetLocation().GetLineSpan()} - a bare Task-returning "
            + "method must forward to an async method, a suspend intrinsic, or Task.FromResult/CompletedTask");
    }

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
            if (_model.GetDeclaredSymbol(p) is IParameterSymbol ps && _frameLocals.Contains(ps)) Assign(ps);
        if (method.Body != null)
            foreach (var d in method.Body.DescendantNodes().OfType<VariableDeclaratorSyntax>())
                if (_model.GetDeclaredSymbol(d) is ILocalSymbol l && _frameLocals.Contains(l)) Assign(l);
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
        // decomposition temps color exactly like locals: the analysis pass records
        // their reads (Val.Reads) and writes (AssignLive) as `__xN` refs.
        foreach (var (name, type) in _exprTempDecls)
            vars.Add((null, name, type));

        _frameSlot = new(SymbolEqualityComparer.Default);
        _tempSlot.Clear();
        if (vars.Count == 0) return new();

        var names = vars.Select(v => v.name).ToHashSet();
        int n = _succ.Count;

        // The CFG (successor edges) and per-state framed reads/writes were captured
        // structurally by the analysis pass (2a) as it walked - edges at each
        // transition, roles at each reference. A write is a state-level kill only when
        // it definitely executes; a reference under await-free conditional control
        // flow counts as a ref but never truncates liveness. Refs stay grouped per
        // emitted line so a value that dies mid-state can share a slot with one born
        // later in the same state.
        var succ = _succ;
        var reads = new List<HashSet<string>>();
        var writes = new List<HashSet<string>>();
        var refLines = new List<Dictionary<string, (int First, int Last)>>();
        for (int s = 0; s < n; s++)
        {
            reads.Add(new()); writes.Add(new()); refLines.Add(new());
            // The per-line ref groups are the instructions that carry any refs, in
            // order - the same grouping the old parallel per-line scrape produced.
            var lines = _stateBodies[s].Where(i => i.Refs.Length > 0).Select(i => i.Refs).ToList();
            for (int li = 0; li < lines.Count; li++)
            {
                int lineNo = li + 1;
                foreach (var r in lines[li])
                {
                    if (!names.Contains(r.Name)) continue;
                    refLines[s][r.Name] = refLines[s].TryGetValue(r.Name, out var span)
                        ? (span.First, lineNo) : (lineNo, lineNo);
                    if (r.Write && !r.Cond) writes[s].Add(r.Name);
                    else reads[s].Add(r.Name);
                }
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
                var inSet = new HashSet<string>(reads[s]);
                foreach (var v in outSet) if (!writes[s].Contains(v)) inSet.Add(v);
                if (!outSet.SetEquals(liveOut[s])) { liveOut[s] = outSet; changed = true; }
                if (!inSet.SetEquals(liveIn[s])) { liveIn[s] = inSet; changed = true; }
            }
        }

        // Interference: per state, each variable occupies a line-index interval -
        // from the state entry when live-in (or its first reference), to the state
        // exit when live-out (or its last reference). Two variables conflict when
        // their intervals overlap in any state. This lets a value that dies mid-state
        // share a slot with one born later in the same state (sequential decomposed
        // expressions), while boundary-live pairs still conflict as before.
        var conflict = names.ToDictionary(x => x, _ => new HashSet<string>());
        for (int s = 0; s < n; s++)
        {
            var intervals = new List<(string name, int start, int end)>();
            foreach (var name in names)
            {
                bool isIn = liveIn[s].Contains(name), isOut = liveOut[s].Contains(name);
                bool hasRef = refLines[s].TryGetValue(name, out var span);
                if (!isIn && !isOut && !hasRef) continue;
                int start = isIn ? 0 : span.First;
                int end = isOut ? int.MaxValue : (hasRef ? span.Last : 0);
                // An await-free loop or goto inside the state re-executes earlier
                // lines after later ones, so line spans are meaningless there:
                // anything referenced in such a state conflicts with everything live.
                if (hasRef && _backedgeStates.Contains(s)) { start = 0; end = int.MaxValue; }
                intervals.Add((name, start, end));
            }
            for (int i = 0; i < intervals.Count; i++)
                for (int j = i + 1; j < intervals.Count; j++)
                    if (intervals[i].start <= intervals[j].end && intervals[j].start <= intervals[i].end)
                    { conflict[intervals[i].name].Add(intervals[j].name); conflict[intervals[j].name].Add(intervals[i].name); }
        }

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
                if (nameToSym[mem] is ISymbol sym) _frameSlot[sym] = field;
                else _tempSlot[mem] = field;
            }
            decls.Add($"{type} {field}");
        }
        return decls;
    }

    // ===== Async control-flow lowering (CFG -> states) =====
    // The same walk runs twice: once with _planning=true to allocate states and
    // record which states each local is referenced in, then again to emit. Both
    // passes allocate states in the same order, so state numbers match.

    private void BuildStates(MethodDeclarationSyntax method)
    {
        _stateBodies = new();
        _succ = new();
        _pendingRefs.Clear();
        _backedgeStates.Clear();
        BeginBody(method.Body);   // per pass, so 2a and 2b emit identical temp names
        _condDepth = 0;
        _loops.Clear();
        _exprTempDecls.Clear();
        _exprTempN = 0;
        SwitchTo(NewState());   // state 0

        // Used parameters are snapshotted into the frame by the entry, not here, so
        // the body needs no parameter handling - references to framed parameters go
        // through the frame like any other framed symbol.

        if (method.Body != null)
            EmitStmts(method.Body.Statements);
        else if (method.ExpressionBody != null)
            EmitStatement(SyntaxFactoryReturn(method.ExpressionBody.Expression));

        if (!_closed)
            Close("return _drComplete(&f.__async, f.__caller, f.__suspended, 0);");
        FlushRefLine();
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
        _succ.Add(new());
        return _stateBodies.Count - 1;
    }

    private void SwitchTo(int state)
    {
        FlushRefLine();   // a state boundary ends the pending line
        _curState = state;
        _stateSink = _stateBodies[state];
        _closed = false;
        ResetLineDirective();
    }

    // Appends an emitted line as an instruction, draining the pending framed refs onto
    // it. A `#line` directive is not a line, so it carries no refs and does not drain -
    // the pending refs belong to the code line that follows it.
    private void SinkAdd(string line)
    {
        FrameRef[] refs = Array.Empty<FrameRef>();
        if (_recording && _pendingRefs.Count > 0 && !line.TrimStart().StartsWith("#line"))
        {
            refs = _pendingRefs.ToArray();
            _pendingRefs.Clear();
        }
        _stateSink!.Add(new Instr(line, refs));
    }

    // A structural successor edge: recorded when a transition to `target` is built,
    // so the CFG comes from the walk, not from scraping `__state = N` out of text.
    private void RecordEdge(int target)
    {
        if (_recording) _succ[_curState].Add(target);
    }

    // A framed read/write produced while assembling the current line.
    private void RecordRef(string name, bool write)
    {
        if (_recording) _pendingRefs.Add(new FrameRef(name, write, _condDepth > 0));
    }

    // Records the write of a framed target given its rendered `f.<slot>` form; the
    // lowering builds these directly (not through TranslateIdentifier), and some are
    // emitted into more than one state, so the write is recorded at each emit site.
    private void RecordFWrite(string fExpr)
    {
        if (_recording && fExpr.StartsWith("f.")) RecordRef(fExpr[2..], write: true);
    }

    // A state boundary with refs still pending (recorded but not yet drained onto a
    // line) parks them as a refs-only instruction. In practice a record is always
    // followed by the line that consumes it, so this only guards the edge case.
    private void FlushRefLine()
    {
        if (!_recording || _pendingRefs.Count == 0) return;
        _stateSink!.Add(new Instr(null, _pendingRefs.ToArray()));
        _pendingRefs.Clear();
    }

    // The base generator emits an await-free loop/goto into the current state: its
    // backedge re-executes earlier lines, so line-interval reasoning is unsound there.
    protected override void NoteBackedge()
    {
        if (_stateSink != null) _backedgeStates.Add(_curState);
    }

    private void Emit(string line) => SinkAdd(line);
    private void Close(string line) { SinkAdd(line); _closed = true; }

    // Transitions are emitted in the shape the active mode needs: switch mode sets
    // `__state` and re-loops; split mode tail-calls the target state function. The
    // structural edge is the same either way, so there is no post-hoc text rewrite.
    private string Trans(int t)
        => _options.SplitAsyncStates ? $"return s{t}(__base);" : $"__state = {t}; continue;";
    private string CondTrans(string cond, int t, int f)
        => _options.SplitAsyncStates
            ? $"if ({cond}) {{ return s{t}(__base); }} else {{ return s{f}(__base); }}"
            : $"if ({cond}) {{ __state = {t}; }} else {{ __state = {f}; }} continue;";
    private string ContRef(int t)
        => _options.SplitAsyncStates ? $"(contptr_t)&s{t}" : $"(contptr_t)(intptr_t){t}";

    // An unconditional transition to `target`: records the structural successor edge
    // and closes the state with the mode-appropriate transition.
    private void Goto(int target)
    {
        RecordEdge(target);
        Close(Trans(target));
    }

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

        // Await-free statements (including await-free control flow) are emitted as
        // ordinary C++ within the current state. In a bare-Task method a `return
        // <task>` is a return-await (a suspend point), so a statement wrapping one
        // must be state-lowered, not emitted whole - otherwise the nested return
        // reaches the plain generator and mis-calls the child with the wrong ABI.
        if (!StatementContainsAwait(stmt) && !(_bareTaskMethod && ContainsReturnStatement(stmt)))
        {
            if (_planning) RecordRefs(stmt, _curState);
            else GenerateStatement(stmt);
            if (stmt is ReturnStatementSyntax or ThrowStatementSyntax) _closed = true;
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
                if (_planning) RecordRefs(v, _curState);
                else Close($"return _drComplete(&f.__async, f.__caller, f.__suspended, (intptr_t)({TranslateExpression(v)}));");
                _closed = true;
                return;
            }
            EmitAwaitInvocation(bi, AwaitKind.Return, lhs: null, declLocal: null);
            return;
        }
        if (_bareTaskMethod && _model.GetSymbolInfo(expr).Symbol is { Name: "CompletedTask" })
        {
            if (!_planning) Close("return _drComplete(&f.__async, f.__caller, f.__suspended, 0);");
            _closed = true;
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
            RecordReads(v.Reads);
            if (!_planning) Close($"return _drComplete(&f.__async, f.__caller, f.__suspended, (intptr_t)({v.Cpp}));");
            _closed = true;
            return;
        }
        if (_planning) RecordRefs(expr, _curState);
        else Close($"return _drComplete(&f.__async, f.__caller, f.__suspended, (intptr_t)({TranslateExpression(expr)}));");
        _closed = true;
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
            if (_planning) RecordRefs(ini, _curState); else Emit($"{TranslateExpression(ini)};");

        int header = NewState(), body = NewState(), inc = NewState(), after = NewState();
        Goto(header);

        SwitchTo(header);
        if (stmt.Condition != null)
            EmitConditionBranch(stmt.Condition, body, after);
        else if (!_planning)
        { RecordEdge(body); RecordEdge(after); Close(CondTrans("true", body, after)); }

        SwitchTo(body);
        _loops.Push((after, inc));
        EmitStatement(stmt.Statement);
        _loops.Pop();
        if (!_closed) Goto(inc);

        SwitchTo(inc);
        foreach (var incr in stmt.Incrementors)
            if (_planning) RecordRefs(incr, _curState); else Emit($"{TranslateExpression(incr)};");
        Goto(header);

        SwitchTo(after);
    }

    private void EmitForInit(VariableDeclarationSyntax decl)
    {
        foreach (var v in decl.Variables)
        {
            if (_planning) { RecordRefs(v, _curState); continue; }
            var sym = _model.GetDeclaredSymbol(v);
            bool framed = sym != null && _frameLocals.Contains(sym);
            var init = v.Initializer != null ? SplitExpr(v.Initializer.Value) : null;
            if (framed)
            {
                if (init != null) { RecordFWrite($"f.{Slot(sym!)}"); Emit($"f.{Slot(sym!)} = {init};"); }
            }
            else
            {
                var t = decl.Type.IsVar ? "auto" : MapType(decl.Type);
                Emit($"{t} {v.Identifier.Text}{(init != null ? $" = {init}" : "")};");
            }
        }
    }

    private void EmitAwait(StatementSyntax stmt)
    {
        var shape = GetAwaitShape(stmt)!.Value;
        EmitAwaitInvocation((InvocationExpressionSyntax)shape.aw.Expression, shape.kind, shape.lhs, shape.declLocal, storeOp: shape.op);
    }

    private void EmitAwaitInvocation(InvocationExpressionSyntax inv, AwaitKind kind, ExpressionSyntax? lhs, ILocalSymbol? declLocal, (int T, int F)? branch = null, string? storeRaw = null, string storeOp = "=")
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
            {
                if (!_planning) Close(Complete("0"));
                _closed = true;
            }
            return;
        }

        bool asyncOnce = AsyncClassifier.IsAsyncOnceCallee(inv, _model);
        bool transpiled = !asyncOnce && IsTranspiledCallee(inv);
        int resume = NewState(), cont = NewState();

        if (_planning)
        {
            // Transpiled/async_once child: arguments are evaluated once (first-call
            // state only), the result arrives in our waitResult on resume. Full-frame
            // native child: it is re-called on resume, so its arguments are evaluated
            // in the resume state. Either way the assigned target is written on both paths.
            RecordRefs(inv, transpiled || asyncOnce ? _curState : resume);
            if (declLocal != null) { Add(declLocal, _curState); Add(declLocal, resume); }
            if (lhs != null) { RecordRefs(lhs, _curState); RecordRefs(lhs, resume); }
            SwitchTo(resume);
            SwitchTo(cont);
            return;
        }

        EmitLineDirective(inv);
        var callee = TranslateAwaitCallee(inv.Expression);
        var args = inv.ArgumentList.Arguments.Count > 0
            ? ", " + string.Join(", ", TranslateArguments(inv))
            : "";
        // The store carries its assignment operator (`target =` / `target +=`), so
        // the shared result tail just appends the value. The store is emitted into
        // both the inline and resume states, so its framed write is recorded at the
        // emit site (EmitAwaitResult), not here - the target slot is captured now.
        _awaitStoreSlot = null;
        _awaitStoreReads = Array.Empty<string>();
        _awaitStoreKill = storeOp == "=";
        string? store = null;
        if (kind == AwaitKind.Assign)
        {
            var wasRecording = _recording;
            _recording = false;   // the target's framed refs are recorded per emit, not at build
            var target = storeRaw ?? (declLocal != null ? $"f.{Slot(declLocal)}" : TranslateExpression(lhs!));
            _recording = wasRecording;
            store = target + $" {storeOp}";
            // A whole slot (`f.<name>`) is the write target itself; any other lvalue
            // (indexer/member/dotted) writes elsewhere but reads framed receivers/indexes
            // that must survive the await - recorded per emit state in EmitAwaitResult.
            if (IsWholeSlot(target)) _awaitStoreSlot = target[2..];
            else if (lhs != null) _awaitStoreReads = FramedReadsIn(lhs);
        }

        if (asyncOnce)
            EmitAsyncOnceAwait(callee, args, store, kind, resume, cont, branch);
        else if (transpiled)
        {
            // A transpiled child that suspends without its own frame (TailSuspend /
            // forward-to-intrinsic) does not call _drSuspend, so we register the leaf.
            bool childSelfRegisters = !AsyncClassifier.SuspendsFrameless(
                _model.GetSymbolInfo(inv).Symbol as IMethodSymbol, _model, _options);
            EmitTranspiledAwait(callee, args, store, kind, resume, cont, branch, childSelfRegisters);
        }
        else
            EmitNativeAwait(callee, args, store, kind, resume, cont, branch);
        SwitchTo(cont);
    }

    private string Complete(string value) => $"return _drComplete(&f.__async, f.__caller, f.__suspended, {value});";

    // Await of a transpiled child: bind via AsyncFrame& (contAfter==true -> next2),
    // so the child is never re-called and its arguments are evaluated once. On
    // suspend just propagate the wait - the child registers itself as the leaf; on
    // resume read the result the child wrote into our waitResult.
    // The result-consumption tail every await shape shares: complete with the
    // value, branch on it, or store it and continue. `brace` closes the __r
    // block on the inline path.
    private void EmitAwaitResult(string value, AwaitKind kind, string? store, (int T, int F)? branch, int cont, bool brace)
    {
        var close = brace ? " }" : "";
        if (kind == AwaitKind.Return) { Close(Complete(value) + close); return; }
        if (kind == AwaitKind.Branch) { RecordEdge(branch!.Value.T); RecordEdge(branch.Value.F); Close(CondTrans(value, branch.Value.T, branch.Value.F) + close); return; }
        if (store != null)
        {
            // A whole-slot target is a definite write (`=` kills it, a compound op
            // reads-then-writes). A complex lvalue (indexer/member) writes through a
            // place whose receiver/index framed reads must be recorded at each emit
            // state - the store is emitted on both the inline and resume paths.
            if (_awaitStoreSlot != null) RecordRef(_awaitStoreSlot, write: _awaitStoreKill);
            else foreach (var s in _awaitStoreReads) RecordRef(s, write: false);
            Emit($"{store} {value};{close}");
        }
        // A discarded final await consumed straight from waitResult: the inline path
        // must copy the synchronous result there too (see the direct-consume branch).
        else if (_discardToWaitResult && brace) Emit($"f.__async.waitResult.u.value = {value}; }}");
        else if (brace) Emit("}");
        RecordEdge(cont);
        Goto(cont);
    }

    private void EmitTranspiledAwait(string callee, string args, string? store, AwaitKind kind, int resume, int cont, (int T, int F)? branch, bool childSelfRegisters = true)
    {
        // A framed child self-registers its leaf, so we just propagate the wait; a
        // frameless-suspending child does not, so we register our own frame as leaf.
        var suspend = childSelfRegisters ? "__r.p" : "_drSuspend(&f.__async, __r.p)";
        RecordEdge(resume);
        Emit($"{{ __async_res_t __r {{ {callee}(f.__async{args}) }};");
        Emit($"if (__r.u.IsException()) return _drPropagate(&f.__async, f.__caller, f.__suspended, __r.u);");
        Emit($"if (__r.u.type != AsyncResult::Complete) {{ f.__async.cont = {ContRef(resume)}; f.__suspended = true; return {suspend}; }}");
        EmitAwaitResult("__r.u.value", kind, store, branch, cont, brace: true);

        SwitchTo(resume);
        Emit("if (f.__async.waitResult.u.IsException()) return _drPropagate(&f.__async, f.__caller, f.__suspended, f.__async.waitResult.u);");
        EmitAwaitResult("f.__async.waitResult.u.value", kind, store, branch, cont, brace: false);
    }

    // Await of a native async_once child: called with OUR frame (it has none of its
    // own - it writes wait bookkeeping into our header and returns the wait). We are
    // therefore the suspension leaf and register via _drSuspend; on resume the result
    // is in our waitResult, and the child is never re-called.
    //
    // An async_once resolves to a value (a mask/signal wait -> bool) or a wait; it
    // never yields an exception, inline or on resume - so no exception-propagation
    // check is emitted here, unlike a transpiled or native full-async child that can
    // complete-with-exception on the first call.
    private void EmitAsyncOnceAwait(string callee, string args, string? store, AwaitKind kind, int resume, int cont, (int T, int F)? branch)
    {
        RecordEdge(resume);
        Emit($"{{ __async_res_t __r {{ {callee}(f.__async{args}) }};");
        Emit($"if (__r.u.type != AsyncResult::Complete) {{ f.__async.cont = {ContRef(resume)}; f.__suspended = true; return _drSuspend(&f.__async, __r.p); }}");
        EmitAwaitResult("__r.u.value", kind, store, branch, cont, brace: true);

        SwitchTo(resume);
        EmitAwaitResult("f.__async.waitResult.u.value", kind, store, branch, cont, brace: false);
    }

    // Await of a native child: it presents the AsyncFrame** ABI and is re-called on
    // resume, so the first-call state only clears the callee slot then jumps to the
    // shared call state (re-entered directly by the scheduler on resume). This frame
    // is the suspension leaf, so it registers its resume via _drSuspend.
    private void EmitNativeAwait(string callee, string args, string? store, AwaitKind kind, int resume, int cont, (int T, int F)? branch)
    {
        Emit("f.__async.callee = NULL;");
        Goto(resume);

        SwitchTo(resume);
        RecordEdge(resume);
        Emit($"{{ __async_res_t __r {{ {callee}(&f.__async.callee{args}) }};");
        Emit($"if (__r.u.IsException()) return _drPropagate(&f.__async, f.__caller, f.__suspended, __r.u);");
        Emit($"if (__r.u.type != AsyncResult::Complete) {{ f.__async.cont = {ContRef(resume)}; f.__suspended = true; return _drSuspend(&f.__async, __r.p); }}");
        EmitAwaitResult("__r.u.value", kind, store, branch, cont, brace: true);
    }

    private bool TryGetSuspendIntrinsic(InvocationExpressionSyntax inv, out string kind)
    {
        kind = "";
        if (_model.GetSymbolInfo(inv).Symbol is not IMethodSymbol m) return false;
        return _options.TypeMap.SuspendIntrinsics.TryGetValue($"{m.ContainingType.ToDisplayString()}.{m.Name}", out kind!);
    }

    // Lowers `await Delay/Sleep/Yield(arg)` to a leaf suspend: persist the resume
    // state, register the direct resume, and return the wait result the scheduler
    // understands. The argument (the delay/sleep amount) is evaluated once.
    private void EmitIntrinsicSuspend(InvocationExpressionSyntax inv, string kind)
    {
        int after = NewState();
        if (_planning) { RecordRefs(inv, _curState); SwitchTo(after); return; }

        EmitLineDirective(inv);
        RecordEdge(after);
        Emit($"f.__async.cont = {ContRef(after)}; f.__suspended = true;");
        Close($"return _drSuspend(&f.__async, _ASYNC_RES({IntrinsicArg(inv, kind)}, AsyncResult::{kind}));");
        SwitchTo(after);
    }

    // The single argument of a suspend intrinsic, raw-encoded for a Timeout kind
    // (the frameless entry paths must apply the same encoding as the framed one).
    private string IntrinsicArg(InvocationExpressionSyntax inv, string kind)
    {
        var arg = inv.ArgumentList.Arguments.Count > 0
            ? TranslateExpression(inv.ArgumentList.Arguments[0].Expression)
            : "0";
        return kind.EndsWith("Timeout") ? $"::Timeout::__raw_value({arg})" : arg;
    }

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
        // pass 2a renders raw names (the liveness scrape reads them); pass 2b
        // renders the colored slot - the same discipline as framed locals
        return _tempSlot.TryGetValue(name, out var slot) ? $"f.{slot}" : $"f.{name}";
    }

    private static bool ExprContainsAwait(ExpressionSyntax e)
        => e is AwaitExpressionSyntax
        || e.DescendantNodes(DescendInto).OfType<AwaitExpressionSyntax>().Any();

    // Emit that is a no-op during the planning pass (Decompose runs in both).
    private void EmitLive(string line) { if (!_planning) Emit(line); }

    // Emit `tmp = cpp;` for a synthesized frame temp, recording the temp write and the
    // reads carried by the value assigned into it (consumed in this state).
    private void AssignLive(string tmp, string cpp, IReadOnlyList<string> reads)
    {
        if (_planning) return;
        RecordReads(reads);
        RecordFWrite(tmp);
        Emit($"{tmp} = {cpp};");
    }

    // A decomposed rvalue: the C++ text plus the frame-temp slots it reads. A pure
    // leaf's framed reads are recorded in place by TranslateExpression; only temps -
    // values that flow across states as text - are carried here, so the instruction
    // that finally consumes the value records them as reads in the state that emits it.
    // This is what makes liveness correct by construction: a use is attributed where the
    // consuming instruction is built, never deferred through a mutable side channel.
    private readonly record struct Val(string Cpp, IReadOnlyList<string> Reads)
    {
        public static readonly Val Empty = new("", Array.Empty<string>());
        public static Val Leaf(string cpp) => new(cpp, Array.Empty<string>());
    }

    // A frame temp/slot value (`f.<slot>`): the slot is the single read it carries.
    private static Val Temp(string fExpr)
        => fExpr.StartsWith("f.") ? new Val(fExpr, new[] { fExpr[2..] }) : Val.Leaf(fExpr);

    private static IReadOnlyList<string> Union(IReadOnlyList<string> a, IReadOnlyList<string> b)
        => a.Count == 0 ? b : b.Count == 0 ? a : a.Concat(b).ToArray();

    // Records a value's carried temp reads in the current state - the one whose emitted
    // instruction consumes the value.
    private void RecordReads(IReadOnlyList<string> reads)
    {
        if (_recording) foreach (var r in reads) RecordRef(r, write: false);
    }

    // Top-level decomposition of a statement/condition expression.
    private Val DecomposeTop(ExpressionSyntax e) => Decompose(e, awaitsFollow: false);

    // Records the read of a framed target from its rendered `f.<slot>` form (a temp
    // branched on or embedded directly, not rendered through TranslateIdentifier).
    private void RecordFRead(string fExpr)
    {
        if (_recording && fExpr.StartsWith("f.")) RecordRef(fExpr[2..], write: false);
    }

    // `f.<identifier>` with nothing after the slot name - the whole frame slot is the
    // assignment target (a kill on `=`). `f.buf.x` / `arr[f.i]` are not whole slots.
    private static bool IsWholeSlot(string t)
    {
        if (!t.StartsWith("f.") || t.Length == 2) return false;
        for (int i = 2; i < t.Length; i++)
            if (!char.IsLetterOrDigit(t[i]) && t[i] != '_') return false;
        return true;
    }

    // The frame slots read within a lvalue expression (an indexer's index, a member
    // access's receiver) - the reads a complex store target must keep live across the
    // await, recorded at each emit state.
    private List<string> FramedReadsIn(ExpressionSyntax e)
    {
        var slots = new List<string>();
        foreach (var id in e.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
            if (_model.GetSymbolInfo(id).Symbol is { } s && _frameLocals.Contains(s))
                slots.Add(Slot(s));
        return slots;
    }

    //! Lowers an expression that may contain awaits; returns a C++ rvalue (temps +
    //! rendered pure leaves). `awaitsFollow`: a later await exists in the enclosing
    //! decomposition, so an await-free operand must be hoisted to preserve its
    //! pre-suspension value and C#'s left-to-right side-effect order.
    private Val Decompose(ExpressionSyntax e, bool awaitsFollow)
    {
        if (!ExprContainsAwait(e))
        {
            // A pure subexpression lowers through the one TAC splitter: state-local
            // temps when its value is consumed in this state, or - when a later await
            // means the value must survive a suspension - a computation in local temps
            // capped by a store into the frame temp. (The temp lines carry no refs, so
            // the framed reads group onto the consuming/storing line exactly as folded.)
            if (_planning) { RecordRefs(e, _curState); if (!awaitsFollow) return Val.Empty; }
            if (!awaitsFollow) return _planning ? Val.Empty : Val.Leaf(SplitOperand(e));
            var t0 = NewExprTemp(e);
            if (!_planning) AssignLive(t0, SplitExpr(e), Array.Empty<string>());
            return Temp(t0);
        }

        switch (e)
        {
            case ParenthesizedExpressionSyntax par:
                return Decompose(par.Expression, awaitsFollow);

            case AwaitExpressionSyntax { Expression: InvocationExpressionSyntax inv }:
            {
                // The final await of its consumption chain (nothing suspends between
                // its resolution and its use) with a transpiled callee: the consumer
                // reads the result straight from our waitResult - no frame temp. (The
                // "right operand" rule: only values live ACROSS a suspension earn a
                // slot.) The resume path already has the child's result in waitResult;
                // the inline (synchronous-completion) path holds it in __r, so
                // _discardToWaitResult makes that path copy __r into waitResult too -
                // without it, a synchronously-completing child leaves waitResult stale.
                // asyncOnce callees keep a temp - their inline-match waitResult value
                // is a truthy frame pointer, not the exact result.
                if (!awaitsFollow && !TryGetSuspendIntrinsic(inv, out _)
                    && IsTranspiledCallee(inv))
                {
                    _discardToWaitResult = true;
                    EmitAwaitInvocation(inv, AwaitKind.Discard, lhs: null, declLocal: null);
                    _discardToWaitResult = false;
                    var t = _model.GetTypeInfo(e).Type;
                    var cast = t is { SpecialType: SpecialType.System_Boolean } ? "(bool)"
                        : t != null ? $"({_typeMapper.MapType(t)})" : "(intptr_t)";
                    return Val.Leaf($"{cast}f.__async.waitResult.u.value");
                }
                var tmp = NewExprTemp(e);
                EmitAwaitInvocation(inv, AwaitKind.Assign, lhs: null, declLocal: null, storeRaw: tmp);
                return Temp(tmp);
            }

            case PrefixUnaryExpressionSyntax pre:
            {
                var o = Decompose(pre.Operand, awaitsFollow);
                return new Val($"{pre.OperatorToken.Text}({o.Cpp})", o.Reads);
            }

            case CastExpressionSyntax cast:
            {
                var o = Decompose(cast.Expression, awaitsFollow);
                return new Val($"({MapType(cast.Type)})({o.Cpp})", o.Reads);
            }

            case BinaryExpressionSyntax bin when bin.IsKind(SyntaxKind.LogicalAndExpression)
                                              || bin.IsKind(SyntaxKind.LogicalOrExpression):
            {
                bool isAnd = bin.IsKind(SyntaxKind.LogicalAndExpression);
                var tmp = NewExprTemp(bin);
                int rightState = NewState(), done = NewState();
                var l = Decompose(bin.Left, awaitsFollow: false);
                AssignLive(tmp, $"({l.Cpp})", l.Reads);   // the left result is consumed here
                // && evaluates the right side only when the left is true; || only when false
                RecordEdge(rightState); RecordEdge(done);
                RecordFRead(tmp);   // the short-circuit branches on the left result
                if (!_planning)
                    Close(isAnd ? CondTrans(tmp, rightState, done) : CondTrans(tmp, done, rightState));
                SwitchTo(rightState);
                var r = Decompose(bin.Right, awaitsFollow: false);
                AssignLive(tmp, $"({r.Cpp})", r.Reads);
                RecordEdge(done);
                if (!_planning) Goto(done);
                SwitchTo(done);
                return Temp(tmp);
            }

            case ConditionalExpressionSyntax cond:
            {
                var tmp = NewExprTemp(cond);
                int whenTrue = NewState(), whenFalse = NewState(), done = NewState();
                var c = Decompose(cond.Condition, awaitsFollow: false);
                RecordReads(c.Reads);   // the condition is consumed by the branch here
                RecordEdge(whenTrue); RecordEdge(whenFalse);
                if (!_planning)
                    Close(CondTrans($"({c.Cpp})", whenTrue, whenFalse));
                SwitchTo(whenTrue);
                var tv = Decompose(cond.WhenTrue, awaitsFollow: false);
                AssignLive(tmp, $"({tv.Cpp})", tv.Reads);
                RecordEdge(done);
                if (!_planning) Goto(done);
                SwitchTo(whenFalse);
                var fv = Decompose(cond.WhenFalse, awaitsFollow: false);
                AssignLive(tmp, $"({fv.Cpp})", fv.Reads);
                RecordEdge(done);
                if (!_planning) Goto(done);
                SwitchTo(done);
                return Temp(tmp);
            }

            case BinaryExpressionSyntax bin:
            {
                var l = Decompose(bin.Left, awaitsFollow: ExprContainsAwait(bin.Right) || awaitsFollow);
                var r = Decompose(bin.Right, awaitsFollow);
                return new Val($"{l.Cpp} {bin.OperatorToken.Text} {r.Cpp}", Union(l.Reads, r.Reads));
            }

            case InvocationExpressionSyntax call:
            {
                // a sync call with awaits among its arguments: hoist each argument
                if (ExprContainsAwait(call.Expression))
                    throw new TranspileException(
                        $"await in the callee of a call is not supported by the expression decomposition at {e.GetLocation().GetLineSpan()}");
                var parts = new List<Val>();
                var args = call.ArgumentList.Arguments;
                for (int i = 0; i < args.Count; i++)
                {
                    bool later = awaitsFollow || args.Skip(i + 1).Any(a => ExprContainsAwait(a.Expression));
                    parts.Add(Decompose(args[i].Expression, later));
                }
                // The callee renders in the final state (after all argument awaits),
                // so a receiver local/parameter must be recorded there or it escapes
                // framing and goes out of scope.
                if (_planning) { RecordRefs(call.Expression, _curState); return Val.Empty; }
                IReadOnlyList<string> reads = Array.Empty<string>();
                foreach (var p in parts) reads = Union(reads, p.Reads);
                return new Val($"{TranslateExpression(call.Expression)}({string.Join(", ", parts.Select(p => p.Cpp))})", reads);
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
                    if (_planning) { RecordRefs(asg.Left, _curState); return true; }
                    // A simple `=` to a framed identifier is a definite write (kill).
                    if (_model.GetSymbolInfo(asg.Left).Symbol is { } ls && _frameLocals.Contains(ls))
                        _suppressRead = ls;
                    var lhs = TranslateExpression(asg.Left);
                    _suppressRead = null;
                    RecordReads(v.Reads);
                    Emit($"{lhs} = {v.Cpp};");
                }
                return true;

            case ExpressionStatementSyntax es:
            {
                var v = DecomposeTop(es.Expression);
                RecordReads(v.Reads);
                EmitLive($"{v.Cpp};");
                return true;
            }

            case LocalDeclarationStatementSyntax { Declaration.Variables: [{ Initializer: { } init } vd] } ld:
            {
                RejectUsingDeclaration(ld);
                var v = DecomposeTop(init.Value);
                var sym = _model.GetDeclaredSymbol(vd);
                if (_planning) { if (sym != null) Add(sym, _curState); return true; }
                RecordReads(v.Reads);
                bool framed = sym != null && _frameLocals.Contains(sym);
                if (framed) { RecordFWrite($"f.{Slot(sym!)}"); Emit($"f.{Slot(sym!)} = {v.Cpp};"); }
                else Emit($"{(ld.Declaration.Type.IsVar ? "auto" : MapType(ld.Declaration.Type))} {vd.Identifier.Text} = {v.Cpp};");
                return true;
            }

            case ReturnStatementSyntax { Expression: { } re }:
            {
                var v = DecomposeTop(re);
                RecordReads(v.Reads);
                if (!_planning) Close($"return _drComplete(&f.__async, f.__caller, f.__suspended, (intptr_t)({v.Cpp}));");
                _closed = true;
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
        RecordEdge(trueState); RecordEdge(falseState);
        if (ExprContainsAwait(cond))
        {
            var c = DecomposeTop(cond);
            RecordReads(c.Reads);
            if (!_planning) Close(CondTrans($"({c.Cpp})", trueState, falseState));
        }
        else if (_planning) RecordRefs(cond, _curState);
        else Close(CondTrans(TranslateExpression(cond), trueState, falseState));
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
            GenerateBlock(ctor.Body);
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
            GenerateBlock(op.Body);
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

            if (accessor.IsKind(SyntaxKind.GetAccessorDeclaration))
            {
                ResetLineDirective();
                EmitLineDirective(accessor);
                WriteLine($"{type} {className}::{prop.Identifier.Text}(){constKw}");
                WriteLine("{");
                _indent++;
                GenerateBlock(accessor.Body);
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
                GenerateBlock(accessor.Body);
                _indent--;
                WriteLine("}");
                _sb.AppendLine();
            }
        }
    }

    // Packs a return value. When the type is exactly two word-sized fields, the
    // words are composed directly via pack_from_words - the union-based pack()
    // forces a stack spill + reload that this avoids (see docs/pilot/ringbuffer).
    private string PackedReturn(ExpressionSyntax expr)
    {
        // Instance fields including inherited ones (base first - declaration order
        // is layout order, e.g. Buffer : Span returns Span's words).
        var fields = AllInstanceFields(_packedReturnSymbol);
        bool decomposable = _packedReturnWords == 2 && fields is { Count: 2 } && fields.All(IsWordField);

        if (!decomposable)
            return $"return pack<{_packedReturnType}>({TranslateExpression(expr)});";

        if (expr is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.DefaultLiteralExpression)
            || expr is DefaultExpressionSyntax)
            return $"return pack_from_words<{_packedReturnType}>(0, 0);";

        return $"{{ auto&& __v = {TranslateExpression(expr)}; "
             + $"return pack_from_words<{_packedReturnType}>((uintptr_t)__v.{fields![0].Name}, (uintptr_t)__v.{fields![1].Name}); }}";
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

    // TAC stepping temps are plain locals; in an async body they land in the
    // current state's sink. An await-free statement renders entirely within one state,
    // so a temp can never cross a suspension point (await-bearing statements go through
    // the decomposition and never reach SplitExpr). The temp line carries no refs and -
    // like a #line directive - does not drain the pending ones: the statement's framed
    // refs land grouped on its final line exactly as in folded mode, so the liveness
    // input and therefore the frame-slot coloring are identical with and without
    // 
    protected override void WriteRaw(string line)
    {
        if (_stateSink != null) _stateSink.Add(new Instr(line, Array.Empty<FrameRef>()));
        else base.WriteRaw(line);
    }

    // Inside an async body, references to framed locals go through the frame. Each
    // such reference is recorded (during the analysis pass) as a read - or, when this
    // is the target of a simple assignment, the write we record explicitly instead.
    protected override string TranslateIdentifier(IdentifierNameSyntax id)
    {
        if (_inAsync && _frameLocals.Count > 0)
        {
            var symbol = _model.GetSymbolInfo(id).Symbol;
            if (symbol != null && _frameLocals.Contains(symbol))
            {
                var slot = Slot(symbol);
                // The assignment target renders first; consume the one-shot suppress
                // so a same-symbol read on the RHS still records as a read.
                if (SymbolEqualityComparer.Default.Equals(symbol, _suppressRead))
                {
                    _suppressRead = null;
                    RecordRef(slot, write: true);
                }
                else
                    RecordRef(slot, write: false);
                return $"f.{slot}";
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
            WriteLine("return _drComplete(&f.__async, f.__caller, f.__suspended, 0);");
            return;
        }
        int n0 = _tempN;
        var v = SplitExpr(ret.Expression);   // may emit stepping temps into this state
        if (_tempN != n0) EmitLineDirective(ret, force: true);
        WriteLine($"return _drComplete(&f.__async, f.__caller, f.__suspended, (intptr_t)({v}));");
    }

    // break/continue that bind to a *state-lowered* loop must jump between
    // states - a plain break/continue would bind to the emitted state-machine
    // switch (continue replays the current state forever). A loop without
    // awaits is emitted as real C++, where the plain forms are correct.
    protected override void GenerateBreak(BreakStatementSyntax stmt)
    {
        if (_inAsync && !_planning && BindsToLoweredLoop(stmt) && _loops.Count > 0)
        { RecordEdge(_loops.Peek().brk); WriteLine($"{{ {Trans(_loops.Peek().brk)} }}"); }
        else
            base.GenerateBreak(stmt);
    }

    protected override void GenerateContinue(ContinueStatementSyntax stmt)
    {
        if (_inAsync && !_planning && BindsToLoweredLoop(stmt) && _loops.Count > 0)
        { RecordEdge(_loops.Peek().cont); WriteLine($"{{ {Trans(_loops.Peek().cont)} }}"); }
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
        if (!_inAsync) { base.GenerateThrow(t); return; }
        var parts = ExceptionParts(t)
            ?? throw new TranspileException(
                $"Only `throw new <[Exception] type>(value)` is supported, at {t.GetLocation().GetLineSpan()}");
        var type = parts.Type;
        var value = parts.Value != null ? $"(intptr_t)({TranslateExpression(parts.Value)})" : "0";
        if (_framelessAsync || _forwardAsync)
            WriteLine($"return _ASYNC_RES({value}, (AsyncResult)::kernel::ExceptionType({type}));");
        else
            WriteLine($"return _drThrow(&f.__async, f.__caller, f.__suspended, {value}, ::kernel::ExceptionType({type}));");
    }

    // Framed locals live in the frame; only their initialization is emitted.
    protected override void GenerateLocalDeclaration(LocalDeclarationStatementSyntax local)
    {
        if (!_inAsync) { base.GenerateLocalDeclaration(local); return; }
        foreach (var v in local.Declaration.Variables)
        {
            var declared = _model.GetDeclaredSymbol(v);
            if (declared != null && _frameLocals.Contains(declared))
            {
                if (v.Initializer != null)
                {
                    var init = TranslateExpression(v.Initializer.Value);
                    RecordFWrite($"f.{Slot(declared)}");
                    WriteLine($"f.{Slot(declared)} = {init};");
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
                {
                    if (v.Initializer != null) RecordFWrite($"f.{Slot(sym)}");
                    return $"f.{Slot(sym)}{init}";
                }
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
