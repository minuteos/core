using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static MinuteOS.Transpiler.TacParts;

namespace MinuteOS.Transpiler;

/// <summary>
/// The per-body MIDDLE END: lowers a member's body into its analyzed BodyIr
/// (docs/tac-ir.md; docs/transpiler-architecture.md "Compiler phases").
/// Deliberately target-free - it reads the semantic model, the dialect ABI
/// facts (AsyncClassifier / MemberMarkers) and the whole-program can-throw
/// closure, and records typed payloads. It has no type mapper and no
/// renderer, and never spells a character of C++; the driver runs one per
/// file, over every out-of-line body, before any back end emits.
/// </summary>
sealed class BodyIrBuilder
{
    private readonly SemanticModel _model;
    private readonly TranspilerOptions _options;
    private readonly ThrowAnalyzer? _throwAnalysis;

    public BodyIrBuilder(SemanticModel model, TranspilerOptions options, ThrowAnalyzer? throwAnalysis, MiddleEnd middleEnd)
    {
        _model = model;
        _options = options;
        _throwAnalysis = throwAnalysis;
        _middleEnd = middleEnd;
    }

    // The program-wide middle end, for cross-body questions at await sites (a
    // transpiled callee's realization comes from its built IR, on demand).
    private readonly MiddleEnd _middleEnd;

    // The walk state, under the names the lowering has always used.
    private BodyIr _ir = new();
    private List<Instr>? _stateSink;        // the current state's instruction list
    private int _curState;
    private bool _closed;                   // current state ended in a return/transition
    private bool _syncBody;                 // synchronous body: terminators are plain returns
    private bool _worker;                   // [Worker]: awaits are inline yields, never flow breaks
    private bool _forwardAsync;             // bare Task-returning: returns are forward closes
    private bool _packed;                   // [Packed] sync body: returns close as DrPacked
    private bool _jumpScope;                // body carries plain gotos/labels (lowering discipline)
    private int _condDepth;                 // always 0 at build: renders (and their conditional
                                            // nesting) happen at print, never here
    private readonly Stack<(int brk, int cont)> _loops = new();
    private readonly Stack<(int brk, int cont)> _blockLoops = new();
    private readonly Stack<(int After, Dictionary<string, int> Cases)> _blockSwitches = new();
    private Dictionary<ISymbol, string> _frameSlot = new(SymbolEqualityComparer.Default);
    private HashSet<ISymbol> _frameLocals = new(SymbolEqualityComparer.Default);
    private readonly List<(string Name, ITypeSymbol? Type)> _exprTempDecls = new();
    private int _exprTempN;
    private ExpressionSyntax? _exprBodyReturn;
    private readonly StatementSyntax _exprBodyMarker = SyntaxFactory.EmptyStatement();

    // The raw (pre-coloring) slot name of a local/parameter.
    private string Slot(ISymbol sym) => _frameSlot.TryGetValue(sym, out var n) ? n : sym.Name;

    /// <summary>Builds one member's body into its analyzed IR; null when the
    /// member has no statement body to lower.</summary>
    public BuiltBody? Build(SyntaxNode member)
    {
        switch (member)
        {
            case MethodDeclarationSyntax m:
                return BuildMethod(m);
            case ConstructorDeclarationSyntax c when c.Body != null:
                return BuildSync(c, c.Body, null, packed: false);
            case AccessorDeclarationSyntax a when a.Body != null:
                return BuildSync(a, a.Body, null, packed: false);
            default:
                return null;
        }
    }

    private BuiltBody? BuildMethod(MethodDeclarationSyntax method)
    {
        if (AsyncClassifier.IsAsync(method, _model))
        {
            RequireWord(TaskResult(_model.GetDeclaredSymbol(method)!.ReturnType), method.ReturnType);
            return MemberMarkers.IsWorker(method, _model) ? BuildWorker(method) : BuildAsync(method);
        }
        // the header prints a one-line body from its built IR when the expression needs statements
        if (method.Body == null)
            return method.ExpressionBody is { } arrow ? BuildSync(method, null, arrow.Expression, packed: false) : null;
        // an [ExternC] body is an ordinary sync body (the header gate already
        // rejected async/generic/[Inline] combinations)
        if (MemberMarkers.IsExternC(method, _model))
            return BuildSync(method, method.Body, null, packed: false);
        // the packed-return facts are a walk input (the packed return closes);
        // unsupported widths fail loud here, before anything emits
        int? packedWords = MemberMarkers.ValidatedPackedWords(method, _model);
        return BuildSync(method, method.Body, null, packed: packedWords is int);
    }

    private BuiltBody BuildSync(SyntaxNode key, BlockSyntax? body, ExpressionSyntax? exprBody, bool packed)
    {
        _syncBody = true;
        _packed = packed;
        BuildStates(key, body, exprBody);
        _ir.DeriveCfg();
        return Finish(key, shape: null);
    }

    private BuiltBody BuildWorker(MethodDeclarationSyntax method)
    {
        _worker = true;
        BuildStates(method, method.Body, method.ExpressionBody?.Expression);
        _ir.DeriveCfg();
        return Finish(method, shape: null);
    }

    // The ONE walk of a non-worker async body - no realization committed;
    // awaits are flow breaks (state cuts) - then the IR analyses.
    private BuiltBody BuildAsync(MethodDeclarationSyntax method)
    {
        // A bare Task-returning method contains no awaits (C# ties await to the
        // async modifier); its `return <task>` statements lower as forward
        // closes - and fail loud on a native child, which no forward can reach
        // (v2 has no native async ABI).
        _forwardAsync = !method.Modifiers.Any(mod => mod.IsKind(SyntaxKind.AsyncKeyword));
        if (!_forwardAsync) RejectConvertedResult(method);
        PopulateRawSlots(method);
        BuildStates(method, method.Body, method.ExpressionBody?.Expression);
        _ir.DeriveCfg();

        // The realization falls out of the built IR's continuation structure;
        // the framing decision follows it (a frameless body frames nothing).
        var shape = _ir.DeriveRealization(_forwardAsync);
        if (shape == AsyncShape.Framed)
        {
            _frameLocals = _ir.ComputeFrameLocals();
            // A frame slot is plain storage - it cannot hold a re-seatable C++
            // reference, so a by-ref local that crosses a suspension would
            // silently demote to a value copy (writes through it after the
            // resume mutate the copy, not the referent). Roslyn accepts the
            // shape since C# 13 ref-in-async, so the lowering rejects it here;
            // a ref local confined to one state keeps reference semantics.
            foreach (var sym in _frameLocals)
            {
                if (sym is ILocalSymbol { Type: var type } && sym.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: var made })
                    RequireNotStacked(sym.Name, made, type);
                if (sym is ILocalSymbol { IsRef: true } rl)
                    throw new TranspileException(
                        $"by-ref local `{rl.Name}` at "
                        + $"{rl.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax().GetLocation().GetLineSpan()} "
                        + "crosses a suspension - a frame slot stores a value, not a reference, so writes through "
                        + "it after the resume would be lost; keep the ref within one segment or use the referent "
                        + "directly (docs/tac-ir.md)");
            }
        }
        return Finish(method, shape);
    }

    // What an async method hands back rides one register of the 32-bit target: wider, it would lose bits unseen.
    private static void RequireWord(ITypeSymbol? type, SyntaxNode at)
    {
        if (type == null) return;
        var scalar = type is INamedTypeSymbol { EnumUnderlyingType: { } underlying } ? underlying : type;
        // what the type mapper makes a pointer: an annotated class, or an annotated class-constrained type parameter
        bool pointer = type is INamedTypeSymbol or ITypeParameterSymbol && ObjectModel.IsPointer(type) && type.SpecialType == SpecialType.None;
        if (pointer || scalar.SpecialType is SpecialType.System_Object or SpecialType.System_Boolean or SpecialType.System_Char
                or SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16
                or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_IntPtr or SpecialType.System_UIntPtr)
            return;
        throw new TranspileException(
            $"`{at}` at {at.GetLocation().GetLineSpan()} hands a `{type}` through the async result word, which holds a pointer "
            + "(`T?`), or a bool, char, enum or integer of at most 32 bits - hand it back in an object the caller passes "
            + "(docs/design.md)");
    }

    private static ITypeSymbol? TaskResult(ITypeSymbol? task) => task is INamedTypeSymbol { TypeArguments: [var result] } ? result : null;

    // The result word carries a pointer as it is: a conversion that moves it (a derived class to its base) would be lost.
    private void RejectConvertedResult(MethodDeclarationSyntax method)
    {
        var returned = method.DescendantNodes(DescendInto).OfType<ReturnStatementSyntax>().Select(r => r.Expression)
            .Append(method.ExpressionBody?.Expression);
        foreach (var value in returned)
            if (value != null && _model.GetTypeInfo(value) is { Type: { IsReferenceType: true } from, ConvertedType: { } to }
                && !SymbolEqualityComparer.Default.Equals(from, to))
                throw new TranspileException(
                    $"`{value}` at {value.GetLocation().GetLineSpan()} is returned as a `{to}` through the result word, "
                    + "which cannot convert a pointer - convert it in a local of that type first");
    }

    private BuiltBody Finish(SyntaxNode key, AsyncShape? shape)
    {
        var built = new BuiltBody(_ir, shape, _frameLocals,
            new Dictionary<ISymbol, string>(_frameSlot, SymbolEqualityComparer.Default),
            _exprTempDecls.ToList(), _jumpScope,
            // A statement that awaits holds what it read (a spilled operand, the callee's argument) under no name.
            _ownedBackings.Select(b => (b.Pointers.Any(p => _frameLocals.Contains(p) || _awaitNames.Contains(p)),
                b.Name, b.Type)).ToList(),
            _ownedReceipts.ToList(),
            new Dictionary<SyntaxNode, (string, ITypeSymbol)>(_birthSites));
        if (Environment.GetEnvironmentVariable("DUMP_IR") != null)
            TacDump.Dump(_model.GetDeclaredSymbol(key)?.ToDisplayString() ?? key.ToString(),
                _ir, shape, _frameLocals, Console.Error);
        _syncBody = false; _worker = false; _forwardAsync = false; _packed = false;
        _frameSlot = new(SymbolEqualityComparer.Default);
        _frameLocals = new(SymbolEqualityComparer.Default);
        _ownedBackings.Clear();
        _awaitNames.Clear();
        _ownedReceipts.Clear();
        _birthSites.Clear();
        return built;
    }

    // Marks the start of a body: a body carrying plain jumps is a jump scope
    // (the lowering keeps declarations foldable there - docs/tac-ir.md).
    private void ResetBody(SyntaxNode? body)
    {
        _jumpScope = body != null && Jumps(body);
        if (!_jumpScope || ContainsSuspension(body!, _model)) return;
        foreach (var jump in body!.DescendantNodes().OfType<GotoStatementSyntax>())
            if (jump.Expression is { } to && _model.GetSymbolInfo(to).Symbol is ILabelSymbol { DeclaringSyntaxReferences: [var at] } && at.GetSyntax() is StatementSyntax label
                && Given(Marked(label).Parent!.ChildNodes()).FirstOrDefault(v => v.SpanStart > jump.SpanStart && v.SpanStart < label.SpanStart) is { } passed)
                throw new TranspileException(
                    $"`{jump}` at {jump.GetLocation().GetLineSpan()} jumps past `{passed}`, which gives a local its value, and C++ does not: "
                    + "declare the local ahead of the jump (docs/dialect.md)");
    }

    private static bool Jumps(SyntaxNode scope)
        => scope.DescendantNodes().Any(n => n.IsKind(SyntaxKind.GotoStatement) || n is LabeledStatementSyntax);

    private static StatementSyntax Marked(StatementSyntax s) => s.Parent is LabeledStatementSyntax mark ? Marked(mark) : s;

    private static IEnumerable<VariableDeclaratorSyntax> Locals(IEnumerable<SyntaxNode> statements)
        => statements.Select(s => { while (s is LabeledStatementSyntax marked) s = marked.Statement; return s; }).OfType<LocalDeclarationStatementSyntax>()
            .SelectMany(d => d.Declaration.Variables);

    // The locals C++ does not jump past: what is declared as a `stackalloc` array has no value.
    private IEnumerable<VariableDeclaratorSyntax> Given(IEnumerable<SyntaxNode> statements)
        => Locals(statements).Where(v => v.Initializer is { Value: not StackAllocArrayCreationExpressionSyntax } || StandsBeside(v));

    // An await-free loop/goto lowered inside the current state: its backedge
    // re-executes earlier instructions, so ordered def/use reasoning is
    // unsound there.
    private void NoteBackedge()
    {
        if (_stateSink != null) _ir.Backedges.Add(_curState);
    }

    private static bool ContainsInvocation(ExpressionSyntax e)
        => e.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any();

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
        foreach (var p in MemberMarkers.Parameters(method))
            if (_model.GetDeclaredSymbol(p) is IParameterSymbol ps) Assign(ps);
        if (method.Body != null)
            foreach (var d in method.Body.DescendantNodes().OfType<VariableDeclaratorSyntax>())
                if (_model.GetDeclaredSymbol(d) is ILocalSymbol l) Assign(l);
    }
    private void BuildStates(SyntaxNode key, BlockSyntax? body, ExpressionSyntax? exprBody)
    {
        _ir = new BodyIr();
        _blockLoops.Clear();
        _blockSwitches.Clear();
        ResetBody(body);
        _condDepth = 0;
        _loops.Clear();
        _exprTempDecls.Clear();
        _exprTempN = 0;
        _ownedConsumers.Clear();
        _ownedReceipts.Clear();
        _ownedTransfers.Clear();
        _handbacks.Clear();
        _retN = 0;
        SwitchTo(NewState());   // state 0
        if (body != null)
            TrackOwnedParams(key, body);

        // Used parameters are snapshotted into the frame by the entry, not here, so
        // the body needs no parameter handling - references to framed parameters go
        // through the frame like any other framed symbol.

        if (body != null)
            EmitStmts(body.Statements);
        else if (_worker && exprBody != null)
        {
            // a worker's expression body packs the value like a worker return
            // (its await stays inline); built from the in-tree expression - a
            // synthesized ReturnStatement would reparent it out of the tree
            RecordRefs(exprBody, _curState);
            CloseTerm(new DrComplete(P(new ResultCastPart(P(new ExprPart(exprBody, PartMode.Plain))))));
        }
        else if (exprBody != null)
            EmitStatement(SyntaxFactoryReturn(exprBody));

        // The fall-off is an exit, so owed Tier-1 releases land before it - in
        // a sync body before falling off the end (no trailing return, the base
        // emitter's shape), in an async one before the completing terminator.
        if (!_closed)
            EmitOwnedReleases(src: null);
        // Every async lowering must complete.
        if (!_closed && !_syncBody)
            CloseTerm(new DrComplete(P(new ResPart(ResVal.Zero))));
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
        _ir.States.Add(new List<Instr>());
        _ir.Group.Add(_ir.States.Count - 1);
        return _ir.States.Count - 1;
    }
    // A sub-state block (docs/tac-ir.md M3): a state in the CFG - the analyses
    // see it as any other node - but printed inline in its group root's state
    // function, so it costs no transition. Group membership is transitive: a
    // block opened while lowering inside a block joins the same function.
    private int NewBlock()
    {
        int s = NewState();
        _ir.Group[s] = _ir.Group[_curState];
        return s;
    }
    private void SwitchTo(int state)
    {
        _curState = state;
        _stateSink = _ir.States[state];
        _closed = false;
    }
    // The build-time identity of a case label / goto-case target: the label's
    // semantic constant, never its rendered C++ - matching is a middle-end
    // fact, the spelling a print one. C# requires non-pattern case labels to
    // be constants, so an unresolved constant is a compiler-bug guard.
    internal const string DefaultCaseKey = "default";
    internal static string CaseKey(ExpressionSyntax e, SemanticModel model)
    {
        var c = model.GetConstantValue(e);
        if (!c.HasValue)
            throw new TranspileException($"could not resolve the case constant at {e.GetLocation().GetLineSpan()}");
        // a jump may spell the constant in another type than the label's: both are the switch's
        return c.Value is char unit ? $"{(int)unit}" : $"{c.Value}";
    }
    // Defers an await-free statement as an instruction the backend renders after
    // analysis. Its analysis-relevant facts are captured now, from the syntax: the
    // framed refs (WalkRefs), the transition edges of break/continue statements that
    // bind to a lowered loop, and the backedge flag when it contains an intra-state
    // loop or jump (mirroring the base generator's NoteBackedge sites).
    private void DeferStatement(StatementSyntax stmt)
    {
        // A deferred statement renders through the fold, so a return inside it
        // would bypass the placed Tier-1 releases - fail loud, never leak
        // (docs/memory.md slice 1b).
        if (_ownedConsumers.Count > 0
            && stmt.DescendantNodes().OfType<ReturnStatementSyntax>().Any(r => ExitsMethod(r, stmt)))
            throw new TranspileException(
                $"a return inside `{stmt.Kind()}` at {stmt.GetLocation().GetLineSpan()} would bypass the placed "
                + "release of an owned local - not yet supported (docs/memory.md)");
        var edges = new HashSet<int>();
        foreach (var j in stmt.DescendantNodesAndSelf().OfType<StatementSyntax>())
        {
            if (_loops.Count == 0) break;
            if (j is BreakStatementSyntax && BindsToLoweredLoop(j, _model)) edges.Add(_loops.Peek().brk);
            else if (j is ContinueStatementSyntax && BindsToLoweredLoop(j, _model)) edges.Add(_loops.Peek().cont);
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
                    var key = g.Expression != null ? CaseKey(g.Expression, _model) : DefaultCaseKey;
                    if (cases.TryGetValue(key, out var target)) edges.Add(target);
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
        _stateSink!.Add(new Instr(WalkRefs(stmt), stmt, _loops.Count > 0 ? _loops.Peek() : null,
            Edges: edges.Count > 0 ? edges.ToArray() : null));
    }
    // The framed refs a statement will render, derived from its syntax. The write
    // role mirrors the render rules: a framed identifier that is the target of a
    // simple `=`, or a framed declarator with an initializer, is a write; everything
    // else (compound targets, ++/--, ref args) reads. The conditional flag mirrors
    // GenerateEmbeddedStatement: a ref inside the embedded body of an if/loop or a
    // switch section may not execute. What is printed as a value (Valued) renders no name, so no refs.
    private FrameRef[] WalkRefs(SyntaxNode stmt, IReadOnlyCollection<SyntaxNode>? held = null)
    {
        // Unfiltered: framing is decided after the walk, and the coloring filters the
        // refs to the framed names anyway. Ref names are the unique raw slot names.
        bool outerCond = _condDepth > 0;
        var refs = new List<FrameRef>();
        foreach (var node in Printed(stmt, held, n => !Valued(n)))
        {
            if (node is IdentifierNameSyntax id && !Valued(id))
            {
                // a named argument's label binds to the callee's parameter: its name is no slot of this body
                if (id.Parent is NameColonSyntax || _model.GetSymbolInfo(id).Symbol is not { } sym
                    || !Slotted(sym)) continue;
                bool write = id.Parent is AssignmentExpressionSyntax a && a.Left == id
                    && a.OperatorToken.IsKind(SyntaxKind.EqualsToken);
                refs.Add(new FrameRef(Slot(sym), write, outerCond || UnderConditional(id, stmt)));
                // an alias is one more name of the locals it leads into: its slot is no one else's while the alias is in use
                if (sym is ILocalSymbol)
                    foreach (var named in Views.Named(id, _model, _middleEnd.OwnsReturn))
                        refs.Add(new FrameRef(Slot(named), false, outerCond || UnderConditional(id, stmt)));
            }
            else if (node is VariableDeclaratorSyntax { Initializer: not null } d
                && _model.GetDeclaredSymbol(d) is ILocalSymbol ds && Slotted(ds))
                refs.Add(new FrameRef(Slot(ds), true, outerCond || UnderConditional(d, stmt)));
        }
        return refs.ToArray();
    }
    // What a body may keep in its frame: its own parameters and locals. A lambda's are the lambda's: they live in its call.
    private static bool Slotted(ISymbol? sym)
        => sym is ILocalSymbol or IParameterSymbol && sym.ContainingSymbol is not IMethodSymbol { MethodKind: MethodKind.AnonymousFunction };
    // The nodes of `at` that print where it stands: not what was held ahead of an await, which a frame slot stands in for (StoreVal.Reached).
    private static IEnumerable<SyntaxNode> Printed(SyntaxNode at, IReadOnlyCollection<SyntaxNode>? held, Func<SyntaxNode, bool>? into = null)
        => at.DescendantNodesAndSelf(n => held?.Contains(n) != true && into?.Invoke(n) != false).Where(n => held?.Contains(n) != true);
    private bool IsNameofCall(SyntaxNode n)
        => n is InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } } inv
        && _model.GetConstantValue(inv).HasValue;
    // What is printed as a value and so reads no local it names: a `nameof`, a string C# knows whole (CppCodeGenerator.Whole).
    private bool Valued(SyntaxNode n) => IsNameofCall(n) || n is ExpressionSyntax said
        && (_stringIsView ??= new CppTypeMapper(_options.TypeMap).StringIsView(_model.Compilation)) && ObjectModel.WholeString(said, _model);
    private bool? _stringIsView;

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
    // The refs a deferred line carries: its slot parts, plus a syntax walk of
    // each deferred expression part. Typed payload parts contribute the refs
    // of their operands directly - the middle end never needs their spelling.
    private FrameRef[] PartsRefs(IReadOnlyList<object> parts)
    {
        var refs = new List<FrameRef>();
        foreach (var p in parts)
        {
            if (p is SlotPart sp) refs.Add(new FrameRef(sp.Raw, sp.Write, _condDepth > 0));
            // a bare declaration renders no access, so it carries no ref
            else if (p is ExprPart ep) refs.AddRange(WalkRefs(ep.Node));
            else if (p is StmtLine sl) refs.AddRange(PartsRefs(sl.Value));
            else if (p is AssignLine al) { refs.AddRange(PartsRefs(al.Target)); refs.AddRange(PartsRefs(al.Value)); }
            else if (p is DeclInitLine di)
            {
                if (di.Decl.Sym != null) refs.Add(new FrameRef(Slot(di.Decl.Sym), true, _condDepth > 0));
                refs.AddRange(PartsRefs(di.Init));
            }
            else if (p is StackAllocLine sa) refs.AddRange(WalkRefs(sa.Size.Node));
            // a Tier-0 backing's initializer reads its constructor arguments
            // (the backing itself is a dedicated slot, not a colored one)
            else if (p is OwnedBackingLine ob) refs.AddRange(PartsRefs(ob.Init));
            // a placed release reads the owner (the framing/liveness must keep it
            // to the exit); an exception check's embedded releases read under the
            // propagate conditional
            else if (p is OwnedFreeLine fr) refs.Add(new FrameRef(fr.Raw, false, _condDepth > 0));
            else if (p is AwaitCheckPart { Releases: { } rel })
                foreach (var r in rel) refs.Add(new FrameRef(r.Raw, false, true));
            else if (p is OpVal ov) refs.AddRange(PartsRefs(ov.Operands));
            else if (p is StoreVal sv)
            {
                refs.AddRange(WalkRefs(sv.Source.Left, sv.Reached.Select(part => part.At).ToList()));
                foreach (var (_, part) in sv.Reached) refs.AddRange(PartsRefs(P(part)));
                if (sv.Old != null) refs.AddRange(PartsRefs(P(sv.Old)));
                refs.AddRange(PartsRefs(P(sv.Value)));
            }
            // the placement-construct reads its constructor arguments (docs/gc.md)
            else if (p is GcNewPart gn && gn.Creation.ArgumentList is { } gl)
                foreach (var a in gl.Arguments) refs.AddRange(WalkRefs(a.Expression));
            else if (p is CallVal cl)
            {
                refs.AddRange(cl.Receiver != null ? PartsRefs(P(cl.Receiver)) : WalkRefs(cl.Call.Expression));
                refs.AddRange(PartsRefs(cl.Args));
            }
            else if (p is ResultCastPart rc) refs.AddRange(PartsRefs(rc.Inner));
            else if (p is WaitPart { Arg: not null } w) refs.AddRange(WalkRefs(w.Arg));
            else if (p is AwaitCallPart ac) refs.AddRange(WalkRefs(ac.Inv));
        }
        return refs.ToArray();
    }
    private void EmitParts(List<object> parts, int[]? edges = null, SyntaxNode? src = null)
        => _stateSink!.Add(new Instr(PartsRefs(parts), Line: parts.ToArray(), Edges: edges, Src: src));
    private void CloseParts(List<object> parts) { EmitParts(parts); _closed = true; }
    // The operand parts a terminator carries (null for a plain jump).
    internal static List<object>? TermParts(DrTerm term) => term switch
    {
        DrBranch b => b.Cond,
        DrComplete c => c.Value,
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
        _stateSink!.Add(new Instr(parts != null ? PartsRefs(parts) : Array.Empty<FrameRef>(), Term: term, Src: src));
        _closed = true;
    }
    // An unconditional transition to `target`.
    private void Goto(int target) => CloseTerm(new DrJump(target));
    private void EmitStmts(IEnumerable<StatementSyntax> stmts)
    {
        foreach (var s in stmts)
            EmitStatement(s);
    }

    // A nested block is the scope of the owners received in it (docs/byref.md): falling off its end releases them.
    private void EmitScope(BlockSyntax block) => EmitScope(block, block.Statements);

    private void EmitScope(SyntaxNode block, SyntaxList<StatementSyntax> statements)
    {
        EmitStmts(statements);
        // a trailing break/continue released on its own way out and, being deferred, did not close the state
        if (!_closed && statements.LastOrDefault() is not (BreakStatementSyntax or ContinueStatementSyntax))
            EmitOwnedReleases(src: null, within: block);
        _ownedConsumers.RemoveAll(c => DeclaredIn(c.Sym, block));
    }

    private static bool DeclaredIn(ISymbol owner, SyntaxNode scope)
        => owner is ILocalSymbol && owner.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is { } decl
            && scope.Contains(decl);

    private static bool IsLoop(SyntaxNode n)
        => n is ForStatementSyntax or WhileStatementSyntax or DoStatementSyntax or ForEachStatementSyntax;

    // A nested switch's jumps are its own.
    private IEnumerable<string> CaseJumps(SyntaxNode scope, SyntaxNode sw)
        => scope.DescendantNodes().OfType<GotoStatementSyntax>()
            .Where(g => !g.IsKind(SyntaxKind.GotoStatement) && g.FirstAncestorOrSelf<SwitchStatementSyntax>() == sw)
            .Select(g => g.Expression != null ? CaseKey(g.Expression, _model) : DefaultCaseKey);

    private bool ReachesItself(SwitchSectionSyntax section)
    {
        var sw = (SwitchStatementSyntax)section.Parent!;
        var reached = new List<SwitchSectionSyntax> { section };
        for (int i = 0; i < reached.Count; i++)
            foreach (var to in CaseJumps(reached[i], sw))
            {
                var next = sw.Sections.First(s => s.Labels.Any(l => (l is CaseSwitchLabelSyntax c ? CaseKey(c.Value, _model) : DefaultCaseKey) == to));
                if (next == section) return true;
                if (!reached.Contains(next)) reached.Add(next);
            }
        return false;
    }

    private void EmitStatement(StatementSyntax stmt)
    {
        // The synthetic marker for an expression body.
        if (ReferenceEquals(stmt, _exprBodyMarker))
        {
            if (_syncBody) EmitSyncExpressionBody(_exprBodyReturn!);
            else EmitReturnExpr(_exprBodyReturn!);
            return;
        }

        // C# demands the unsafe wrapper only because await cannot share an
        // unsafe context (docs/dialect.md "Async + pointers"); C++ is all
        // unsafe, so it dissolves into the plain block it wraps. C# forbids
        // await inside it, so it always lands on the await-free block path.
        if (stmt is UnsafeStatementSyntax u)
        {
            EmitStatement(u.Block);
            return;
        }

        // No dialect surface exists for catch/finally - kernel exceptions are
        // async results; rendering just the try block would silently drop the
        // handlers.
        if (stmt is TryStatementSyntax)
            throw new TranspileException(
                $"try/catch is not supported at {stmt.GetLocation().GetLineSpan()} - kernel exceptions are async results");

        if (stmt is UsingStatementSyntax)
            throw new TranspileException(
                $"`using` is not supported at {stmt.GetLocation().GetLineSpan()} - the dialect has no dispose semantics");

        // Await-free statements are emitted as ordinary C++ within the current
        // state. A worker runs linearly on its own stack, so its awaits are
        // inline expressions (TranslateAwait), never state cuts - the whole
        // body takes the await-free path.
        if (_worker || !StatementContainsAwait(stmt, _model))
        {
            // Straight-line statements are typed/parts instructions (docs/
            // tac-ir.md M3): a statement-position return closes the state as
            // DrComplete, a throw as DrThrow, an expression statement is a
            // rendered parts line. Control-flow statements stay deferred syntax
            // until statement-level blocks land.
            if (stmt is BreakStatementSyntax or ContinueStatementSyntax)
                EmitOwnedReleases(src: stmt, within: stmt.Ancestors().First(a =>
                    IsLoop(a) || (a is SwitchStatementSyntax && stmt is BreakStatementSyntax)));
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
                    EmitParts(P(new StmtLine(P(new ExprPart(es.Expression, PartMode.Stmt)))), src: es);
                    DropTransferred(es);
                    return;
                case ReturnStatementSyntax r:
                    RecordRefs(r, _curState);
                    if (_syncBody && _packed && r.Expression != null)
                        // a packed impl: the back end spells the pack2/memcpy shape
                        CloseTerm(new DrPacked(r.Expression), src: r);
                    else if (_syncBody && _ownedConsumers.Count > 0)
                        // a return with owed Tier-1 releases: value first, frees,
                        // then the plain close (docs/memory.md slice 1b)
                        EmitSyncReturnWithReleases(r);
                    else if (_syncBody)
                        // a plain return: `return;` or `return <split>;` - the base
                        // emitter's shape, no frame completion (RenderTerm folds it)
                        CloseTerm(r.Expression == null ? new DrComplete(P())
                            : new DrComplete(P(new ExprPart(r.Expression, PartMode.Root))), src: r);
                    else if (_forwardAsync)
                    {
                        // a bare-Task forwarder: validate the ABI class now (fail
                        // loud at the source); the back end spells the forward
                        AsyncClassifier.ClassifyForward(r.Expression!, _model, _options);
                        CloseTerm(new DrForward(r.Expression!), src: r);
                    }
                    else if (_ownedConsumers.Count > 0)
                        // an async return with owed Tier-1 releases: value first,
                        // frees, then the complete (docs/memory.md slice 2)
                        EmitAsyncReturnWithReleases(r);
                    else
                        // the async result value: Result mode resolves at render -
                        // folded for a worker/frameless body (the base emitter's
                        // shape, awaits stay inline), TAC-split for a framed one
                        CloseTerm(r.Expression == null ? new DrComplete(P(new ResPart(ResVal.Zero)))
                            : new DrComplete(P(new ResultCastPart(P(new ExprPart(r.Expression, PartMode.Result))))), src: r);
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

        foreach (var part in stmt.ChildNodes().Where(n => n is not (StatementSyntax or ElseClauseSyntax)
                     && n.DescendantNodesAndSelf().OfType<AwaitExpressionSyntax>().Any()))
            foreach (var id in part.DescendantNodes().OfType<IdentifierNameSyntax>())
                if (_model.GetSymbolInfo(id).Symbol is ILocalSymbol or IParameterSymbol)
                    _awaitNames.Add(_model.GetSymbolInfo(id).Symbol!);

        switch (stmt)
        {
            case BlockSyntax b: EmitScope(b); return;
            case IfStatementSyntax i: EmitIf(i); return;
            case WhileStatementSyntax w: EmitWhile(w); return;
            case DoStatementSyntax d: EmitDo(d); return;
            case ForStatementSyntax fr: EmitFor(fr); return;
            case ReturnStatementSyntax { Expression: { } returned }: EmitReturnExpr(returned); return;
            default:
                if (stmt is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax store })
                    CppCodeGenerator.RequireOperator(store);
                if (GetAwaitShape(stmt) != null) { EmitAwait(stmt); return; }
                if (TryEmitDecomposedStatement(stmt)) return;
                throw new TranspileException(
                    $"await in this position is not supported by the frame lowering at {stmt.GetLocation().GetLineSpan()}");
        }
    }
    // A sync body that is one expression: a void method's statement, or the value it returns.
    private void EmitSyncExpressionBody(ExpressionSyntax expr)
    {
        RecordRefs(expr, _curState);
        bool isVoid = ReturnTypeOf(expr) is PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.VoidKeyword };
        if (isVoid) EmitParts(P(new StmtLine(P(new ExprPart(expr, PartMode.Stmt)))));
        CloseTerm(new DrComplete(isVoid ? P() : P(new ExprPart(expr, PartMode.Root))));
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
        // A bare-Task method's arrow body forwards the returned task.
        if (_forwardAsync)
        {
            RecordRefs(expr, _curState);
            AsyncClassifier.ClassifyForward(expr, _model, _options);   // fail loud at the source, not at print
            CloseTerm(new DrForward(expr));
            return;
        }
        if (ExprContainsAwait(expr))
        {
            var v = DecomposeTop(expr);
            List<object> value = P(new ResultCastPart(v));
            // owed Tier-1 releases: the residual expression may still read an
            // owner at the terminator, so it hoists before the frees
            if (_ownedConsumers.Count > 0)
            {
                if (ReferencesOwned(expr))
                {
                    var tmp = NextRetTemp();
                    EmitParts(P($"intptr_t {tmp} = ", value, ";"));
                    value = P(tmp);
                }
                EmitOwnedReleases(src: null);
            }
            CloseOwnedExit(new DrComplete(value));
            return;
        }
        RecordRefs(expr, _curState);
        // A void-typed body expression (e.g. `=> Toggle();`) can't be cast to the
        // result word; run it as a statement, then complete with 0.
        if (_model.GetTypeInfo(expr).Type is { SpecialType: SpecialType.System_Void })
        {
            EmitParts(P(new StmtLine(P(new ExprPart(expr, PartMode.Plain)))));
            EmitOwnedReleases(src: null);
            CloseTerm(new DrComplete(P(new ResPart(ResVal.Zero))));
            return;
        }
        CloseTerm(new DrComplete(P(new ResultCastPart(P(new ExprPart(expr, PartMode.Plain))))));
    }
    // `throw new ExType(value)` at state scope: the typed close (DrThrow,
    // docs/tac-ir.md M3). The value keeps the folded render, matching the
    // in-control-flow throw path (GenerateThrow).
    private void EmitSyncThrow(ThrowStatementSyntax t)
    {
        var parts = MemberMarkers.ExceptionParts(t, _model)
            ?? throw new TranspileException(
                $"Only `throw new <[Exception] type>(value)` is supported, at {t.GetLocation().GetLineSpan()}");
        RecordRefs(t, _curState);
        if (parts.Value != null) RequireWord(_model.GetTypeInfo(parts.Value).Type, parts.Value);
        // The DrThrow unwind is a body exit: owed Tier-1 releases land before it,
        // the exception value hoisted first when it reads an owner (docs/memory.md).
        List<object> value = parts.Value != null
            ? P(new ResultCastPart(P(new ExprPart(parts.Value, PartMode.Plain)))) : P(new ResPart(ResVal.Zero));
        if (_ownedConsumers.Count > 0)
        {
            if (parts.Value != null && ReferencesOwned(parts.Value))
            {
                var tmp = NextRetTemp();
                EmitParts(P($"intptr_t {tmp} = ", value, ";"), src: t);
                value = P(tmp);
            }
            EmitOwnedReleases(src: t);
        }
        CloseOwnedExit(new DrThrow(parts.Type, value), src: t);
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
        MemberMarkers.RejectUsingDeclaration(ld);
        var mode = _jumpScope ? PartMode.Plain : PartMode.Root;
        foreach (var v in ld.Declaration.Variables)
        {
            RecordRefs(v, _curState);
            bool pointer = ObjectModel.IsPointer(ld.Declaration.Type, _model);
            if (pointer && _model.GetDeclaredSymbol(v) is ILocalSymbol { Type.IsReferenceType: true } rebound)
                EmitSiteStorage(ld, v, ld.Declaration.Type, rebound);
            // Tier-0 heap `new`: a pointer-typed local (`T? x = new T(...)` or the
            // target-typed `T? x = new()`) is an owned allocation. Escape analysis
            // proving it never leaves this body materializes it in place - a backing
            // value plus an address bind, zero heap; an escape needs the Tier-1
            // owner machinery (docs/memory.md).
            if (pointer
                && v.Initializer?.Value is BaseObjectCreationExpressionSyntax oc
                && _model.GetDeclaredSymbol(v) is ILocalSymbol { Type.IsReferenceType: true } owned)
            {
                EmitOwnedNew(ld, v, ld.Declaration.Type, oc, owned);
                continue;
            }
            // Tier-1 receipt (docs/memory.md slice 1b): a pointer local bound from
            // an [Owned] call takes the callee's release obligation - the local
            // becomes the single owner, freed on every exit of its block.
            if (pointer
                && v.Initializer?.Value is InvocationExpressionSyntax cInv
                && _model.GetSymbolInfo(cInv).Symbol is IMethodSymbol producer
                && _middleEnd.OwnsReturn(producer)
                && _model.GetDeclaredSymbol(v) is ILocalSymbol recv)
            {
                EmitOwnedConsumer(ld, v, ld.Declaration.Type, cInv, producer, recv);
                continue;
            }
            // `byte* buf = stackalloc byte[16]` is a local array; the C# variable
            // is the decayed pointer (the base decl path's shape).
            if (v.Initializer?.Value is StackAllocArrayCreationExpressionSyntax sa
                && sa.Type is ArrayTypeSyntax saArr)
            {
                if (sa.Initializer != null)
                    throw new TranspileException(
                        $"`{sa.Initializer}` at {sa.Initializer.GetLocation().GetLineSpan()} is not supported - the local array is declared without its "
                        + "elements: store them after it (docs/dialect.md)");
                EmitParts(P(new StackAllocLine(saArr.ElementType, v.Identifier.Text, new ExprPart(saArr.RankSpecifiers[0].Sizes[0], PartMode.Plain),
                    StandsBeside(v) ? ld.Declaration.Type : null)), src: ld);
                continue;
            }
            var sym = _model.GetDeclaredSymbol(v);
            // Declare: fn-pointer decls need the name inside the (*)
            if (v.Initializer != null)
                EmitParts(P(new DeclInitLine(new LocalDeclPart(sym, ld.Declaration.Type, v.Identifier.Text, Declare: true),
                    P(new ExprPart(v.Initializer.Value, mode)))), src: ld);
            else
                EmitParts(P(new BareLocalDeclPart(sym, ld.Declaration.Type, v.Identifier.Text, Declare: true)), src: ld);
        }
    }
    // A non-escaping pointer `new` becomes its own backing value with the pointer
    // bound to its address: `T backing = T(args); T* x = &backing;`. The backing
    // is a plain local when the pointer stays within one state function, and a
    // frame slot when the pointer outlives a suspension (so `&backing` survives
    // it) - the choice falls out of the framing decision (ComputeFrameSlots), and
    // both the backing store and the address-of render accordingly. Every use was
    // proven a borrow, so `&backing` outlives them all; an escaping site is Tier 1
    // and fails loud.
    // for a message: `var` names nothing
    private string Created(TypeSyntax declared)
        => declared.IsVar ? _model.GetTypeInfo(declared).Type!.Name : ObjectModel.Pointee(declared).ToString();

    private void EmitOwnedNew(LocalDeclarationStatementSyntax ld, VariableDeclaratorSyntax v,
        TypeSyntax declared, BaseObjectCreationExpressionSyntax oc, ILocalSymbol owned)
    {
        if (TacEscape.FirstEscape(owned, _model, _middleEnd.Escapes) is { } escape)
            throw new TranspileException(
                $"heap `new {Created(declared)}` at {oc.GetLocation().GetLineSpan()} escapes via `{escape}` at "
                + $"{escape.GetLocation().GetLineSpan().StartLinePosition}{TacEscape.Kept(escape, _model)} - owned/shared allocation is a Tier-1 "
                + "feature, not yet supported (docs/memory.md)");
        TacEscape.RejectKeptThis(oc, _model, _middleEnd.Escapes);

        // The dialect leaves fields raw (docs/dialect.md), so reading one the
        // construction never set and the body never assigns is an uninitialized
        // read - fail loud (docs/memory.md read-before-write rider). The rider
        // follows one name and one object: it would miss a write through a
        // second name, and take a read of a later object for one of this.
        var names = TacEscape.Names(owned, _model);
        if (names.Count == 1 && !TacEscape.Rebirths(owned, _model).Any()
            && TacInit.FirstUninitRead(owned, oc, _model) is { } uninit)
            throw new TranspileException(
                $"field `{uninit.Field}` of `new {Created(declared)}` at {oc.GetLocation().GetLineSpan()} is read at "
                + $"{uninit.Read.GetLocation().GetLineSpan().StartLinePosition} but never initialized - the dialect "
                + "does not zero-init fields (docs/dialect.md, docs/memory.md)");

        // Name the backing off the disambiguated slot (`n`, `n_2`, ...), not the
        // raw identifier: two same-named owned locals that are both frame-resident
        // would otherwise emit two `__own_n` fields into the flat frame struct.
        var backing = $"__own_{Slot(owned)}";
        // The backing is the CREATED type (`new Derived()`), not the declared base
        // (`Node?`) - else it slices, and won't compile for an abstract base; the
        // pointer keeps the declared type (a Derived* upcasts to the base pointer).
        // The target-typed `new()` creates the declared element type.
        var backingType = oc is ObjectCreationExpressionSyntax { Type: var created } ? created : ObjectModel.Pointee(declared);
        EmitParts(P(new OwnedBackingLine(backing, backingType, P(new ExprPart(oc, _jumpScope ? PartMode.Plain : PartMode.Root)))), src: ld);
        EmitParts(P(new DeclInitLine(new LocalDeclPart(owned, ld.Declaration.Type, v.Identifier.Text, Declare: true),
            P(new AddrOfPart(backing)))), src: ld);

        // A framed body places the pointer in the frame; its backing then needs a
        // frame slot too, so `&backing` survives the suspension. Which owned
        // pointers are framed is known only after the walk, so ComputeFrameSlots
        // reads this and frames the matching backings. A worker/sync body never
        // frames, so the backing stays a plain local.
        if (!_syncBody && !_worker)
            _ownedBackings.Add((names, backing, backingType));
    }
    // Per-site storage (docs/byref.md): declared with the local, so each site's
    // object lives as long as the local can name it.
    private void EmitSiteStorage(LocalDeclarationStatementSyntax ld, VariableDeclaratorSyntax v,
        TypeSyntax declared, ILocalSymbol local)
    {
        var sites = TacEscape.BirthSites(local, v, _model);
        if (sites.Count == 0) return;
        var at = $"`{v.Identifier.Text}` at {v.Identifier.GetLocation().GetLineSpan()}";
        if (_jumpScope)
            throw new TranspileException(
                $"local {at} is given a `new` object outside its declaration in a goto-carrying body - a jump "
                + "can run a site again while its last object is in use, not yet supported (docs/byref.md)");
        if (TacEscape.FirstEscape(local, _model, _middleEnd.Escapes) is { } escape)
            throw new TranspileException(
                $"heap `new {Created(declared)}` for local {at} escapes via `{escape}` at "
                + $"{escape.GetLocation().GetLineSpan().StartLinePosition}{TacEscape.Kept(escape, _model)} - owned/shared allocation is a Tier-1 "
                + "feature, not yet supported (docs/memory.md)");
        var names = TacEscape.Names(local, _model);
        int n = 0;
        foreach (var site in sites)
        {
            TacEscape.RejectKeptThis(site, _model, _middleEnd.Escapes);
            if (site.DescendantNodes().OfType<AwaitExpressionSyntax>().Any())
                throw new TranspileException(
                    $"`{site}` at {site.GetLocation().GetLineSpan()} awaits while constructing - not yet supported "
                    + "(docs/memory.md)");
            // a site that runs again rebuilds its storage under a borrow local, where C# keeps the old object
            if (names.Count > 1 && site.Ancestors().TakeWhile(a => a != ld.Parent).Any(a => IsLoop(a) || a is SwitchSectionSyntax section && ReachesItself(section)))
                throw new TranspileException(
                    $"`{site}` at {site.GetLocation().GetLineSpan()} rebuilds local {at} where it can run again while a "
                    + "borrow local may still name the object it replaces - not yet supported (docs/byref.md)");
            var storage = $"__own_{Slot(local)}__{++n}";
            var created = site is ObjectCreationExpressionSyntax { Type: var t } ? t : ObjectModel.Pointee(declared);
            EmitParts(P(new SiteStorageLine(storage, created)), src: ld);
            _birthSites[site] = (storage, local.Type);
            if (!_syncBody && !_worker)
                _ownedBackings.Add((names, storage, created));
        }
    }
    private readonly Dictionary<SyntaxNode, (string Storage, ITypeSymbol Declared)> _birthSites = new();

    // Owned `new` backings materialized in an async body; ComputeFrameSlots frames
    // each whose pointer the framing analysis placed in the frame.
    private readonly List<(IReadOnlySet<ISymbol> Pointers, string Name, TypeSyntax Type)> _ownedBackings = new();
    private readonly HashSet<ISymbol> _awaitNames = new(SymbolEqualityComparer.Default);

    // Tier-1 receipt (docs/memory.md slices 1b/2): the local becomes the single
    // owner of the [Owned] callee's allocation, and this body owes its release
    // - `MemPoolGet<T>()->Free` placed on every exit of the block that declares
    // it, in a plain sync or async (framed) body, where lexical order is
    // dominance and the exit set is closed: the block's own end, a break or
    // continue leaving it, every return (sync throws are rejected wholesale),
    // and in async additionally every DrThrow and every awaited child's
    // exception-propagate path - the same terminators that tear the frame
    // down. Everything outside that placement - worker/forwarder/packed
    // bodies, goto scopes, an escaping owner - fails loud rather than leak.
    private void EmitOwnedConsumer(LocalDeclarationStatementSyntax ld, VariableDeclaratorSyntax v,
        TypeSyntax declared, InvocationExpressionSyntax inv, IMethodSymbol producer, ILocalSymbol recv)
    {
        var at = $"at {inv.GetLocation().GetLineSpan()}";
        if (_worker || _forwardAsync || _packed)
            throw new TranspileException(
                $"owned call `{inv}` {at} received in a worker/forwarder/packed body - release placement "
                + "covers sync and framed async bodies only, not yet supported here (docs/memory.md)");
        if (_jumpScope)
            throw new TranspileException(
                $"owned call `{inv}` {at} received in a goto-carrying body - a jump can bypass or re-run the "
                + "placed release, not yet supported (docs/memory.md)");
        if (ld.Ancestors().OfType<SwitchStatementSyntax>().Any(sw => sw.DescendantNodes().OfType<GotoStatementSyntax>()
                .Any(g => g.IsKind(SyntaxKind.GotoCaseStatement) || g.IsKind(SyntaxKind.GotoDefaultStatement))))
            throw new TranspileException(
                $"owned call `{inv}` {at} received inside a switch that jumps between its sections - a "
                + "`goto case` leaves the owner's block past the placed release, not yet supported (docs/memory.md)");
        // The release names the pool by the local's declared type, so it must be
        // the producer's exact return type - pools are per-type size classes, and
        // freeing a Derived block through the Node pool corrupts both freelists.
        var elem = _model.GetTypeInfo(ObjectModel.Pointee(declared)).Type;
        if (!SymbolEqualityComparer.Default.Equals(elem, producer.ReturnType))
            throw new TranspileException(
                $"owned local `{v.Identifier.Text}` {at} is declared `{declared}` but the producer returns "
                + $"`{producer.ReturnType.ToDisplayString()}` - the declared type names the release pool and must "
                + "match exactly (docs/memory.md)");
        RejectRebirth(recv);
        if (TacEscape.Escapes(recv, _model, _middleEnd.Escapes).FirstOrDefault(e => !HandsOn(e, recv)) is { } escape)
            throw new TranspileException(
                $"owned local `{v.Identifier.Text}` {at} escapes via `{escape}` at "
                + $"{escape.GetLocation().GetLineSpan().StartLinePosition}{TacEscape.Kept(escape, _model)} - an escaping owner needs a later "
                + "Tier-1 slice, not yet supported (docs/memory.md)");
        _ownedReceipts.Add(inv);
        EmitParts(P(new DeclInitLine(new LocalDeclPart(recv, ld.Declaration.Type, v.Identifier.Text, Declare: true),
            P(new ExprPart(inv, PartMode.Root)))), src: ld);
        _ownedConsumers.Add((recv, TacEscape.Names(recv, _model), OwnedFrees(elem!, recv, Slot(recv), _middleEnd.OwnsNothing(producer))));
    }
    // An owner's complete release is one line: the pool free, or - for a type
    // carrying [Owned] fields - its class's __release, which frees the members
    // first (the header emits it; OwnedContract has already proven the
    // owns-graph acyclic and every field definitely assigned).
    private List<OwnedFreeLine> OwnedFrees(ITypeSymbol type, ISymbol sym, string raw, bool guarded = false)
        => new() { new OwnedFreeLine(type, sym, raw, guarded) };
    // The owners in scope where the walk stands ([Owned] parameters from entry,
    // then Tier-1 receipt locals in declaration order): an exit emitted now
    // releases them. One leaves the list at the end of its block, or at the
    // sanctioned transfer statement that hands it off.
    private readonly List<(ISymbol Sym, HashSet<ISymbol> Names, List<OwnedFreeLine> Frees)> _ownedConsumers = new();
    // Receipt invocations sanctioned by a placed release; the render's
    // CheckOwnedReceipt guard passes exactly these.
    private readonly List<SyntaxNode> _ownedReceipts = new();
    // Sanctioned handoffs (docs/memory.md slice 4): at this top-level statement
    // the owner's obligation moves to the callee - exits before it free the
    // owner, exits after it must not, so the walk drops the owner here.
    private readonly Dictionary<ExpressionStatementSyntax, List<ISymbol>> _ownedTransfers = new();
    private int _retN;

    // An [Owned] parameter is an owner from entry: the callee assumed the
    // caller's release obligation (docs/memory.md slice 4). Same placement
    // scope as receipt locals - everything else fails loud, never leaks.
    private void TrackOwnedParams(SyntaxNode member, BlockSyntax body)
    {
        if (_model.GetDeclaredSymbol(member) is not IMethodSymbol m) return;
        foreach (var p in m.Parameters)
        {
            if (!MemberMarkers.IsOwnedParam(p)) continue;
            var at = $"`{p.Name}` of `{m.Name}` at {member.GetLocation().GetLineSpan()}";
            if (_worker || _forwardAsync || _packed)
                throw new TranspileException(
                    $"[Owned] parameter {at} in a worker/forwarder/packed body - release placement "
                    + "covers sync and framed async bodies only, not yet supported here (docs/memory.md)");
            if (_jumpScope)
                throw new TranspileException(
                    $"[Owned] parameter {at} in a goto-carrying body - a jump can bypass the placed "
                    + "release, not yet supported (docs/memory.md)");
            RejectRebirth(p);
            if (TacEscape.Escapes(p, body, _model, _middleEnd.Escapes).FirstOrDefault(e => !HandsOn(e, p)) is { } escape)
                throw new TranspileException(
                    $"[Owned] parameter {at} escapes via `{escape}` at "
                    + $"{escape.GetLocation().GetLineSpan().StartLinePosition}{TacEscape.Kept(escape, _model)} - an escaping owner needs a "
                    + "later Tier-1 slice, not yet supported (docs/memory.md)");
            var elem = ObjectModel.Pointee(p.Type);
            _ownedConsumers.Add((p, TacEscape.Names(p, _model), OwnedFrees(elem, p, Slot(p))));
        }
    }

    private void RejectRebirth(ISymbol owner)
    {
        if (TacEscape.Rebirths(owner, _model).FirstOrDefault() is { } a)
            throw new TranspileException(
                $"owner `{owner.Name}` is given a new object at {a.GetLocation().GetLineSpan()} - its release "
                + "frees what the variable names, so an owner cannot be rebound (docs/memory.md)");
    }

    // An escaping use that is the sanctioned lexical handoff (OwnedContract
    // proves the shape and the no-use-after) records where the owner dies
    // instead of failing the receipt.
    private bool TryRecordTransfer(SyntaxNode escape, ISymbol owner)
    {
        if (escape is not IdentifierNameSyntax id
            || !SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(id).Symbol, owner)
            || OwnedContract.SanctionedTransferStatement(id, _model, _middleEnd.OwnsReturn) is not { } stmt)
            return false;
        if (!_ownedTransfers.TryGetValue(stmt, out var list))
            _ownedTransfers[stmt] = list = new List<ISymbol>();
        list.Add(owner);
        return true;
    }

    // A producer's sync `return x;` hands the owner `x` to its caller: that exit does not release it.
    private readonly Dictionary<ReturnStatementSyntax, ISymbol> _handbacks = new();

    // An owner leaves a body only where its release goes with it: the sanctioned transfer, or its return from a producer.
    private bool HandsOn(SyntaxNode escape, ISymbol owner)
    {
        if (TryRecordTransfer(escape, owner)) return true;
        if (!_syncBody || _packed || escape is not IdentifierNameSyntax { Parent: ReturnStatementSyntax back }
            || back.FirstAncestorOrSelf<SyntaxNode>(a => a is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax
                or AccessorDeclarationSyntax) is not { } within
            || _model.GetDeclaredSymbol(within) is not IMethodSymbol producer || !_middleEnd.OwnsReturn(producer)
            || !OwnedContract.IsOwner(owner, producer.ReturnType, producer, _model, _middleEnd.OwnsReturn))
            return false;
        _handbacks[back] = owner;
        return true;
    }

    // The walk crossed a sanctioned handoff: the listed owners' obligations
    // now live in the callee; exits emitted from here on must not free them.
    private void DropTransferred(ExpressionStatementSyntax es)
    {
        if (!_ownedTransfers.TryGetValue(es, out var moved)) return;
        _ownedConsumers.RemoveAll(c => moved.Any(s => SymbolEqualityComparer.Default.Equals(s, c.Sym)));
    }

    private void EmitOwnedReleases(SyntaxNode? src, SyntaxNode? within = null)
    {
        var back = src is ReturnStatementSyntax r ? _handbacks.GetValueOrDefault(r) : null;
        foreach (var fr in OwnedReleasesFor(_curState, within) ?? Array.Empty<OwnedFreeLine>())
        {
            if (SymbolEqualityComparer.Default.Equals(fr.Sym, back)) continue;
            if (fr.Sym is IParameterSymbol { ContainingSymbol: var taker } && MemberMarkers.IsConstexpr(taker))
                throw new TranspileException(
                    $"[Owned] parameter `{fr.Sym.Name}` at {fr.Sym.Locations[0].GetLineSpan()} is released by a `[Constexpr]` body, which C++ cannot evaluate: "
                    + "hand it on, or take the mark off (docs/emit-policy.md)");
            EmitParts(P(fr), src: src);
        }
    }

    // The owners live at an exit emitted into `state`, as release parts (reverse
    // declaration order). Registers each owner in the state so the framing
    // decision sees the synthetic use - an owner crossing a suspension must be
    // frame-resident for the late frees to read it.
    private IReadOnlyList<OwnedFreeLine>? OwnedReleasesFor(int state, SyntaxNode? within = null)
    {
        if (_ownedConsumers.Count == 0) return null;
        var rel = new List<OwnedFreeLine>();
        for (int i = _ownedConsumers.Count - 1; i >= 0; i--)
        {
            var c = _ownedConsumers[i];
            if (within != null && !DeclaredIn(c.Sym, within)) continue;
            Add(c.Sym, state);
            rel.AddRange(c.Frees);
        }
        return rel;
    }

    // A sync return with releases owed: Free overwrites the block's first word
    // (the freelist link), so a return value that reads an owner must be
    // computed into a temp BEFORE any release lands.
    private void EmitSyncReturnWithReleases(ReturnStatementSyntax r)
    {
        List<object>? value = null;
        if (r.Expression is { } expr)
        {
            // an owner handed back is a name: no release reads through it
            if (ReferencesOwned(expr) && !_handbacks.ContainsKey(r))
            {
                var retType = ReturnTypeOf(r) ?? throw new TranspileException(
                    $"return at {r.GetLocation().GetLineSpan()} reads an owned local but its enclosing return "
                    + "type cannot be resolved for the release hoist (docs/memory.md)");
                var tmp = NextRetTemp();
                EmitParts(P(new OwnedBackingLine(tmp, retType, P(new ExprPart(expr, PartMode.Root)))), src: r);
                value = P(tmp);
            }
            else
                value = P(new ExprPart(expr, PartMode.Root));
        }
        EmitOwnedReleases(src: r);
        CloseOwnedExit(new DrComplete(value ?? P()), src: r);
    }

    // An async return with releases owed: the completion value casts to the
    // result word anyway, so the hoist temp is the word itself - typed local
    // syntax is not needed. Same discipline as the sync path: value before
    // frees, because Free clobbers the block's first word.
    private void EmitAsyncReturnWithReleases(ReturnStatementSyntax r)
    {
        List<object> value;
        if (r.Expression == null)
            value = P(new ResPart(ResVal.Zero));
        else if (ReferencesOwned(r.Expression))
        {
            var tmp = NextRetTemp();
            EmitParts(P($"intptr_t {tmp} = ",
                new ResultCastPart(P(new ExprPart(r.Expression, PartMode.Result))), ";"), src: r);
            value = P(tmp);
        }
        else
            value = P(new ResultCastPart(P(new ExprPart(r.Expression, PartMode.Result))));
        EmitOwnedReleases(src: r);
        CloseOwnedExit(new DrComplete(value), src: r);
    }

    // A hoisted exit value is a declaration, and a later `case` label jumping
    // over its initialization is ill-formed C++ - so every hoist opens a brace
    // that CloseOwnedExit shuts after the terminator (the trailing brace just
    // closes the scope; both paths returned).
    private string NextRetTemp()
    {
        EmitParts(P("{"));
        _hoistOpen = true;
        _retN++;
        return _retN == 1 ? "__ret" : $"__ret_{_retN}";
    }
    private bool _hoistOpen;
    private void CloseOwnedExit(DrTerm term, SyntaxNode? src = null)
    {
        CloseTerm(term, src);
        if (_hoistOpen) { EmitParts(P(new BraceClose())); _hoistOpen = false; }
    }

    // by any name: a borrow local reads the block the release is about to overwrite
    private bool ReferencesOwned(ExpressionSyntax e)
        => e.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(id =>
            _model.GetSymbolInfo(id).Symbol is { } s && _ownedConsumers.Any(c => c.Names.Contains(s)));

    // The declared return type of the member a return exits: a method, an
    // accessor (the property's type), or a local function.
    private static TypeSyntax? ReturnTypeOf(SyntaxNode n)
    {
        foreach (var a in n.Ancestors())
            switch (a)
            {
                case AnonymousFunctionExpressionSyntax: return null;
                case LocalFunctionStatementSyntax lf: return lf.ReturnType;
                case MethodDeclarationSyntax m: return m.ReturnType;
                case PropertyDeclarationSyntax p: return p.Type;
                case IndexerDeclarationSyntax ix: return ix.Type;
            }
        return null;
    }

    // Whether a return inside a deferred statement exits the enclosing member
    // (a return belonging to a lambda/local function inside it does not).
    private static bool ExitsMethod(ReturnStatementSyntax r, StatementSyntax stmt)
    {
        for (SyntaxNode? a = r.Parent; a != null && a != stmt.Parent; a = a.Parent)
            if (a is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
                return false;
        return true;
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
        _ir.JoinOf[_curState] = join;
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
        _ir.WhileOf[header] = rewrite;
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
            EmitParts(P(new StmtLine(P(new ExprPart(ini, PartMode.Plain)))));
        }

        int header = NewBlock(), body = NewBlock(), inc = NewBlock(), after = NewBlock();
        _ir.ForOf[init] = (header, inc, stmt.Condition != null);
        Goto(header);

        SwitchTo(header);
        if (stmt.Condition != null)
        {
            RecordRefs(stmt.Condition, _curState);
            CloseTerm(new DrBranch(P(new ExprPart(stmt.Condition,
                ContainsInvocation(stmt.Condition) ? PartMode.Root : PartMode.Plain)), body, after), src: stmt);
        }
        else
            CloseTerm(new DrBranch(P(new TruePart()), body, after), src: stmt);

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
        _ir.DoOf[body] = (footer, after, ContainsInvocation(stmt.Condition));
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
        // a `ref` variable is the element itself: a copy would take its writes, and what is handed on from it would die with the loop
        var each = stmt.Type is ScopedTypeSyntax scoped ? scoped.Type : stmt.Type;
        _ir.ForeachOf[header] = (each is RefTypeSyntax ? "auto&& " : "auto ") + stmt.Identifier.Text;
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
        if (!_ir.LabelBlocks.TryGetValue(label, out var block))
        {
            block = NewBlock();
            _ir.LabelBlocks[label] = block;
            _ir.LabelOf[block] = label.Name;
        }
        if (_ir.Group[block] != _ir.Group[_curState])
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
    // the fold, splitting statements wrap), unless the section is a block
    // (KeepsItsLocals) with no jump of its own.
    private void EmitInlineSwitch(SwitchStatementSyntax sw)
    {
        var sections = new List<(ExpressionSyntax?[] Labels, int Target)>();
        var cases = new Dictionary<string, int>();
        bool hasDefault = false;
        foreach (var section in sw.Sections)
        {
            int block = NewBlock();
            var labels = new List<ExpressionSyntax?>();
            foreach (var label in section.Labels)
                switch (label)
                {
                    case CaseSwitchLabelSyntax c:
                        labels.Add(c.Value);
                        cases[CaseKey(c.Value, _model)] = block;
                        break;
                    case DefaultSwitchLabelSyntax:
                        labels.Add(null);
                        hasDefault = true;
                        cases[DefaultCaseKey] = block;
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

        // Only goto-cases whose NEAREST enclosing switch is this one target its
        // sections; DescendantNodes would also pick up a nested switch's
        // goto-cases and mark this switch's like-valued section (a spurious,
        // colliding __case_* label once both dissolve into one function).
        var gotoTargets = CaseJumps(sw, sw).ToHashSet();

        RecordRefs(sw.Expression, _curState);
        CloseTerm(new DrDispatch(P(new ExprPart(sw.Expression, PartMode.Plain)),
            sections, hasDefault, after, gotoTargets), src: sw);

        for (int si = 0; si < sw.Sections.Count; si++)
        {
            SwitchTo(sections[si].Target);
            _blockSwitches.Push((after, cases));
            var jump = _jumpScope;
            _jumpScope = true;
            if (KeepsItsLocals(sw.Sections[si])) EmitBraced(() => EmitScope(sw.Sections[si], sw.Sections[si].Statements), jumps: Jumps(sw.Sections[si]));
            else EmitStmts(sw.Sections[si].Statements);
            _jumpScope = jump;
            _blockSwitches.Pop();
            // C# forbids fallthrough: every path breaks, jumps or closes, so
            // the block ends without a fallthrough terminator
        }

        SwitchTo(after);
    }

    // Whether a section is printed as a block, which the next case label passes over: it declares locals, and another names none of them, nor a label of it.
    private bool KeepsItsLocals(SwitchSectionSyntax section)
    {
        if (!Locals(section.Statements).Any()) return false;
        var sections = ((SwitchStatementSyntax)section.Parent!).Sections;
        var shared = sections.Where(other => other != section).SelectMany(other => other.DescendantNodes()).OfType<IdentifierNameSyntax>()
            .Select(name => _model.GetSymbolInfo(name).Symbol).Where(named => named is ILocalSymbol or ILabelSymbol)
            .SelectMany(named => named!.DeclaringSyntaxReferences).Where(at => section.Contains(at.GetSyntax())).ToList();
        if (shared.Count > 0 && Given(section.Statements).FirstOrDefault(v => section != sections.Last() || shared.Any(at => at.Span.Start > v.SpanStart)) is { } given)
            throw new TranspileException(
                $"`{given}` at {given.GetLocation().GetLineSpan()} gives a local its value in a `switch` section that shares a local or a label with another one, "
                + "and C++ does not jump past that: declare the local ahead of the `switch` (docs/dialect.md)");
        return shared.Count == 0;
    }

    // An arm's own block dissolves into its block state - the printer braces the
    // arm, so its declarations keep their C# scope without a second brace pair.
    // A BARE block statement in a statement list gets its own braced sub-state
    // (EmitInlineBlock) so those declarations keep their scope too.
    private void EmitArm(StatementSyntax s)
    {
        if (s is BlockSyntax b) EmitScope(b);
        else EmitStatement(s);
    }
    // A BARE await-free block statement dissolves into its own sub-state block
    // (docs/tac-ir.md M3): the printer braces it, so its locals keep their C#
    // block scope instead of colliding with a sibling block's same-named local
    // in the flattened function scope - the reason a bare block stayed deferred.
    // The braces introduce a fresh scope no outer case label or goto can jump
    // into (C# forbids a goto entering a block), so the body is not itself
    // jump-scoped - its declarations split like any state-scope declaration.
    private void EmitInlineBlock(BlockSyntax b) => EmitBraced(() => EmitScope(b), jumps: false);

    private void EmitBraced(Action emit, bool jumps)
    {
        int body = NewBlock(), after = NewBlock();
        _ir.BlockOf[body] = (after, jumps);
        Goto(body);

        SwitchTo(body);
        var jump = _jumpScope;
        _jumpScope = jumps;
        emit();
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
            EmitParts(P(new StmtLine(P(new ExprPart(ini, PartMode.Plain)))));
        }

        int header = NewState(), body = NewState(), inc = NewState(), after = NewState();
        Goto(header);

        SwitchTo(header);
        if (stmt.Condition != null)
            EmitConditionBranch(stmt.Condition, body, after);
        else
            CloseTerm(new DrBranch(P(new TruePart()), body, after));

        SwitchTo(body);
        _loops.Push((after, inc));
        EmitStatement(stmt.Statement);
        _loops.Pop();
        if (!_closed) Goto(inc);

        SwitchTo(inc);
        foreach (var incr in stmt.Incrementors)
        {
            RecordRefs(incr, _curState);
            EmitParts(P(new StmtLine(P(new ExprPart(incr, PartMode.Plain)))));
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
            if (v.Initializer != null)
                EmitParts(P(new DeclInitLine(new LocalDeclPart(sym, decl.Type, v.Identifier.Text, Declare: false),
                    P(new ExprPart(v.Initializer.Value, PartMode.Root)))));
            else
                EmitParts(P(new BareLocalDeclPart(sym, decl.Type, v.Identifier.Text, Declare: false)));
        }
    }
    private void EmitAwait(StatementSyntax stmt)
    {
        var shape = GetAwaitShape(stmt)!.Value;
        if (shape.op is BaseObjectCreationExpressionSyntax oc)
            EmitCollectedNew(oc, shape.kind, shape.lhs, shape.declLocal, storeOp: shape.storeOp);
        else
            EmitAwaitInvocation((InvocationExpressionSyntax)shape.op, shape.kind, shape.lhs, shape.declLocal, storeOp: shape.storeOp);
    }
    // A [Collected] allocation (docs/gc.md): an async_once-shaped await of the
    // awaitable alloc - the block arrives inline in __r when the arena has
    // room, else the task parks on a Collect result, the scheduler collects
    // and retries, and the block arrives in __in - consumed by a placement
    // construct on either path. The suspension is the collector's safepoint:
    // the framing analysis parks every collected pointer live across it.
    private void EmitCollectedNew(BaseObjectCreationExpressionSyntax oc, AwaitKind kind, ExpressionSyntax? lhs, ILocalSymbol? declLocal, string? storeTemp = null, string storeOp = "=")
    {
        var type = (INamedTypeSymbol)_model.GetTypeInfo(oc).Type!;
        var at = $"`new {type.Name}` at {oc.GetLocation().GetLineSpan()}";
        // (where the allocation may sit - not a worker, a lambda, a sync body -
        // is ValidateCollectedBirth's, program-wide before any body builds)
        if (oc.Initializer != null)
            throw new TranspileException($"Object initializer at {oc.GetLocation().GetLineSpan()} is not supported - assign the members after construction");
        var args = oc.ArgumentList?.Arguments ?? default;
        if (args.Any(a => ExprContainsAwait(a.Expression)))
            throw new TranspileException($"{at} has an awaited constructor argument - hoist it to a local first");
        if (args.Any(a => !a.RefKindKeyword.IsKind(SyntaxKind.None)))
            throw new TranspileException($"{at} passes a ref/out constructor argument - the placement construct takes values only");
        if (kind is AwaitKind.Return or AwaitKind.Branch)
            throw new TranspileException($"{at} in a return or condition - a collected allocation is stored or discarded (docs/gc.md)");

        int resume = NewState(), cont = NewState();
        _ir.ResumeStates.Add(resume);
        // The constructor arguments render on whichever path constructs (one of
        // the two runs), so their refs belong to both states; so does the target.
        RecordRefs(oc, _curState); RecordRefs(oc, resume);
        if (declLocal != null) { Add(declLocal, _curState); Add(declLocal, resume); }
        if (lhs != null) { RecordRefs(lhs, _curState); RecordRefs(lhs, resume); }
        (List<object> Target, string Op)? store = null;
        if (kind == AwaitKind.Assign)
            store = storeTemp != null ? (P(new SlotPart(storeTemp, true)), storeOp)
                : declLocal != null ? (P(new SlotPart(Slot(declLocal), true)), storeOp)
                : (P(new ExprPart(lhs!, PartMode.Target)), storeOp);

        EmitParts(P(new GcAllocPart(_middleEnd.CollectedTypeIndex(type), type)), src: oc);
        EmitParts(P(new AwaitCheckPart(AwaitCheck.SuspendRegister, resume)), new[] { resume });
        EmitAwaitResult(ResVal.Inline, kind, store, null, cont, brace: true, construct: oc);

        SwitchTo(resume);
        // The resumed word is the block - or the kernel's GcExhausted exception,
        // when a full collection left no room: a body exit like any propagate,
        // so owed Tier-1 releases free first. (The inline path never throws:
        // the alloc returns a block or a Collect request.)
        EmitParts(P(new AwaitCheckPart(AwaitCheck.ExcResume, resume, OwnedReleasesFor(resume))));
        EmitAwaitResult(ResVal.Resume, kind, store, null, cont, brace: false, construct: oc);
        SwitchTo(cont);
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
        if (AsyncClassifier.TryGetSuspendIntrinsic(inv, _model, _options, out var suspendKind))
        {
            EmitIntrinsicSuspend(inv, suspendKind);
            if (kind == AwaitKind.Return)
                CloseTerm(new DrComplete(P(new ResPart(ResVal.Zero))));
            return;
        }

        bool asyncOnce = AsyncClassifier.IsAsyncOnce(_model.GetSymbolInfo(inv).Symbol as IMethodSymbol);
        bool transpiled = !asyncOnce && AsyncClassifier.IsTranspiledCallee(inv, _model);
        int resume = NewState(), cont = NewState();
        _ir.ResumeStates.Add(resume);

        // Per-local state counts: a transpiled/async_once child evaluates its
        // arguments once (first-call state only), the result arrives in our waitResult
        // on resume; a full-frame native child is re-called on resume, so its
        // arguments are evaluated there. The assigned target is written on both paths.
        RecordRefs(inv, transpiled || asyncOnce ? _curState : resume);
        // the call holds what it was given by reference until it ends, which is past the resume: the locals that lies in live in the frame
        foreach (var held in Views.Kept(inv, _model, _middleEnd.OwnsReturn)) Add(held, resume);
        if (declLocal != null) { Add(declLocal, _curState); Add(declLocal, resume); }
        if (lhs != null) { RecordRefs(lhs, _curState); RecordRefs(lhs, resume); }

        // The store carries its assignment operator (`target =` / `target +=`), so
        // the shared result tail just appends the value. It is a deferred parts list,
        // so each state the store is emitted into (inline and resume) carries its refs.
        // The role comes from the walk: a framed identifier under a simple `=` is the
        // write (kill); a compound op or a complex lvalue reads its framed parts.
        (List<object> Target, string Op)? store = null;
        if (kind == AwaitKind.Assign)
            store = storeTemp != null ? (P(new SlotPart(storeTemp, true)), storeOp)
                : declLocal != null ? (P(new SlotPart(Slot(declLocal), true)), storeOp)
                : (P(new ExprPart(lhs!, PartMode.Target)), storeOp);

        if (asyncOnce)
        {
            // a native callee has no body whose declaration was checked
            RequireWord(TaskResult((_model.GetSymbolInfo(inv).Symbol as IMethodSymbol)?.ReturnType), inv);
            EmitAsyncOnceAwait(inv, store, kind, resume, cont, branch);
        }
        else if (transpiled)
            EmitTranspiledAwait(inv, store, kind, resume, cont, branch);
        else
            EmitNativeAwait(inv, store, kind, resume, cont, branch);
        SwitchTo(cont);
    }
    // The result-consumption tail every await shape shares: complete with the
    // value, branch on it, or store it and continue. `brace` closes the __r
    // block on the inline path (after a terminator: both terminator paths
    // return, so the trailing brace just closes the scope).
    private void EmitAwaitResult(ResVal value, AwaitKind kind, (List<object> Target, string Op)? store, (int T, int F)? branch, int cont, bool brace,
        BaseObjectCreationExpressionSyntax? construct = null, ITypeSymbol? awaited = null)
    {
        // A `return await` completion is a body exit; the result word is already
        // out of the owner, so owed releases land right before the close.
        if (kind == AwaitKind.Return) { EmitOwnedReleases(src: null); CloseTerm(new DrComplete(P(new ResPart(value)))); if (brace) EmitParts(P(new BraceClose())); return; }
        if (kind == AwaitKind.Branch) { CloseTerm(new DrBranch(P(new ResPart(value)), branch!.Value.T, branch.Value.F)); if (brace) EmitParts(P(new BraceClose())); return; }
        // a collected allocation's value is the placement-constructed block
        object result = construct != null ? new GcNewPart(value, construct) : new ResPart(value, awaited);
        if (store is { } st)
            EmitParts(P(new AssignLine(st.Target, st.Op, P(result), CloseBrace: brace)));
        else
        {
            // a discarded allocation still constructs (the constructor may have effects)
            if (construct != null) EmitParts(P(new StmtLine(P(result))));
            if (brace) EmitParts(P(new BraceClose()));
        }
        Goto(cont);
    }
    // The awaited call line: callee and arguments stay deferred syntax, rendered by
    // the backend (their refs, receiver included, ride on this instruction).
    // linkageArgs carries the call linkage (`&sN, __base`) for a transpiled callee -
    // resumeEdge is the state that linkage targets - or is empty for a frameless
    // intrinsic (async_once) call.
    private void EmitAwaitCall(InvocationExpressionSyntax inv, int? linkageResume)
        => EmitParts(P(new AwaitCallPart(inv.Expression, inv, linkageResume)),
            linkageResume is int r ? new[] { r } : null, src: inv);

    // Await of a transpiled child: our resume state and frame ride the call as its
    // linkage (a return address), so the child - never re-called, args evaluated
    // once - completes straight into state s{resume} with the result in `__in`.
    // On suspend just propagate the wait: the child registered the task's resume,
    // its own leaf or - having no frame - this linkage (docs/async-lowering/README.md).
    // Exception propagation is emitted only when the whole-program closure says
    // the callee can actually throw - a throw-free await costs no checks.
    private void EmitTranspiledAwait(InvocationExpressionSyntax inv, (List<object> Target, string Op)? store, AwaitKind kind, int resume, int cont, (int T, int F)? branch)
    {
        bool canThrow = _throwAnalysis?.CanThrow(_model.GetSymbolInfo(inv).Symbol as IMethodSymbol) ?? true;
        EmitAwaitCall(inv, resume);
        // A propagate is a body exit: owners received before this await free
        // inside the exception branch, before the frame unwinds (docs/memory.md).
        if (canThrow) EmitParts(P(new AwaitCheckPart(AwaitCheck.ExcInline, resume, OwnedReleasesFor(_curState))));
        EmitParts(P(new AwaitCheckPart(AwaitCheck.SuspendSelfReg, resume)));
        EmitAwaitResult(ResVal.Inline, kind, store, branch, cont, brace: true, awaited: Awaited(inv));

        SwitchTo(resume);
        // the child delivered its completion result (or exception) in __in
        if (canThrow) EmitParts(P(new AwaitCheckPart(AwaitCheck.ExcResume, resume, OwnedReleasesFor(resume))));
        EmitAwaitResult(ResVal.Resume, kind, store, branch, cont, brace: false, awaited: Awaited(inv));
    }
    // Await of an async_once intrinsic (the wait family): a frameless call - the
    // wait subscription goes straight to the TCB, so no frame is involved at all.
    // We are the suspension leaf and register via _drSuspend; the wait outcome
    // arrives inline in __r or, after a suspension, in __in (the scheduler writes
    // TCB.res on wake/timeout). An async_once never yields an exception.
    private void EmitAsyncOnceAwait(InvocationExpressionSyntax inv, (List<object> Target, string Op)? store, AwaitKind kind, int resume, int cont, (int T, int F)? branch)
    {
        EmitAwaitCall(inv, null);
        EmitParts(P(new AwaitCheckPart(AwaitCheck.SuspendRegister, resume)), new[] { resume });
        EmitAwaitResult(ResVal.Inline, kind, store, branch, cont, brace: true, awaited: Awaited(inv));

        SwitchTo(resume);
        EmitAwaitResult(ResVal.Resume, kind, store, branch, cont, brace: false, awaited: Awaited(inv));
    }
    // v2 has no native async ABI: every awaitable is transpiled source, a suspend
    // intrinsic, or an async_once. Anything else is a hole in the program.
    private void EmitNativeAwait(InvocationExpressionSyntax inv, (List<object> Target, string Op)? store, AwaitKind kind, int resume, int cont, (int T, int F)? branch)
    {
        throw new TranspileException(
            $"awaiting a native method '{inv.Expression}' at {inv.GetLocation().GetLineSpan()} is not supported - "
            + "v2 has no native async ABI; awaitables must be transpiled source, a suspend intrinsic, or an [AsyncOnce] wait");
    }
    // Lowers `await Delay/Sleep/Yield(arg)` to a leaf suspend: register the after-
    // state as the direct resume and return the wait result the scheduler
    // understands. The argument (the delay/sleep amount) is evaluated once.
    private void EmitIntrinsicSuspend(InvocationExpressionSyntax inv, string kind)
    {
        int after = NewState();
        _ir.ResumeStates.Add(after);
        RecordRefs(inv, _curState);

        var (result, factory) = AsyncClassifier.SuspendLowering(kind);
        CloseTerm(new DrSuspend(after, P(new WaitPart(result, factory,
            inv.ArgumentList.Arguments.Count > 0 ? inv.ArgumentList.Arguments[0].Expression : null))), src: inv);
        SwitchTo(after);
    }
    private ITypeSymbol? Awaited(InvocationExpressionSyntax inv) => Held.Type((ExpressionSyntax)inv.Parent!, _model);
    // A frame slot is no local: nothing counts a use of it as a use of what the pointer or view it holds leads into.
    private void RequireNoAlias(ExpressionSyntax held)
    {
        if ((Held.IsPointer(held, _model) || ObjectModel.IsView(Held.Type(held, _model)))
            && Views.Named(held, _model, _middleEnd.OwnsReturn).FirstOrDefault() is { } into)
            throw new TranspileException(
                $"`{held}` at {held.GetLocation().GetLineSpan()} leads into `{into.Name}`, which this body holds by value, and is evaluated ahead of an await: "
                + "await into a local first (docs/async-lowering/README.md)");
    }
    // Whatever the frame keeps is asked here: a local, and a value taken into a temp.
    private void RequireNotStacked(string kept, ExpressionSyntax value, ITypeSymbol? type)
    {
        if (Views.Stacked(value, type, _model, _middleEnd.OwnsReturn) is { } stacked)
            throw new TranspileException(
                $"`{kept}` at {value.GetLocation().GetLineSpan()} leads to `{stacked}`, which ends with its part of the async method, and is kept "
                + "past an await: use it ahead of the await, or keep the array in an object (docs/byref.md, views)");
    }

    // Whether a local given a `stackalloc` is a variable beside the array: a view of it, or a pointer that is written to, which an array's name cannot be.
    private bool StandsBeside(VariableDeclaratorSyntax v)
        => v.Initializer?.Value is StackAllocArrayCreationExpressionSyntax && _model.GetDeclaredSymbol(v) is ILocalSymbol local
            && (ObjectModel.IsView(local.Type) || v.FirstAncestorOrSelf<MemberDeclarationSyntax>()!.DescendantNodes().Any(n => (MiddleEnd.Stored(n) ?? n switch
            {
                PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.AddressOfExpression } at => at.Operand,
                ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.RefKeyword or (int)SyntaxKind.OutKeyword } handed => handed.Expression,
                RefExpressionSyntax bound => bound.Expression,
                _ => null,
            }) is { } written && SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(Held.Peeled(written)).Symbol, local)));

    private string NewExprTemp(ExpressionSyntax e)
    {
        RequireNotStacked(e.ToString(), e, Held.Type(e, _model));
        var name = $"__x{_exprTempN++}";
        if (_exprTempDecls.Count < _exprTempN)
        {
            // a constant 0 that becomes an enum is spilled as that enum (CppCodeGenerator.Expr)
            // a `null` has no type but the one its taker gives it
            var type = CppCodeGenerator.ZeroAsEnum(_model, e) ?? Held.Type(e, _model) ?? _model.GetTypeInfo(e).ConvertedType;
            // A collected value is always the pointer (T?): the expression's
            // annotation is nullable flow state (a non-null `C?` reads as `C`)
            // and an allocation's type is the object - the slot maps as T*.
            if (MemberMarkers.IsCollected(type)) type = type!.WithNullableAnnotation(NullableAnnotation.Annotated);
            _exprTempDecls.Add((name, type));
        }
        return name;
    }
    // A suspension point of the lowering: an await, or a [Collected] allocation
    // (docs/gc.md) - the awaitable alloc parks the task when the arena is full.
    private bool ExprContainsAwait(ExpressionSyntax e) => ContainsSuspension(e, _model);
    internal static bool IsCollectedNew(SyntaxNode n, SemanticModel model)
        => n is BaseObjectCreationExpressionSyntax oc && MemberMarkers.IsCollected(model.GetTypeInfo(oc).Type);
    internal static bool ContainsSuspension(SyntaxNode n, SemanticModel model)
        => n is AwaitExpressionSyntax || IsCollectedNew(n, model)
        || n.DescendantNodes(DescendInto).Any(d => d is AwaitExpressionSyntax || IsCollectedNew(d, model));
    // Emit `tmp = rhs;` for a synthesized frame temp as a deferred line: the temp
    // write and the rhs refs are carried structurally.
    private void AssignLive(string tmp, List<object> rhs)
        => EmitParts(P(new AssignLine(P(new SlotPart(tmp, true)), "=", rhs)));

    // Top-level decomposition of a statement/condition expression.
    private List<object> DecomposeTop(ExpressionSyntax e) => P(Decompose(e, awaitsFollow: false));
    //! Lowers an expression that may contain awaits; returns a C++ rvalue (temps +
    //! rendered pure leaves). `awaitsFollow`: a later await exists in the enclosing
    //! decomposition, so an await-free operand must be hoisted to preserve its
    //! pre-suspension value and C#'s left-to-right side-effect order.
    private object Decompose(ExpressionSyntax e, bool awaitsFollow)
    {
        if (!ExprContainsAwait(e))
        {
            // A pure subexpression stays a deferred leaf, TAC-lowered by the backend:
            // state-local temps when its value is consumed in this state, or - when a
            // later await means the value must survive a suspension - a computation in
            // local temps capped by a store into the frame temp.
            RecordRefs(e, _curState);
            // what prints as a value reads nothing and is the same after the await: a C string, which only a literal in its place is, cannot wait in a slot
            if (!awaitsFollow || Valued(e)) return new ExprPart(e, PartMode.Operand);
            // braces are what a native parameter makes of them, which a frame slot is not
            if (Lists.Braced(e, _model))
                throw new TranspileException(
                    $"`{e}` at {e.GetLocation().GetLineSpan()} is evaluated ahead of an await, and a list of values has no storage to wait in: "
                    + "await into a local first (docs/tac-ir.md)");
            RequireNoAlias(e);
            var t0 = NewExprTemp(e);
            AssignLive(t0, P(new ExprPart(e, PartMode.Root)));
            return new SlotPart(t0, false);
        }

        CppCodeGenerator.RequireOperator(e);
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
                return new SlotPart(tmp, false);
            }

            case BaseObjectCreationExpressionSyntax oc when IsCollectedNew(oc, _model):
            {
                // the same temp shape: a collected pointer slot the frame map lists
                var tmp = NewExprTemp(e);
                EmitCollectedNew(oc, AwaitKind.Assign, lhs: null, declLocal: null, storeTemp: tmp);
                return new SlotPart(tmp, false);
            }

            case BinaryExpressionSyntax bin when bin.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression
                                                                or SyntaxKind.CoalesceExpression:
            {
                bool isAnd = bin.IsKind(SyntaxKind.LogicalAndExpression);
                if (awaitsFollow) RequireNoAlias(bin);
                var tmp = NewExprTemp(bin);
                int rightState = NewState(), done = NewState();
                var l = Decompose(bin.Left, awaitsFollow: false);
                AssignLive(tmp, P(l));   // the left result is consumed here
                // && evaluates the right side only when the left is true; || only
                // when false, ?? only when it holds nothing - the short-circuit
                // branches on the left result (a read of the temp)
                CloseTerm(isAnd ? new DrBranch(P(new SlotPart(tmp, false)), rightState, done)
                    : new DrBranch(P(new SlotPart(tmp, false)), done, rightState));
                SwitchTo(rightState);
                var r = Decompose(bin.Right, awaitsFollow: false);
                AssignLive(tmp, P(r));
                Goto(done);
                SwitchTo(done);
                return new SlotPart(tmp, false);
            }

            case ConditionalExpressionSyntax cond:
            {
                if (awaitsFollow) RequireNoAlias(cond);
                var tmp = NewExprTemp(cond);
                int whenTrue = NewState(), whenFalse = NewState(), done = NewState();
                var c = Decompose(cond.Condition, awaitsFollow: false);
                CloseTerm(new DrBranch(P(c), whenTrue, whenFalse));
                SwitchTo(whenTrue);
                AssignLive(tmp, P(Decompose(cond.WhenTrue, awaitsFollow: false)));
                Goto(done);
                SwitchTo(whenFalse);
                AssignLive(tmp, P(Decompose(cond.WhenFalse, awaitsFollow: false)));
                Goto(done);
                SwitchTo(done);
                return new SlotPart(tmp, false);
            }

            // A compound assignment is a store, not a value.
            case BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or CastExpressionSyntax
                when CppCodeGenerator.OperatorOperands(e) is { } operands:
                return new OpVal(e, operands.Select((o, i) =>
                    Decompose(o, awaitsFollow || operands.Skip(i + 1).Any(ExprContainsAwait))).ToList());

            case InvocationExpressionSyntax call:
            {
                // a sync call with awaits among its arguments: hoist each argument
                if (ExprContainsAwait(call.Expression))
                    throw new TranspileException(
                        $"await in the callee of a call is not supported by the expression decomposition at {e.GetLocation().GetLineSpan()}");
                // unless an [Owned] parameter takes it where it stands, it is rendered apart from whatever receives it: past the receipt guard and the release placement
                if (_model.GetSymbolInfo(call).Symbol is IMethodSymbol made && _middleEnd.OwnsReturn(made) && !OwnedContract.IsOwnedArgument(call, _model))
                    throw new TranspileException(
                        $"owned call `{call.Expression}` at {call.GetLocation().GetLineSpan()} suspends among its arguments - "
                        + "not yet supported: evaluate them into locals first (docs/memory.md)");
                var parts = new List<object>();
                var args = call.ArgumentList.Arguments;
                // C# reaches the receiver before the arguments: one another task could change while they wait is held ahead of them
                object? reached = null;
                if (call.Expression is MemberAccessExpressionSyntax { Expression: var receiver } && args.Any(a => ExprContainsAwait(a.Expression))
                    && _model.GetSymbolInfo(call).Symbol is IMethodSymbol called)
                {
                    // an extension that takes its receiver by value copies it where it stands
                    bool copied = !called.IsStatic && (called.ReducedFrom?.Parameters[0] ?? called.ContainingType.ExtensionParameter) is { RefKind: RefKind.None };
                    bool pointer = Held.IsPointer(receiver, _model);
                    if (copied && !pointer || receiver is not BaseExpressionSyntax && !Own(receiver))
                    {
                        if (!copied && !pointer)
                            throw new TranspileException(
                                $"`{call}` at {call.GetLocation().GetLineSpan()} calls through `{receiver}`, which is reached after the await among the "
                                + "arguments where C# reaches it before - reach it through a local of this method");
                        reached = Decompose(receiver, awaitsFollow: true);
                    }
                }
                for (int i = 0; i < args.Count; i++)
                {
                    // the call is made ahead of what follows it: its arguments wait only for each other
                    bool later = args.Skip(i + 1).Any(a => ExprContainsAwait(a.Expression));
                    // a place cannot wait in the frame, where only a copy of its value would: one of the task's own is named when the call is made
                    if (later && args[i].RefKindKeyword.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword)
                    {
                        if (!Own(args[i].Expression))
                            throw new TranspileException(
                                $"argument `{args[i]}` at {args[i].GetLocation().GetLineSpan()} names a place ahead of a suspension in the same "
                                + "statement, where only its value can wait: evaluate what suspends into a local first (docs/tac-ir.md)");
                        parts.Add(new ExprPart(args[i].Expression, PartMode.Operand));
                        continue;
                    }
                    // held, it waits in the frame for a suspension that may fail, and then the callee never takes it
                    if (later && OwnedContract.IsOwnedArgument(args[i].Expression, _model))
                        throw new TranspileException(
                            $"argument `{args[i]}` at {args[i].GetLocation().GetLineSpan()} hands over an owner ahead of a suspension in the same "
                            + "statement - not yet supported: evaluate what suspends into a local first (docs/memory.md)");
                    parts.Add(Decompose(args[i].Expression, later));
                }
                // The callee renders in the final state (after all argument awaits),
                // so a receiver local/parameter must be recorded there or it escapes
                // framing and goes out of scope.
                RecordRefs(call.Expression, _curState);
                foreach (var named in args.Where(a => !a.RefKindKeyword.IsKind(SyntaxKind.None))) RecordRefs(named.Expression, _curState);
                if (!awaitsFollow) return new CallVal(call, parts, reached);
                // C# makes the call before the await that follows it
                RequireNoAlias(call);
                var held = NewExprTemp(call);
                AssignLive(held, P(new CallVal(call, parts, reached)));
                return new SlotPart(held, false);
            }

            default:
                throw new TranspileException(
                    $"await inside a {e.Kind()} is not supported by the expression decomposition at {e.GetLocation().GetLineSpan()}");
        }
    }
    // C# reaches a store's target before it evaluates the value, and the store is printed after the await: what the target's path goes through
    // that could change meanwhile - a pointer, an index - is to be held ahead of it (docs/tac-ir.md, residue 6).
    private List<ExpressionSyntax> Reached(AssignmentExpressionSyntax asg)
    {
        var held = new List<ExpressionSyntax>();
        // the value stores to it, steps it, or hands it out as a `ref` or `out` place
        bool Rewritten(ExpressionSyntax local) => _model.GetSymbolInfo(local).Symbol is { } named
            && asg.Right.DescendantNodes().Any(n => (n is ArgumentSyntax { RefKindKeyword.RawKind: not (int)SyntaxKind.None } place ? place.Expression : MiddleEnd.Stored(n))
                is { } target && SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(target).Symbol, named));
        // nothing changes a constant, or a local of the task's own that the value leaves alone
        bool Stays(ExpressionSyntax index) => _model.GetConstantValue(index).HasValue
            || index.DescendantNodesAndSelf().OfType<ExpressionSyntax>().All(n => MiddleEnd.Stored(n) == null
                && (_model.GetConstantValue(n).HasValue
                    || n is BinaryExpressionSyntax or ParenthesizedExpressionSyntax or CastExpressionSyntax or PrefixUnaryExpressionSyntax or PredefinedTypeSyntax
                    || MiddleEnd.IsOwnLocal(_model.GetSymbolInfo(n).Symbol) && !Rewritten(n)));
        void Through(ExpressionSyntax place)
        {
            while (place is ParenthesizedExpressionSyntax inner) place = inner.Expression;
            var through = place switch
            {
                MemberAccessExpressionSyntax { Expression: not BaseExpressionSyntax } member => member.Expression,
                ElementAccessExpressionSyntax element => element.Expression,
                _ => null,
            };
            if (through == null) return;
            // a place held by value is reached through what holds it
            if (!Held.IsPointer(through, _model)) Through(through);
            else if (!Own(through) || Rewritten(through)) held.Add(through);
            if (place is ElementAccessExpressionSyntax indexed)
                held.AddRange(indexed.ArgumentList.Arguments.Select(a => a.Expression).Where(index => !Stays(index)));
        }
        Through(asg.Left);
        return held;
    }

    // What no other task can change while this one waits: `this`, a local, a parameter, a type, and storage embedded in one of those.
    private bool Own(ExpressionSyntax e) => _model.GetSymbolInfo(e).Symbol switch
    {
        _ when e is ThisExpressionSyntax => true,
        INamedTypeSymbol => true,
        var s when MiddleEnd.IsOwnLocal(s) => true,
        IFieldSymbol f when f.Type.IsValueType || !Held.IsPointer(e, _model) || InlineMembers.CreatedType(f) != null
            => e is not MemberAccessExpressionSyntax through || Own(through.Expression),
        _ => false,
    };

    private object OldValue(AssignmentExpressionSyntax asg)
    {
        // the target prints again for the store, after the await
        if (!CppCodeGenerator.ReachedTwice(asg.Left, _model))
            throw new TranspileException(
                $"`{asg}` at {asg.GetLocation().GetLineSpan()} reads its target before the await and stores into it "
                + "after, so what the target goes through would run twice - bind it to a local first (docs/tac-ir.md)");
        return Decompose(asg.Left, awaitsFollow: true);
    }
    //! Statement forms whose expressions need general decomposition (multiple/nested
    //! awaits). The single-await shapes stay on the optimized store/branch paths.
    private bool TryEmitDecomposedStatement(StatementSyntax stmt)
    {
        switch (stmt)
        {
            case ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax asg }
                when !asg.IsKind(SyntaxKind.CoalesceAssignmentExpression):
            {
                if (ExprContainsAwait(asg.Left)) return false;
                var reached = Reached(asg).Select(part => (part, Decompose(part, awaitsFollow: true))).ToList();
                // C# reads a compound store's target before it evaluates the value: the old one is spilled
                var old = asg.IsKind(SyntaxKind.SimpleAssignmentExpression) || _model.GetSymbolInfo(asg.Left).Symbol is IDiscardSymbol ? null : OldValue(asg);
                var v = Decompose(asg.Right, awaitsFollow: false);
                RecordRefs(asg.Left, _curState, reached.Select(part => part.part).ToList());
                // where the value lands decides what storing it is; a framed identifier under a simple `=` is the write (kill)
                EmitParts(P(new StmtLine(P(new StoreVal(asg, old, v, reached)))));
                return true;
            }

            // C# tests the target before it evaluates the value, and stores after the await whatever the target holds by then
            case ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax asg }:
            {
                if (ExprContainsAwait(asg.Left)) return false;
                int store = NewState(), done = NewState();
                RecordRefs(asg.Left, _curState);
                CloseTerm(new DrBranch(P(new ExprPart(asg.Left, PartMode.Root)), done, store));
                SwitchTo(store);
                // nothing suspends since the test: the target's path is still what was tested
                var reached = Reached(asg).Select(part => (part, Decompose(part, awaitsFollow: true))).ToList();
                var v = Decompose(asg.Right, awaitsFollow: false);
                RecordRefs(asg.Left, _curState, reached.Select(part => part.part).ToList());
                EmitParts(P(new StmtLine(P(new StoreVal(asg, null, v, reached)))));
                Goto(done);
                SwitchTo(done);
                return true;
            }

            case ExpressionStatementSyntax es:
            {
                var v = DecomposeTop(es.Expression);
                EmitParts(P(new StmtLine(v)));
                return true;
            }

            case LocalDeclarationStatementSyntax { Declaration.Variables: [{ Initializer: { } init } vd] } ld:
            {
                MemberMarkers.RejectUsingDeclaration(ld);
                // A pointer `new` whose constructor arguments await lands here (the
                // await-free form, framed or not, is EmitSyncDecl): the object's
                // construction would span a suspension, which materialization does
                // not model, so fail loud (docs/memory.md).
                if (ObjectModel.IsPointer(ld.Declaration.Type, _model) && init.Value is BaseObjectCreationExpressionSyntax nc
                    && _model.GetDeclaredSymbol(vd) is ILocalSymbol { Type.IsReferenceType: true })
                    throw new TranspileException(
                        $"heap `new {Created(ld.Declaration.Type)}` at {nc.GetLocation().GetLineSpan()} has an awaited constructor "
                        + "argument - an allocation whose construction spans a suspension is not supported (docs/memory.md)");
                var v = DecomposeTop(init.Value);
                // braces around temps would hide the declaration from the statements that follow (docs/tac-ir.md, residue 4)
                if (_jumpScope) v = P(v[0] switch { OpVal op => op with { Folded = true }, CallVal made => made with { Folded = true }, var held => held });
                var sym = _model.GetDeclaredSymbol(vd);
                if (sym != null) Add(sym, _curState);
                EmitParts(P(new DeclInitLine(new LocalDeclPart(sym, ld.Declaration.Type, vd.Identifier.Text, Declare: false), v)));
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
            CloseTerm(new DrBranch(c, trueState, falseState));
        }
        else
        {
            RecordRefs(cond, _curState);
            // Root mode TACs the condition at render time - sound for loop
            // conditions too, because in this lowering a loop condition lives in
            // its own state and re-evaluates per iteration (docs/tac-ir.md).
            CloseTerm(new DrBranch(P(new ExprPart(cond, PartMode.Root)), trueState, falseState));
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
    // The single-suspension operand of a statement shape: the awaited call, or
    // a [Collected] allocation (lowered as an await of the alloc, docs/gc.md).
    private ExpressionSyntax? SuspendingOperand(ExpressionSyntax? e) => e switch
    {
        AwaitExpressionSyntax { Expression: InvocationExpressionSyntax inv } => inv,
        BaseObjectCreationExpressionSyntax oc when IsCollectedNew(oc, _model) => oc,
        _ => null,
    };
    private (ExpressionSyntax op, AwaitKind kind, ExpressionSyntax? lhs, ILocalSymbol? declLocal, string storeOp)? GetAwaitShape(StatementSyntax stmt)
    {
        switch (stmt)
        {
            case ExpressionStatementSyntax es when SuspendingOperand(es.Expression) is { } op:
                return (op, AwaitKind.Discard, null, null, "=");

            // a discard has no storage: the statement is its right side
            case ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax { Left: var sink, Right: var kept } }
                when SuspendingOperand(kept) is { } op && _model.GetSymbolInfo(sink).Symbol is IDiscardSymbol:
                return (op, AwaitKind.Discard, null, null, "=");

            case ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax asg } when SuspendingOperand(asg.Right) is { } op:
                // An awaited value can't be stored into a target that itself awaits;
                // let the general decomposition path handle (and reject) it.
                if (ExprContainsAwait(asg.Left)) return null;
                // only into storage does the result land as it arrives: any other store is the store's rule to build (the general path)
                if (CppCodeGenerator.Accessed(asg.Left, _model) != null || CppCodeGenerator.IsEnumArithmetic(_model, asg)) return null;
                // a compound store reads its target before the await; only a local, in the task's own frame, can wait
                if (!asg.IsKind(SyntaxKind.SimpleAssignmentExpression) && !MiddleEnd.IsOwnLocal(_model.GetSymbolInfo(asg.Left).Symbol))
                    return null;
                // `??=` awaits only where its target holds nothing: a branch, not a store
                if (asg.IsKind(SyntaxKind.CoalesceAssignmentExpression)) return null;
                // a shift's count is the store's rule to mask
                if (asg.Kind() is SyntaxKind.LeftShiftAssignmentExpression or SyntaxKind.RightShiftAssignmentExpression) return null;
                // the result lands as it arrives only where nothing of the target's path has to be held ahead of it
                if (Reached(asg).Count > 0) return null;
                return (op, AwaitKind.Assign, asg.Left, null, asg.OperatorToken.Text);

            case LocalDeclarationStatementSyntax { Declaration.Variables: { Count: 1 } vars } ld when SuspendingOperand(vars[0].Initializer?.Value) is { } op:
                MemberMarkers.RejectUsingDeclaration(ld);
                return (op, AwaitKind.Assign, null, _model.GetDeclaredSymbol(vars[0]) as ILocalSymbol, "=");

            case ReturnStatementSyntax { Expression: AwaitExpressionSyntax { Expression: InvocationExpressionSyntax } aw }:
                return (aw.Expression, AwaitKind.Return, null, null, "=");

            default:
                return null;
        }
    }
    private void Add(ISymbol sym, int state)
    {
        if (!_ir.LocalStates.TryGetValue(sym, out var set))
            _ir.LocalStates[sym] = set = new HashSet<int>();
        set.Add(state);
    }
    private void RecordRefs(SyntaxNode node, int state, IReadOnlyCollection<SyntaxNode>? held = null)
    {
        foreach (var id in Printed(node, held, n => !Valued(n)).OfType<IdentifierNameSyntax>().Where(id => !Valued(id)))
        {
            var sym = _model.GetSymbolInfo(id).Symbol;
            if (!Slotted(sym)) continue;
            Add(sym!, state);
            // where an alias is used, the locals it leads into are
            if (sym is ILocalSymbol)
                foreach (var named in Views.Named(id, _model, _middleEnd.OwnsReturn)) Add(named, state);
        }
        foreach (var d in node.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>())
            if (_model.GetDeclaredSymbol(d) is ILocalSymbol ds && Slotted(ds))
                Add(ds, state);
    }
    // Awaits/returns inside a nested lambda or local function belong to that body,
    // not to the enclosing async method - the walk must stop at those boundaries.
    private static bool DescendInto(SyntaxNode n)
        => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax);
    internal static bool StatementContainsAwait(StatementSyntax stmt, SemanticModel model)
        => stmt.DescendantNodes(DescendInto).Any(d => d is AwaitExpressionSyntax || IsCollectedNew(d, model));

    // The nearest enclosing loop/switch decides what break/continue bind to;
    // state-lowered means that construct contains a suspension.
    internal static bool BindsToLoweredLoop(StatementSyntax stmt, SemanticModel model)
    {
        foreach (var anc in stmt.Ancestors())
        {
            switch (anc)
            {
                case SwitchStatementSyntax sw when stmt is BreakStatementSyntax:
                    return false;   // binds to the switch (never lowered)
                case var loop when IsLoop(loop):
                    return BodyIrBuilder.StatementContainsAwait((StatementSyntax)anc, model);
                case MethodDeclarationSyntax:
                    return false;
            }
        }
        return false;
    }
}
