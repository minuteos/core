using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace MinuteOS.Transpiler;

/// <summary>
/// Shared C++ expression speller: the TAC expression layer (docs/tac-ir.md M3)
/// and the leaf-statement render the IR print path calls back into. No body of
/// any kind flows through this class - bodies build in BodyIrBuilder and print
/// from their IR (docs/transpiler-architecture.md "One path"). The state-machine
/// lowering subclasses this and injects its behavior through the virtual hooks
/// (TranslateIdentifier, GenerateBreak/GenerateContinue, WriteLine).
/// </summary>
class CppCodeGenerator
{
    protected readonly CppTypeMapper _typeMapper;
    protected readonly SemanticModel _model;
    protected readonly StringBuilder _sb = new();
    protected int _indent;

    // True while emitting a free function (a friend operator), where member lookup
    // does not apply, so bare references to the type's static members are qualified.
    protected bool _inFreeFunction;

    // #line directives map compiler diagnostics (and debugger stepping) back to the
    // original C# source. Consecutive duplicates are suppressed.
    protected readonly bool _lineDirectives;
    private (string file, int line) _lastDirective;
    protected int _tempN;   // TAC plain-local temp counter, reset per body

    public CppCodeGenerator(CppTypeMapper typeMapper, SemanticModel model, bool lineDirectives = true)
    {
        _typeMapper = typeMapper;
        _model = model;
        _lineDirectives = lineDirectives;
    }

    /// <summary>Emits a #line directive pointing at the C# node's source position.
    /// Consecutive duplicates are suppressed unless <paramref name="force"/> is set -
    /// debug-line splitting puts several primitives on one C# line, and the compiler
    /// auto-increments the line per physical line, so each primitive must re-assert it.</summary>
    protected void EmitLineDirective(SyntaxNode node, bool force = false)
    {
        if (!_lineDirectives) return;
        var span = node.GetLocation().GetLineSpan();
        if (span.Path is not { Length: > 0 } file) return;
        var line = span.StartLinePosition.Line + 1;
        if (!force && (file, line) == _lastDirective) return;
        _lastDirective = (file, line);
        WriteDirective($"#line {line} \"{file.Replace("\\", "/")}\"");
    }

    protected void ResetLineDirective() => _lastDirective = default;

    /// <summary>The #line dedup state, exposed so a body's build and print
    /// passes can run with member emission between them and the print still
    /// resumes the dedup exactly where the build left it.</summary>
    protected (string file, int line) DirectiveState
    {
        get => _lastDirective;
        set => _lastDirective = value;
    }

    // Directives are emitted unindented; the async generator reroutes to state sinks.
    protected virtual void WriteDirective(string line) => _sb.AppendLine(line);

    public string RenderExpression(ExpressionSyntax expr, IParameterSymbol? receiver = null)
    {
        _receiver = receiver;
        var result = TranslateExpression(expr);
        _receiver = null;
        return result;
    }

    /// <summary>An expression in which the model binds no name: each name given is printed as it is said to be.</summary>
    public string RenderExpression(ExpressionSyntax expr, IEnumerable<(ExpressionSyntax Name, string Said)> names)
        => Waiting([.. names.Select(n => (n.Name, (CppExpr)Atom(n.Said)))], () => Expr(expr)).Print();


    /// <summary>The receiver parameter of an extension method being lowered to a
    /// subclass member: it behaves exactly like C++ `this`.</summary>
    protected IParameterSymbol? _receiver;
    // Split-state async bodies run in static frame functions: an implicit-this
    // member reference must go through the captured object ("__self").
    protected string? _asyncSelf;

    protected bool IsReceiver(ExpressionSyntax e)
        => _receiver != null && e is IdentifierNameSyntax id
        && SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(id).Symbol, _receiver);

    /// <summary>Forms a declarator: function-pointer types splice the name into
    /// the (*) slot, everything else is `type name`.</summary>
    internal static string Declare(string type, string name)
        => type.Contains("(*)") ? type.Replace("(*)", $"(*{name})") : $"{type} {name}";

    // The id of the dissolved switch currently being printed - the top of the
    // stack; 0 outside any switch (a scratch render of a lone goto-case).
    private int CurrentSwitchId => _switchIds.Count > 0 ? _switchIds.Peek() : 0;
    protected readonly Stack<int> _switchIds = new();   // enclosing dissolved switches, print-side
    protected int _switchN;                             // per-body switch counter, reset per body

    // The __case_* label a goto-case (or its targeted section) names. The switch
    // id keeps labels distinct when several dissolved switches in one function
    // share a case value; the SEMANTIC constant (not source text) makes a
    // section label and its goto agree though they may spell the value
    // differently (`case 0x0A:` and `goto case 10;` -> one label, not two).
    protected string CaseGotoLabel(ExpressionSyntax caseValue)
        => $"__case_{CurrentSwitchId}_{Sanitize(BodyIrBuilder.CaseKey(caseValue, _model).Replace('-', 'n'))}";
    protected string DefaultGotoLabel() => $"__case_{CurrentSwitchId}_default";
    private static string Sanitize(string s) => new(s.Where(char.IsLetterOrDigit).ToArray());

    /// <summary>Resolves a type syntax to its symbol and maps it to C++.</summary>
    protected string MapType(TypeSyntax syntax)
    {
        // T? on a user class is a pointer (T*); object/string carry their own null
        // representation (void*/Span), so the annotation adds no extra pointer.
        if (syntax is NullableTypeSyntax n && _model.GetTypeInfo(n.ElementType).Type is { IsReferenceType: true, SpecialType: SpecialType.None } pointee)
            return ObjectModel.IsPointer(pointee) ? MapType(n.ElementType) : MapType(n.ElementType) + "*";
        if (syntax is ScopedTypeSyntax scoped) return MapType(scoped.Type);
        if (syntax is RefTypeSyntax r)
            return MapType(r.Type) + "&";
        var symbol = _model.GetTypeInfo(syntax).Type;
        if (symbol == null || symbol is IErrorTypeSymbol)
            throw new TranspileException(
                $"Could not resolve type '{syntax}' at {syntax.GetLocation().GetLineSpan()}");
        return _typeMapper.MapType(_typeMapper.Written(syntax, symbol));
    }

    protected string MapObject(TypeSyntax syntax) => _typeMapper.MapObject(_typeMapper.Written(syntax, _model.GetTypeInfo(syntax).Type!));

    // ===== statements =====

    // The render of a deferred atom (docs/transpiler-architecture.md "One
    // path") - always a leaf: every compound or straight-line statement
    // dissolves into the IR in the walk or is rejected loud there, so only
    // the jump leaves the walk keeps as opaque syntax arrive here.
    protected void GenerateStatement(StatementSyntax stmt)
    {
        EmitLineDirective(stmt);
        switch (stmt)
        {
            case GotoStatementSyntax g when g.IsKind(SyntaxKind.GotoCaseStatement):
                NoteBackedge();
                WriteLine($"goto {CaseGotoLabel(g.Expression!)};");
                break;

            case GotoStatementSyntax g when g.IsKind(SyntaxKind.GotoDefaultStatement):
                NoteBackedge();
                WriteLine($"goto {DefaultGotoLabel()};");
                break;

            case BreakStatementSyntax brk:
                GenerateBreak(brk);
                break;

            case ContinueStatementSyntax cont:
                GenerateContinue(cont);
                break;

            default:
                // Silently commenting a statement out produces code that compiles
                // and misbehaves (a dropped do-while cost a debugging session).
                throw new TranspileException(
                    $"Unsupported statement '{stmt.Kind()}' at {stmt.GetLocation().GetLineSpan()}");
        }
    }

    // Called when a goto-case is rendered in the deferred-atom leaf path; the
    // conditional-execution / backedge facts a frame write needs are recorded at
    // build time (BodyIrBuilder), so the print-side hook is now a no-op.
    protected virtual void NoteBackedge() { }

    protected virtual void GenerateBreak(BreakStatementSyntax stmt) => WriteLine("break;");

    // Inside a rewritten do-while body, `continue` must land on the tail
    // condition - it rewrites to a jump onto its synthesized label. Every other
    // enclosing loop pushed null, so plain `continue` stays plain.
    protected virtual void GenerateContinue(ContinueStatementSyntax stmt)
    {
        if (_continueRewrite.Count > 0 && _continueRewrite.Peek() is string label)
        {
            _continued.Add(label);
            WriteLine($"goto {label};");
        }
        else WriteLine("continue;");
    }

    // The continue target of each enclosing loop: a rewritten do-while's tail
    // label, null where plain `continue` is correct. The async block printer
    // pushes around its folded loop chains for the same binding.
    protected readonly Stack<string?> _continueRewrite = new();
    // the labels a `continue` went to: one nothing goes to is not written, for `-Wall` questions it
    protected readonly HashSet<string> _continued = new();
    protected int _condLabelN;   // synthesized-label counter, reset per body

    // ===== expressions =====

    // TAC lowering of an expression: build typed instructions (docs/tac-ir.md M3 -
    // the splitter builds, printing is a separate display decision), in C# evaluation
    // order (docs/tac-ir.md, "Evaluation order"). A linear step prints
    // immediately as a debug-mapped temp; a branch diamond's arms are
    // captured unprinted and the printer folds the diamond back into its source
    // operator (or prints the explicit branch when folding could re-evaluate).
    protected CppExpr SplitExpr(ExpressionSyntax e) => TacIr.Expr(SplitVal(e, operand: false), TacIr.NoDefs);

    /// <summary>Operand-position TAC lowering, as the node the parent operator embeds.</summary>
    protected CppExpr SplitOperandExpr(ExpressionSyntax e) => TacIr.Expr(SplitVal(e, operand: true), TacIr.NoDefs);

    // While building a diamond arm, steps are captured here instead of printing -
    // they run conditionally, so they must not print at statement scope.
    private List<TacInstr>? _tacCapture;

    // `after`: what evaluating the operands that follow this one does - an operand that must not wait for them is taken here.
    // `place`: the operand is wanted for the storage it names, not for the value there.
    private TacVal SplitVal(ExpressionSyntax e, bool operand, Evaluation? after = null, bool place = false)
    {
        after ??= Evaluation.Nothing;
        if (_waited.Contains(e)) return new TacLeaf(_anchored[e]);
        // A compile-time-constant subexpression has no runtime step to observe, and
        // splitting it only perturbs the backend - fold it whole.
        if (_model.GetConstantValue(e).HasValue) return new TacLeaf(Expr(e));
        TacVal v;
        // evaluated by a step of its own, into a value nothing later can change
        bool settled = true;
        // Statement-level splitting propagates only into an invocation (its arguments may
        // split - SplitExpr is statement-level by contract) and into an assignment through a
        // setter, whose value is taken ahead of the call; any other leaf renders with
        // splitting off, so a lambda body can never have computation hoisted out to statement scope.
        TacVal Whole()
        {
            var save = _stmtSplit;
            _stmtSplit = e is InvocationExpressionSyntax
                || e is AssignmentExpressionSyntax set && Accessed(set.Left, _model) is { } through && CppHeaderGenerator.GetOnlyBacking(through) == null;
            var whole = Expr(e);
            _stmtSplit = save;
            settled = false;
            return new TacLeaf(whole);
        }
        switch (e)
        {
            case ParenthesizedExpressionSyntax p:
                return SplitVal(p.Expression, operand, after, place);
            case BinaryExpressionSyntax b when IsSplittableBinary(b):
            case PrefixUnaryExpressionSyntax u when u.Kind() is SyntaxKind.UnaryMinusExpression
                    or SyntaxKind.UnaryPlusExpression or SyntaxKind.BitwiseNotExpression
                    or SyntaxKind.LogicalNotExpression:
            case CastExpressionSyntax:
            {
                var operands = OperatorOperands(e)!;
                var values = operands.Select((o, i) => SplitVal(o, operand: true, i + 1 < operands.Count ? EvaluationOf(operands[i + 1]) : null)).ToList();
                v = EmitStep(new TacOp(_tempN++, values, built => Operator(e, built), e));
                break;
            }
            // Short-circuit and conditional expressions become branch diamonds:
            // the conditionally-evaluated side is captured as an arm, so control
            // flow never hides inside an instruction. Whether the diamond prints
            // as its source operator or as an explicit branch is the printer's
            // call (folding is a display decision - docs/tac-ir.md M3).
            case BinaryExpressionSyntax sc when sc.Kind() is SyntaxKind.LogicalAndExpression
                    or SyntaxKind.LogicalOrExpression:
            {
                bool isAnd = sc.IsKind(SyntaxKind.LogicalAndExpression);
                var left = CaptureArm(sc.Left);
                int dst = _tempN++;
                var arm = CaptureArm(sc.Right);
                v = EmitCond(new TacCond(dst, isAnd ? TacShape.And : TacShape.Or, "bool",
                    left.Steps, left.Value, arm, null, OrderMatters(sc), sc));
                settled = v is TacTemp && _tacCapture == null;
                break;
            }
            case BinaryExpressionSyntax co when co.IsKind(SyntaxKind.CoalesceExpression):
            {
                var left = CaptureArm(co.Left);
                int dst = _tempN++;
                var arm = CaptureArm(co.Right);
                v = EmitCond(new TacCond(dst, TacShape.Coalesce, ExprCppType(co),
                    left.Steps, left.Value, arm, null, OrderMatters(co), co));
                settled = v is TacTemp && _tacCapture == null;
                break;
            }
            case ConditionalExpressionSyntax ce:
            {
                var cond = CaptureArm(ce.Condition);
                int dst = _tempN++;
                var whenTrue = CaptureArm(ce.WhenTrue, ArmType(ce));
                var whenFalse = CaptureArm(ce.WhenFalse);
                v = EmitCond(new TacCond(dst, TacShape.Conditional, ExprCppType(ce),
                    cond.Steps, cond.Value, whenTrue, whenFalse, OrderMatters(ce), ce));
                settled = v is TacTemp && _tacCapture == null;
                break;
            }
            // An operand-position call is its own instruction (a potential
            // ownership-transfer point - docs/tac-ir.md), built structured -
            // a callee plus typed argument values - so its argument steps stay
            // visible to the printer's fold. Only a transpiled callee: a
            // native-mapped one may be a macro whose argument/evaluation
            // semantics hoisting changes, and the intrinsic surfaces (Ptr/Va/
            // Unsafe/KernelTask) have their own renderings.
            case InvocationExpressionSyntax hi when operand && IsHoistableCall(hi)
                && (_model.GetSymbolInfo(hi).Symbol as IMethodSymbol)?.ContainingType.ToDisplayString()
                    is not ("MinuteOS.Ptr" or "MinuteOS.Va" or "MinuteOS.KernelTask"
                        or "System.Runtime.CompilerServices.Unsafe"):
            {
                CheckOwnedReceipt(hi);
                var arguments = hi.ArgumentList.Arguments;
                CppExpr callee;
                var operands = new List<TacVal>();
                using (AnchorCallee(hi))
                {
                    callee = Callee(hi);
                    if (ExtensionReceiver(hi) is { } receiver) operands.Add(new TacLeaf(Unsplit(receiver)));
                }
                var lead = operands.Count;
                for (int ai = 0; ai < arguments.Count; ai++)
                    operands.Add(SplitArgument(arguments[ai], Following(arguments, ai)));
                v = EmitStep(new TacCall(_tempN++, callee, operands, (at, value) => at < lead ? value : Given(hi, at - lead, value), hi));
                var sym = _model.GetSymbolInfo(hi).Symbol as IMethodSymbol;
                // a ref it hands out is storage, not a value
                settled = place || sym?.RefKind is null or RefKind.None;
                break;
            }
            // A creation is built where it stands - a temporary dies with its
            // statement, an owner is born into its target - but its arguments split
            // (CreationArguments). Not in an arm: the fold cannot see those temps.
            case BaseObjectCreationExpressionSyntax oc when _tacCapture == null:
            {
                // Built ahead of what follows it, a temporary is one no longer: it is a
                // local of the statement's block, passed by its address.
                bool ahead = Conflict(EvaluationOf(oc), after) && IsBorrowedTemporary(oc);
                if (ahead) RejectKeptThis(oc);
                var (save, outer) = (_stmtSplit, _splitCreation);
                (_stmtSplit, _splitCreation) = (false, oc);
                var built = ahead ? Constructed(oc) : Expr(oc);
                (_stmtSplit, _splitCreation) = (save, outer);
                if (ahead) return new TacLeaf(new CppUnary("&", Taken(built, place: false, oc)));
                v = new TacLeaf(built);
                settled = false;
                break;
            }
            // a block local of the arm would die before the statement that borrowed it ends
            case BaseObjectCreationExpressionSyntax inArm when Conflict(EvaluationOf(e), after) && IsBorrowedTemporary(inArm):
                throw new TranspileException(
                    $"`{e}` at {e.GetLocation().GetLineSpan()} is a temporary built in a conditional arm, ahead of "
                    + "operands evaluated after it - construct it into a local first (docs/tac-ir.md)");
            case MemberAccessExpressionSyntax or ElementAccessExpressionSyntax:
            {
                using var anchors = Anchor(e, after, whole: false);
                v = Whole();
                break;
            }
            default:
                v = Whole();
                break;
        }
        if (settled || !Conflict(EvaluationOf(e), after)) return v;
        // a temp says no type: what it takes has to
        return EmitStep(new TacTake(_tempN++, v is TacLeaf { E: CppBraces } ? new TacLeaf(Typed(e)) : v, place || IsObject(e), e));
    }

    // The kind of a class or struct an expression holds by value, not through a pointer (T?).
    private TypeKind? HeldByValue(ExpressionSyntax e)
        => !IsPointerReceiver(e) && _model.GetTypeInfo(e).Type is { SpecialType: SpecialType.None, TypeKind: TypeKind.Class or TypeKind.Struct } held
            ? held.TypeKind : null;

    // An object is passed on as itself, so taking it copies nothing; one being built is not held yet.
    private bool IsObject(ExpressionSyntax e) => e is not BaseObjectCreationExpressionSyntax && HeldByValue(e) == TypeKind.Class;

    private CppExpr Taken(CppExpr value, bool place, ExpressionSyntax source)
        => TacIr.Expr(EmitStep(new TacTake(_tempN++, new TacLeaf(value), place, source)), TacIr.NoDefs);

    // Only a by-value argument may split - ref/out needs the lvalue, with its path anchored.
    private TacVal SplitArgument(ArgumentSyntax a, Evaluation after)
    {
        if (a.RefKindKeyword.IsKind(SyntaxKind.None)) return SplitVal(a.Expression, operand: true, after);
        using var anchors = Anchor(a.Expression, after);
        return new TacLeaf(Expr(a.Expression));
    }

    // ===== Evaluation order (docs/tac-ir.md) =====

    // Ordered by strength: Conflict and EvaluationOf compare the levels.
    private enum Effect { None, Reads, Runs }

    // What evaluating an expression can do to the operands around it, or learn from them, and the locals it reads and writes.
    private sealed record Evaluation(Effect Effect, HashSet<ISymbol> LocalsRead, HashSet<ISymbol> LocalsWritten)
    {
        public static readonly Evaluation Nothing = new(Effect.None, [], []);
        public Evaluation And(Evaluation other) => new(Effect > other.Effect ? Effect : other.Effect,
            [.. LocalsRead, .. other.LocalsRead], [.. LocalsWritten, .. other.LocalsWritten]);
    }

    private readonly Dictionary<SyntaxNode, Evaluation> _evaluations = new();
    private readonly Dictionary<SyntaxNode, HashSet<ISymbol>> _exposed = new();

    private Evaluation EvaluationOf(ExpressionSyntax e)
    {
        // what waits in the frame reads as itself only while it stands in: nothing of it is remembered
        if (_waited.Count > 0) return _waited.Contains(e) ? Evaluation.Nothing : Evaluate(e);
        if (_evaluations.TryGetValue(e, out var known)) return known;
        return _evaluations[e] = Evaluate(e);
    }

    private Evaluation Evaluate(ExpressionSyntax e)
    {
        if (_model.GetConstantValue(e).HasValue) return Evaluation.Nothing;
        var (effect, read, written) = (Effect.None, new HashSet<ISymbol>(SymbolEqualityComparer.Default), new HashSet<ISymbol>(SymbolEqualityComparer.Default));
        void Does(Effect one) { if (one > effect) effect = one; }
        HashSet<ISymbol>? exposed = null;
        bool Private(ISymbol? s) => MiddleEnd.IsOwnLocal(s) && !(exposed ??= Exposed(e)).Contains(s!);
        foreach (var n in e.DescendantNodesAndSelf(Evaluated).OfType<ExpressionSyntax>().Where(Evaluated))
        {
            if (n is AwaitExpressionSyntax) Does(Effect.Runs);
            if (MiddleEnd.Stored(n) is { } target)
            {
                if (_model.GetSymbolInfo(target).Symbol is { } stored && Private(stored)) written.Add(stored);
                else Does(Effect.Runs);
            }
            foreach (var callee in MiddleEnd.Calls(n, _model))
                Does(QuietOracle?.Invoke(callee) == true ? Effect.Reads : Effect.Runs);
            var symbol = _model.GetSymbolInfo(n).Symbol;
            if (Private(symbol)) read.Add(symbol!);
            else if (symbol is IPropertySymbol or IFieldSymbol { IsConst: false } or IEventSymbol or ILocalSymbol or IParameterSymbol
                || symbol == null && (n is ElementAccessExpressionSyntax || n.IsKind(SyntaxKind.PointerIndirectionExpression)))
                Does(Effect.Reads);
        }
        return new Evaluation(effect, read, written);
    }

    // A lambda's body runs when it is called, not where it is written; what waits in the frame was evaluated ahead.
    private bool Evaluated(SyntaxNode n) => n is not AnonymousFunctionExpressionSyntax && !(n is ExpressionSyntax held && _waited.Contains(held));

    // The locals of a member that code elsewhere can reach.
    private HashSet<ISymbol> Exposed(SyntaxNode within)
    {
        var member = within.AncestorsAndSelf().OfType<MemberDeclarationSyntax>().First();
        if (_exposed.TryGetValue(member, out var known)) return known;
        bool HandsOut(SyntaxNode a) => a is RefExpressionSyntax
            or ArgumentSyntax { RefKindKeyword.RawKind: not (int)SyntaxKind.None } || a.IsKind(SyntaxKind.AddressOfExpression);
        // a receiver that is copied hands out nothing
        bool ReachedInPlace(IdentifierNameSyntax id) => HeldByValue(id) == TypeKind.Struct
            && (id.Parent is MemberAccessExpressionSyntax ma && ma.Expression == id
                    && !(ma.Parent is InvocationExpressionSyntax call && CopiedReceiver(call) == id)
                || id.Parent is ElementAccessExpressionSyntax ea && ea.Expression == id);
        return _exposed[member] = new HashSet<ISymbol>(member.DescendantNodes().OfType<IdentifierNameSyntax>()
            .Where(id => ReachedInPlace(id) || id.Ancestors().TakeWhile(a => a != member).Any(HandsOut))
            .Select(id => _model.GetSymbolInfo(id).Symbol).Where(MiddleEnd.IsOwnLocal)!, SymbolEqualityComparer.Default);
    }

    // A `ref` argument names a place: only reaching it is evaluated where the argument stands.
    private Evaluation EvaluationOf(ArgumentSyntax a)
        => a.RefKindKeyword.IsKind(SyntaxKind.None) ? EvaluationOf(a.Expression) : Reach(a.Expression);

    // What naming a place evaluates: what its path goes through, down to the objects held by value on it.
    private Evaluation Reach(ExpressionSyntax place)
    {
        while (place is ParenthesizedExpressionSyntax or RefExpressionSyntax)
            place = (place as ParenthesizedExpressionSyntax)?.Expression ?? ((RefExpressionSyntax)place).Expression;
        return place switch
        {
            ConditionalExpressionSyntax chosen => EvaluationOf(chosen.Condition).And(Reach(chosen.WhenTrue)).And(Reach(chosen.WhenFalse)),
            _ when HandedOut(place) => EvaluationOf(place),
            MemberAccessExpressionSyntax ma => IsPlace(ma.Expression) ? Reach(ma.Expression) : EvaluationOf(ma.Expression),
            ElementAccessExpressionSyntax ea => Together(ea.ArgumentList.Arguments.Select(EvaluationOf).Prepend(EvaluationOf(ea.Expression))),
            _ => Evaluation.Nothing,
        };
    }

    // A place the program's code hands out - by a call, a choice, a property or an indexer that returns by reference - is reached by running it.
    private bool HandedOut(ExpressionSyntax place) => place is InvocationExpressionSyntax or ConditionalExpressionSyntax
        || _model.GetSymbolInfo(place).Symbol is IPropertySymbol { RefKind: not RefKind.None, DeclaringSyntaxReferences.Length: > 0 } handed
            && !ObjectModel.Native(handed.ContainingType);

    // An object held by value where it is declared is a place itself, never a value to take.
    private bool IsPlace(ExpressionSyntax part)
    {
        var symbol = _model.GetSymbolInfo(part).Symbol;
        return HeldByValue(part) != null
            && (symbol is IFieldSymbol or ILocalSymbol or IParameterSymbol || part is ElementAccessExpressionSyntax && symbol == null);
    }

    private static Evaluation Together(IEnumerable<Evaluation> all)
        => all.Aggregate(Evaluation.Nothing, (sum, one) => sum.And(one));

    private Evaluation Following(SeparatedSyntaxList<ArgumentSyntax> arguments, int i)
        => Together(arguments.Skip(i + 1).Select(EvaluationOf));

    // Whether two operands could tell which of them was evaluated first.
    private static bool Conflict(Evaluation a, Evaluation b)
        => (a.Effect == Effect.Runs && b.Effect != Effect.None) || (b.Effect == Effect.Runs && a.Effect != Effect.None)
        || a.LocalsWritten.Overlaps(b.LocalsRead) || a.LocalsWritten.Overlaps(b.LocalsWritten) || a.LocalsRead.Overlaps(b.LocalsWritten);

    private bool Unordered(SeparatedSyntaxList<ArgumentSyntax> arguments)
        => Enumerable.Range(0, arguments.Count).Any(i => Conflict(EvaluationOf(arguments[i]), Following(arguments, i)));

    // Whether a node, printed as it stands, relies on an order C++ leaves open among its own operands.
    private bool OperandsUnordered(SyntaxNode n) => n switch
    {
        InvocationExpressionSyntax i => Unordered(i.ArgumentList.Arguments)
            // an extension's receiver, or a mapped method's, prints as its first argument
            || ExtensionReceiver(i) != null
                && Conflict(CopiedReceiver(i) is { } copied ? EvaluationOf(copied) : Reach(i.Expression), Following(i.ArgumentList.Arguments, -1)),
        BaseObjectCreationExpressionSyntax { ArgumentList: { } list } => Unordered(list.Arguments),
        ConstructorInitializerSyntax chained => Unordered(chained.ArgumentList.Arguments),
        // C++17 sequences a shift's operands, left first
        BinaryExpressionSyntax b when IsSplittableBinary(b) && !b.IsKind(SyntaxKind.LeftShiftExpression)
            && !b.IsKind(SyntaxKind.RightShiftExpression) => Conflict(EvaluationOf(b.Left), EvaluationOf(b.Right)),
        // C++ evaluates the value first; an arithmetic compound assignment reads its target as well
        AssignmentExpressionSyntax a => Conflict(a.Kind() is SyntaxKind.SimpleAssignmentExpression or SyntaxKind.CoalesceAssignmentExpression
            ? Reach(a.Left) : EvaluationOf(a.Left), EvaluationOf(a.Right)),
        _ => false,
    };

    // Whether an expression, printed as one C++ expression, relies on an order C++ leaves open.
    internal bool OrderMatters(ExpressionSyntax e)
        => !_model.GetConstantValue(e).HasValue
        && e.DescendantNodesAndSelf(Evaluated).Where(Evaluated).Any(OperandsUnordered);

    // For a node about to print as it stands: nothing can take its operands into temps.
    internal void RequireOrder(SyntaxNode printed)
    {
        if (OperandsUnordered(printed)) throw NoOrder(printed);
    }

    // For operands about to print side by side in one C++ expression.
    private static void RequireOrder(SyntaxNode printed, IReadOnlyList<Evaluation> operands)
    {
        if (Enumerable.Range(0, operands.Count).Any(i => Conflict(operands[i], Together(operands.Skip(i + 1)))))
            throw NoOrder(printed);
    }

    private static TranspileException NoOrder(SyntaxNode printed)
        => new($"`{printed}` at {printed.GetLocation().GetLineSpan()} evaluates its operands in an order C++ does not promise, "
            + "and nothing here can take them into temps - evaluate them into locals first (docs/tac-ir.md)");

    // Parts of access paths already evaluated into temps: their rendering is the temp.
    private readonly Dictionary<ExpressionSyntax, CppExpr> _anchored = new();

    // Anchored operands that wait in a frame, where nothing later can change them (Waiting).
    private readonly HashSet<ExpressionSyntax> _waited = new();

    /// <summary>Prints around the operands a decomposition already holds: each stands in for its syntax, and the rest keeps its order.</summary>
    protected CppExpr Waiting(IReadOnlyList<(ExpressionSyntax Operand, CppExpr Held)> held, Func<CppExpr> print)
    {
        foreach (var (operand, value) in held)
        {
            _anchored[operand] = value;
            _waited.Add(operand);
        }
        try { return print(); }
        finally
        {
            foreach (var (operand, _) in held)
            {
                _anchored.Remove(operand);
                _waited.Remove(operand);
            }
        }
    }

    private sealed class Anchors(Dictionary<ExpressionSyntax, CppExpr> anchored) : List<ExpressionSyntax>, IDisposable
    {
        public void Dispose() { foreach (var part in this) anchored.Remove(part); }
    }

    // C# reaches a call's receiver before its arguments, which split ahead of the call.
    protected IDisposable AnchorCallee(InvocationExpressionSyntax call)
    {
        var after = Following(call.ArgumentList.Arguments, -1);
        if (CopiedReceiver(call) is not { } copied) return Anchor(call.Expression, after);
        _anchored[copied] = TacIr.Expr(SplitVal(copied, operand: true, after), TacIr.NoDefs);
        return new Anchors(_anchored) { copied };
    }

    // The receiver of an extension whose `this` takes a struct by value: C# copies it where it stands, ahead of the arguments.
    private ExpressionSyntax? CopiedReceiver(InvocationExpressionSyntax call)
        => call.Expression is MemberAccessExpressionSyntax { Expression: var receiver } && HeldByValue(receiver) == TypeKind.Struct
            && _model.GetSymbolInfo(call).Symbol is IMethodSymbol { IsStatic: false } m
            && (m.ReducedFrom?.Parameters[0] ?? m.ContainingType.ExtensionParameter) is { RefKind: RefKind.None } ? receiver : null;

    // Takes, ahead of `after`, the parts of the path to `access` that must not wait; their temps stand in until disposed.
    // `whole`: `access` is wanted as the place it names, so one that is handed out is taken too.
    private Anchors Anchor(ExpressionSyntax access, Evaluation after, bool whole = true)
    {
        var anchors = new Anchors(_anchored);
        void Through(ExpressionSyntax part, Evaluation after)
        {
            while (part is ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression })
                part = part is ParenthesizedExpressionSyntax p ? p.Expression : ((PostfixUnaryExpressionSyntax)part).Operand;
            var symbol = _model.GetSymbolInfo(part).Symbol;
            if (part is ThisExpressionSyntax or BaseExpressionSyntax || symbol is INamespaceOrTypeSymbol) return;
            if (IsPlace(part))
            {
                Place(part, after);
                return;
            }
            if (!Conflict(EvaluationOf(part), after) && !OrderMatters(part)) return;
            _anchored[part] = TacIr.Expr(SplitVal(part, operand: true, after, place: HeldByValue(part) != null), TacIr.NoDefs);
            anchors.Add(part);
        }
        void Place(ExpressionSyntax place, Evaluation after)
        {
            bool held = whole && HandedOut(place) && (Conflict(Reach(place), after) || OrderMatters(place));
            if (held && place is InvocationExpressionSyntax)
            {
                _anchored[place] = TacIr.Expr(SplitVal(place, operand: true, after, place: true), TacIr.NoDefs);
                anchors.Add(place);
                return;
            }
            switch (place)
            {
                case ParenthesizedExpressionSyntax p:
                    Place(p.Expression, after);
                    break;
                case MemberAccessExpressionSyntax ma:
                    Through(ma.Expression, after);
                    break;
                case ElementAccessExpressionSyntax ea:
                    var indices = ea.ArgumentList.Arguments;
                    Through(ea.Expression, after.And(Following(indices, -1)));
                    for (int i = 0; i < indices.Count; i++)
                        Through(indices[i].Expression, after.And(Following(indices, i)));
                    break;
            }
            // once its path is reached, a getter that hands out a place runs or the choice is made, and the place is held by reference
            if (held)
            {
                // an arm runs only when chosen: nothing of it is taken ahead
                var save = _stmtSplit;
                _stmtSplit = false;
                _anchored[place] = Taken(Expr(place), place: true, place);
                _stmtSplit = save;
                anchors.Add(place);
            }
        }
        Place(access, after);
        return anchors;
    }

    private TacVal EmitStep(TacInstr i)
    {
        if (_tacCapture != null) _tacCapture.Add(i);
        else PrintStep(i, TacIr.NoDefs);
        return new TacTemp(i.Dst);
    }

    private TacVal EmitCond(TacCond c)
    {
        if (_tacCapture != null) { _tacCapture.Add(c); return new TacTemp(c.Dst); }
        if (TacIr.Foldable(c)) return new TacLeaf(TacIr.Fold(c, TacIr.NoDefs));
        PrintCondBranches(c, TacIr.NoDefs);
        return new TacTemp(c.Dst);
    }

    private TacArm CaptureArm(ExpressionSyntax e, string? told = null)
    {
        var prev = _tacCapture;
        var buf = new List<TacInstr>();
        _tacCapture = buf;
        var v = SplitVal(e, operand: true);
        if (told != null) v = EmitStep(new TacOp(_tempN++, [v], built => new CppCast(told, built[0]), e));
        _tacCapture = prev;
        return new TacArm(buf, v);
    }

    // ===== The TAC printer (the display half of the build/print split) =====

    // One linear step: re-assert the sub-expression's line (the compiler
    // auto-increments per physical line, so several primitives from one C# line
    // would otherwise drift), then indent so the first token sits at the
    // sub-expression's C# column: GCC records that physical column into the DWARF
    // line table, so a debugger steps to the exact C# line:column. Whitespace +
    // #line are invisible to codegen (-Os unchanged). auto&& binds the result
    // without copying or decaying it - for a user-defined operator returning a
    // class type, plain `auto` would add a copy the folded form never made.
    private void PrintStep(TacInstr i, IReadOnlyDictionary<int, TacInstr> defs)
    {
        EmitLineDirective(i.Source, force: true);
        int col = i.Source.GetLocation().GetLineSpan().StartLinePosition.Character;
        WriteRaw($"{new string(' ', col)}{(i is TacTake { Place: false } ? "auto" : "auto&&")} __t{i.Dst} = {TacIr.Rhs(i, defs)};");
    }

    // The explicit-branch print of a diamond that must not fold (a step consumed
    // outside the value graph, or a ?? whose left re-read could re-evaluate):
    // the Pre steps print unconditionally, then a declared typed local assigned
    // per path - branch-assigned, so it can't be auto&&.
    private void PrintCondBranches(TacCond c, IReadOnlyDictionary<int, TacInstr> outer)
    {
        var defs = PrintSteps(c.Pre, outer);
        var cond = TacIr.Val(c.Cond, defs);
        EmitLineDirective(c.Source, force: true);
        int col = c.Source.GetLocation().GetLineSpan().StartLinePosition.Character;
        var init = c.Shape == TacShape.Conditional ? "" : $" = {cond}";
        WriteRaw($"{new string(' ', col)}{c.CppType} __t{c.Dst}{init};");
        WriteLine($"if ({c.Shape switch
        {
            TacShape.And => $"__t{c.Dst}",
            TacShape.Or or TacShape.Coalesce => $"!__t{c.Dst}",
            _ => cond,
        }})");
        PrintArm(c.WhenTrue, c.Dst, defs);
        if (c.WhenFalse != null)
        {
            WriteLine("else");
            PrintArm(c.WhenFalse, c.Dst, defs);
        }
    }

    // Prints a step list - foldable nested diamonds fold into their consumers,
    // everything else prints in order - and returns the fold map for rendering
    // values over it.
    private Dictionary<int, TacInstr> PrintSteps(IReadOnlyList<TacInstr> steps, IReadOnlyDictionary<int, TacInstr> outer)
    {
        var defs = new Dictionary<int, TacInstr>(outer);
        foreach (var s in steps)
        {
            if (s is TacCond nested)
            {
                if (TacIr.Foldable(nested)) defs[nested.Dst] = nested;
                else PrintCondBranches(nested, defs);
            }
            else
                PrintStep(s, defs);
        }
        return defs;
    }

    private void PrintArm(TacArm a, int dst, IReadOnlyDictionary<int, TacInstr> outer)
    {
        WriteLine("{");
        _indent++;
        var defs = PrintSteps(a.Steps, outer);
        WriteLine($"__t{dst} = {TacIr.Val(a.Value, defs)};");
        _indent--;
        WriteLine("}");
    }

    // Statement-level splitting is active for the expression being rendered: set around
    // an expression-statement's root render, consumed by Assignment (simple-`=`
    // RHS) and Arguments (by-value args), and switched off wherever rendering
    // descends into a context that must stay folded (lambda bodies, callees, register
    // RMWs, unsafe intrinsics).
    protected bool _stmtSplit;

    // Splitting introduces declarations, which C++ forbids jumping over. A jump
    // scope - a switch section, or a body containing a plain goto/label - handles
    // that per instruction (RenderInstr): a splitting instruction brace-wraps
    // its temps; the walk keeps a jump-scope declaration's initializer folded
    // (PartMode.Plain), since neither temps nor braces are legal there.
    protected bool _jumpScope;

    // Binaries that evaluate both sides unconditionally, so splitting preserves order and
    // value. &&, ||, ?? short-circuit and ?: is conditional - those stay folded.
    private static bool IsSplittableBinary(BinaryExpressionSyntax b)
        => b.Kind() is SyntaxKind.AddExpression or SyntaxKind.SubtractExpression
            or SyntaxKind.MultiplyExpression or SyntaxKind.DivideExpression or SyntaxKind.ModuloExpression
            or SyntaxKind.BitwiseAndExpression or SyntaxKind.BitwiseOrExpression or SyntaxKind.ExclusiveOrExpression
            or SyntaxKind.LeftShiftExpression or SyntaxKind.RightShiftExpression
            or SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression
            or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression
            or SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression;

    // The C++ type of an expression, for branch-assigned temps (auto&& needs an
    // initializer; these are assigned per branch). A nullable class type is a
    // pointer, same rule as MapType(TypeSyntax).
    private string ExprCppType(ExpressionSyntax e)
        // a target-typed conditional has no type of its own, only the one it converts to
        => _typeMapper.MapType(Held.Type(e, _model) ?? _model.GetTypeInfo(e).ConvertedType
            ?? throw new TranspileException($"Could not resolve type of '{e}' at {e.GetLocation().GetLineSpan()}"));

    // Emits a line verbatim (no structural indent) - used for TAC primitives whose
    // leading whitespace encodes the C# source column. The async lowering redirects
    // this into the current state's sink.
    protected virtual void WriteRaw(string line) => _sb.AppendLine(line);

    protected string TranslateExpression(ExpressionSyntax expr) => Expr(expr).Print();

    protected static CppText Atom(string text) => new(text, CppPrec.Postfix);

    // `{}` only where C++ initializes from it: elsewhere nothing says the type, and `({})` is a statement expression.
    private CppExpr Empty(ExpressionSyntax value)
    {
        var e = value;
        while (e.Parent is ParenthesizedExpressionSyntax
               or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression })
            e = (ExpressionSyntax)e.Parent;
        bool initializes = e.Parent switch
        {
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type.IsVar: false } } } => true,
            EqualsValueClauseSyntax { Parent: ParameterSyntax or PropertyDeclarationSyntax } => true,
            AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } store => store.Right == e,
            // an async method's value goes under the cast to the result word; a lambda's return type is deduced
            ReturnStatementSyntax or ArrowExpressionClauseSyntax => Held.Returning(e, _model) is { IsAsync: false },
            // a constructor's argument says its type: `{}` there is whatever a constructor of that count takes, C++'s copy among them
            ArgumentSyntax { Parent.Parent: BaseObjectCreationExpressionSyntax or ConstructorInitializerSyntax } => false,
            // what a task is completed with goes under the cast to the result word, as an async method's value does
            ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax made } when AsyncClassifier.IsFromResult(_model.GetSymbolInfo(made).Symbol) => false,
            // a type parameter C++ deduces is deduced from what says a type
            ArgumentSyntax given => !Held.Deduces(given, _model),
            CastExpressionSyntax or InitializerExpressionSyntax => true,
            _ => false,
        };
        return initializes ? new CppBraces() : Typed(value);
    }

    // null or an empty object, where nothing else says its type: the declared target decides (Held)
    private CppExpr Typed(ExpressionSyntax value) => Atom($"({_typeMapper.MapType(_typeMapper.Written(value, Held.Type(value, _model)!))}){{}}");

    // The type C# converts both arms of a conditional to where the target names one: told to the first arm (Widened).
    private string? ArmType(ConditionalExpressionSyntax chosen)
        => Widened([chosen.WhenTrue, chosen.WhenFalse]);

    // An operator's operands, in C# order: a binary, a prefix, a cast, and a compound assignment taken for the value it stores (transpiler-architecture.md).
    internal static IReadOnlyList<ExpressionSyntax>? OperatorOperands(ExpressionSyntax e) => e switch
    {
        BinaryExpressionSyntax b when !b.IsKind(SyntaxKind.CoalesceExpression) => [b.Left, b.Right],
        // a step is a store, not an operator (Step)
        PrefixUnaryExpressionSyntax u when u.Kind() is not (SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression) => [u.Operand],
        CastExpressionSyntax c => [c.Expression],
        AssignmentExpressionSyntax a when !a.IsKind(SyntaxKind.SimpleAssignmentExpression) && !a.IsKind(SyntaxKind.CoalesceAssignmentExpression)
            => [a.Left, a.Right],
        _ => null,
    };

    // What that operator builds from its operands' values, whichever route brought them.
    private CppExpr Operator(ExpressionSyntax e, IReadOnlyList<CppExpr> values) => e switch
    {
        CastExpressionSyntax c => new CppCast(MapType(c.Type), values[0]),
        BinaryExpressionSyntax b => Operate(b, b.OperatorToken.Text, values),
        PrefixUnaryExpressionSyntax u => Operate(u, u.OperatorToken.Text, values),
        AssignmentExpressionSyntax a => Operate(a, a.OperatorToken.Text.TrimEnd('='), values),
        _ => throw new InvalidOperationException(),
    };

    // An `enum class` has no arithmetic: an enum's runs on its underlying type and comes back as the type C# gives the result.
    private CppExpr Operate(ExpressionSyntax at, string token, IReadOnlyList<CppExpr> values)
    {
        // C# compares strings by what they say, and a view has no comparison of its own (base/Span.h)
        if (at is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression } compared
            && _model.GetTypeInfo(compared.Left).ConvertedType?.SpecialType == SpecialType.System_String
            && _model.GetTypeInfo(compared.Right).ConvertedType?.SpecialType == SpecialType.System_String
            // a string the type map makes another type of is compared as that type has it
            && StringIsView)
        {
            var same = new CppCall(Atom("::_same"), values);
            return token == "==" ? same : new CppUnary("!", same);
        }
        var (operands, result) = Signature(_model, at);
        var arithmetic = token is not ("==" or "!=" or "<" or "<=" or ">" or ">=");
        var through = operands.Select(t => arithmetic && NamedEnum(t) is { } en ? _typeMapper.MapType(en.EnumUnderlyingType!) : null).ToList();
        var taken = values.Select((v, i) => i < through.Count && through[i] is { } under ? new CppCast(under, v) : v).ToList();
        // C# folds a negated literal one past the largest `int` or `long` to the smallest, which C++ has no literal for
        if (at.IsKind(SyntaxKind.UnaryMinusExpression) && _model.GetConstantValue(at) is { HasValue: true, Value: int.MinValue or long.MinValue } least)
            return Atom(least.Value is int ? "(-2147483647 - 1)" : "(-9223372036854775807LL - 1)");
        if (at is not AssignmentExpressionSyntax && OperatorOperands(at) is { } written && Widened(written) is { } wide)
            taken[0] = new CppCast(wide, taken[0]);
        if (token is "<<" or ">>") taken[1] = Count(at, taken[1]);
        // a constant shift of a negative is no constant expression in C++17, whatever the build makes of it at run time
        if (token == "<<" && at is BinaryExpressionSyntax { Left: var left } && _model.GetConstantValue(at) is { HasValue: true, Value: int or long } folded
            && _model.GetConstantValue(left) is { HasValue: true, Value: < 0 or < 0L })
        {
            if (IsValue(at)) return Atom(folded.Value is long ? $"({folded.Value}LL)" : $"({folded.Value})");
            // where the value is not C#'s to write, the same bits are shifted with no sign, which is one
            return new CppCast(folded.Value is long ? "int64_t" : "int", new CppBinary(new CppCast(folded.Value is long ? "uint64_t" : "unsigned", taken[0]), token, taken[1]));
        }
        CppExpr value = taken.Count == 1 ? new CppUnary(token, taken[0]) : new CppBinary(taken[0], token, taken[1]);
        return through.Any(t => t != null) ? new CppCast(_typeMapper.MapType(result!), value) : value;
    }

    // C# takes a shift's count modulo the width of what it shifts, where C++ leaves one at or past the width undefined.
    private CppExpr Count(ExpressionSyntax shift, CppExpr count)
    {
        var shifted = _model.GetOperation(shift) switch
        {
            IBinaryOperation { OperatorMethod: null } binary => binary.LeftOperand.Type,
            // a compound store shifts its target as the operator takes it, which a conversion of the target's own may decide
            ICompoundAssignmentOperation { OperatorMethod: null } stored => stored.InConversion.MethodSymbol?.ReturnType ?? stored.Target.Type,
            _ => null,
        };
        if (shifted == null) return count;
        int mask = shifted!.SpecialType is SpecialType.System_Int64 or SpecialType.System_UInt64 ? 63 : 31;
        var written = Held.Peeled(shift is AssignmentExpressionSyntax assign ? assign.Right : ((BinaryExpressionSyntax)shift).Right);
        if (_model.GetConstantValue(written) is not { HasValue: true, Value: int by }) return new CppBinary(count, "&", Atom(mask.ToString()));
        // a name keeps its use, and the compiler folds the mask
        return by == (by & mask) ? count : written is LiteralExpressionSyntax or PrefixUnaryExpressionSyntax { Operand: LiteralExpressionSyntax }
            ? Atom((by & mask).ToString()) : new CppBinary(count, "&", Atom(mask.ToString()));
    }

    // The type C# converts every operand to where none has it and C++'s own promotion stops short: `long` for an `int` beside a `uint`. One operand is told.
    private string? Widened(IReadOnlyList<ExpressionSyntax> operands)
        => operands.All(o => _model.GetConversion(o) is { IsImplicit: true, IsIdentity: false } converted && converted.IsNumeric)
            && _model.GetTypeInfo(operands[0]).ConvertedType is { SpecialType: not SpecialType.System_Int32, IsValueType: true } to ? _typeMapper.MapType(to) : null;

    // The types a built-in operator takes its operands as and gives its result as, from the bound tree; nothing for any other.
    private static (ITypeSymbol?[] Operands, ITypeSymbol? Result) Signature(SemanticModel model, ExpressionSyntax at) => model.GetOperation(at) switch
    {
        IBinaryOperation { OperatorMethod: null } b => ([b.LeftOperand.Type, b.RightOperand.Type], b.Type),
        IUnaryOperation { OperatorMethod: null } u => ([u.Operand.Type], u.Type),
        // the stored value goes back to its target's type, whatever the operator alone yields (`e -= x`, a difference)
        ICompoundAssignmentOperation { OperatorMethod: null } a => ([a.Target.Type, a.Value.Type], a.Target.Type),
        IIncrementOrDecrementOperation { OperatorMethod: null } s => ([s.Target.Type, null], s.Target.Type),
        _ => ([], null),
    };

    // The casts to its name and to its underlying type hold whatever the native side declares under that name, an enum or an integer. One that is
    // only nested in a native type has no name to go by: it may group macros of the header, with no such type there.
    internal static INamedTypeSymbol? NamedEnum(ITypeSymbol? t)
        => t is INamedTypeSymbol { TypeKind: TypeKind.Enum } en && (MemberMarkers.CppName(en) != null || !ObjectModel.Native(en)) ? en : null;

    /// <summary>Whether `at` stores or steps by a built-in operator that C++ lacks for an `enum class`.</summary>
    internal static bool IsEnumArithmetic(SemanticModel model, ExpressionSyntax at)
        => model.GetOperation(at) is ICompoundAssignmentOperation or IIncrementOrDecrementOperation
            && Signature(model, at).Operands.Any(t => NamedEnum(t) != null);

    // The C++ expression for a C# one: a node, or the text a translator still renders whole.
    protected CppExpr Expr(ExpressionSyntax expr)
    {
        if (_anchored.TryGetValue(expr, out var temp)) return temp;
        if (Table(expr) is { } span) return span;
        return ZeroAsEnum(_model, expr) is { } en ? new CppCast(_typeMapper.MapType(en), Node(expr)) : Node(expr);
    }

    // A table is a C array where it is indexed, measured or walked, and where the native side takes it (Lists); what else takes it as an array
    // or a span takes the span of its elements, which C++ makes of no array.
    private CppExpr? Table(ExpressionSyntax read)
    {
        if (read is not (IdentifierNameSyntax or MemberAccessExpressionSyntax) || _model.GetSymbolInfo(read).Symbol is not IFieldSymbol table
            || CArrayLength(table) is not { } length || _model.GetOperation(read) is not { } given)
            return null;
        static bool Spanned(ITypeSymbol? t) => t is IArrayTypeSymbol or INamedTypeSymbol { Name: "Span" or "ReadOnlySpan" };
        // through the conversions C# makes by itself, and the choices it is an arm of
        while (given.Parent is IConversionOperation { IsImplicit: true, OperatorMethod: null } or IConditionalOperation or ICoalesceOperation)
            given = given.Parent;
        if (!Spanned(given.Type) || given.Parent is IArrayElementReferenceOperation or IMemberReferenceOperation or IForEachLoopOperation
            || given.Parent is IConversionOperation cast && !Spanned(cast.Type)
            || given.Parent is ISimpleAssignmentOperation { Target: var target } && target == given || Lists.Native(given))
            return null;
        var elements = _typeMapper.MapType(((IArrayTypeSymbol)table.Type).ElementType);
        if (!MemberMarkers.IsConstexpr(table)) return new CppCall(Atom($"Span<{elements}>"), [Node(read), Atom(length.ToString())]);
        if (given.Type is not INamedTypeSymbol { Name: "ReadOnlySpan" })
            throw new TranspileException(
                $"`{read}` at {read.GetLocation().GetLineSpan()} is a `[Constexpr]` table, constant storage, handed to what could write it: "
                + "take it as a `ReadOnlySpan` (docs/dialect.md)");
        return new CppCall(Atom($"ReadOnlySpan<{elements}>"), [Node(read), Atom(length.ToString())]);
    }

    // The enum a constant 0 becomes by itself, which C++ wants told.
    internal static ITypeSymbol? ZeroAsEnum(SemanticModel model, ExpressionSyntax zero)
        => model.GetConversion(zero) is { IsEnumeration: true, IsImplicit: true } ? NamedEnum(model.GetTypeInfo(zero).ConvertedType) : null;

    /// <summary>Whether a header cannot name what an expression names where it stands: a constant is then
    /// printed as its value (docs/transpiler-architecture.md, "Where a header's text stands").</summary>
    public Func<ExpressionSyntax, bool>? AsValue { get; set; }

    /// <summary>Whether an expression can be written as its value: a C# constant all of whose worth is C#'s to say.</summary>
    internal bool IsValue(ExpressionSyntax expr) => ObjectModel.IsValue(expr, _model);

    // What a C literal says for a constant string, piece by piece as the source spells it: a character it names with `\x` is that byte,
    // as a `char` is (ObjectModel.NoByte), through the joins and the constants that carry it, where any other character is its UTF-8.
    private static string Spelled(ExpressionSyntax expr, SemanticModel model)
    {
        switch (expr)
        {
            case ParenthesizedExpressionSyntax within: return Spelled(within.Expression, model);
            case PostfixUnaryExpressionSyntax sure when sure.IsKind(SyntaxKind.SuppressNullableWarningExpression): return Spelled(sure.Operand, model);
            case CastExpressionSyntax cast: return Spelled(cast.Expression, model);
            case CheckedExpressionSyntax kept: return Spelled(kept.Expression, model);
            case BinaryExpressionSyntax joined when joined.IsKind(SyntaxKind.AddExpression): return Spelled(joined.Left, model) + Spelled(joined.Right, model);
            case ConditionalExpressionSyntax picked when model.GetConstantValue(picked.Condition).Value is bool first:
                return Spelled(first ? picked.WhenTrue : picked.WhenFalse, model);
            case LiteralExpressionSyntax literal when Named(literal) is { } bytes:
                return string.Concat(literal.Token.ValueText.Select((c, i) => Character(c, bytes[i])));
        }
        var named = model.GetSymbolInfo(expr).Symbol;
        if (named is IFieldSymbol { HasConstantValue: true } or ILocalSymbol { HasConstantValue: true }
            && named.DeclaringSyntaxReferences is [var declared] && declared.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: var made })
            return Spelled(made, model.Compilation.GetSemanticModel(made.SyntaxTree));
        // what has no pieces says its value; a form with pieces this does not follow could carry such a byte unseen
        if (expr is not (LiteralExpressionSyntax or DefaultExpressionSyntax or InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } })
            && named is not IFieldSymbol { HasConstantValue: true, DeclaringSyntaxReferences.IsEmpty: true })
            throw new TranspileException(
                $"`{expr}` at {expr.GetLocation().GetLineSpan()} is a constant string in a form that is not written from its pieces: "
                + "write a literal, a join of constants or a constant's name (docs/dialect.md)");
        return string.Concat((model.GetConstantValue(expr).Value as string ?? "").Select(c => Character(c, false)));

        // Which characters of a plain string literal the source names with `\x` as a byte past ASCII; null for any other literal.
        static bool[]? Named(LiteralExpressionSyntax literal)
        {
            if (literal.Token is not { RawKind: (int)SyntaxKind.StringLiteralToken, Text: ['"', ..] text, ValueText: var said }) return null;
            var bytes = new List<bool>();
            for (int i = 1; i < text.Length - 1; i++)
            {
                bytes.Add(text[i] == '\\' && text[i + 1] == 'x' && said[bytes.Count] is >= (char)0x80 and <= (char)0xFF);
                if (text[i] != '\\') continue;
                switch (text[++i])
                {
                    // C# takes up to four hex digits
                    case 'x': for (int digits = 0; digits < 4 && Uri.IsHexDigit(text[i + 1]); digits++) i++; break;
                    case 'u': i += 4; break;
                    // past U+FFFF it is two UTF-16 units
                    case 'U': if (Convert.ToInt32(text.Substring(i + 1, 8), 16) > 0xFFFF) bytes.Add(false); i += 8; break;
                }
            }
            return bytes.Count == said.Length ? [.. bytes] : throw new InvalidOperationException($"`{text}` is not read as C# reads it");
        }

        static string Character(char c, bool named) => c switch
        {
            // three octal digits end by themselves
            _ when named => "\\" + Convert.ToString(c, 8),
            '\\' => "\\\\", '"' => "\\\"", '?' => "\\?", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t",
            < ' ' or (char)0x7F => "\\" + Convert.ToString(c, 8).PadLeft(3, '0'),
            _ => c.ToString(),
        };
    }

    // A C# constant as C++ writes its value, of the type the expression has.
    private CppExpr? Constant(ExpressionSyntax expr)
    {
        if (!IsValue(expr)) return null;
        var (value, type) = (_model.GetConstantValue(expr).Value!, _model.GetTypeInfo(expr).Type!);
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return new CppText(value switch
        {
            bool b => b ? "true" : "false",
            string s when s.Where((c, i) => char.IsHighSurrogate(c) ? !(i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) : char.IsLowSurrogate(c) && !(i > 0 && char.IsHighSurrogate(s[i - 1]))).Any()
                => throw new TranspileException($"`{expr}` at {expr.GetLocation().GetLineSpan()} has half of a surrogate pair, which is no character UTF-8 can write"),
            string => "\"" + Spelled(expr, _model) + "\"",
            float f when float.IsFinite(f) => Real(f),
            double d when double.IsFinite(d) => Real(d),
            float or double => throw new TranspileException(
                $"`{expr}` at {expr.GetLocation().GetLineSpan()} is not a finite number, and C++ cannot name it where it is read: write its value where it is used"),
            int.MinValue when type.SpecialType == SpecialType.System_Int32 => "(-2147483647 - 1)",
            int i when type.SpecialType == SpecialType.System_Int32 => i.ToString(inv),
            uint u when type.SpecialType == SpecialType.System_UInt32 => u.ToString(inv) + "u",
            // C++ has no literal of the type: `long long` is not what C#'s `long` maps to everywhere, and a narrower integer, a `char` and an enum have none
            long.MinValue => $"({_typeMapper.MapType(_typeMapper.Written(expr, type))})(-9223372036854775807LL - 1)",
            long l => $"({_typeMapper.MapType(_typeMapper.Written(expr, type))}){l.ToString(inv)}LL",
            ulong u => $"({_typeMapper.MapType(_typeMapper.Written(expr, type))}){u.ToString(inv)}ULL",
            _ => $"({_typeMapper.MapType(_typeMapper.Written(expr, type))}){(value is char c ? (int)c : Convert.ToString(value, inv))}",
        }, CppPrec.Unary);
    }

    // A real as C++ reads one: with a point or an exponent, for `10000000f` is an integer with a suffix there.
    private static string Real(object value)
    {
        var digits = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!;
        return (digits.Contains('.') || digits.Contains('E') ? digits : digits + ".0") + (value is float ? "f" : "");
    }

    private bool StringIsView => _typeMapper.StringIsView(_model.Compilation);

    // A string C# knows whole (ObjectModel.WholeString) is one node whatever names it: what takes a C string reads the literal out of it (Given).
    private CppExpr? Whole(ExpressionSyntax expr)
    {
        if (!StringIsView || !ObjectModel.WholeString(expr, _model)) return null;
        return new CppString(_model.GetConstantValue(expr).Value is string ? Constant(expr)!.Print() : null,
            _typeMapper.MapType(_model.Compilation.GetSpecialType(SpecialType.System_String)));
    }

    private static string? Pinned(IParameterSymbol? parameter)
        => parameter?.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.CppTypeAttribute")
            ?.ConstructorArguments.FirstOrDefault().Value as string;

    private CppExpr Node(ExpressionSyntax expr)
    {
        RequireOperator(expr);
        if (ObjectModel.NoByte(expr, _model))
            throw new TranspileException(
                $"`{expr}` at {expr.GetLocation().GetLineSpan()} is no single byte, and a `char` is one UTF-8 byte: "
                + "write the character in a string, or the byte as a number (docs/dialect.md)");
        if (Whole(expr) is { } whole) return whole;
        if (AsValue?.Invoke(expr) == true)
        {
            if (Constant(expr) is { } constant) return constant;
            if (_model.GetSymbolInfo(expr).Symbol is IFieldSymbol named && !ObjectModel.NativeMember(named) && ObjectModel.Foreign(named, _model.Compilation))
                throw new TranspileException(
                    $"`{expr}` at {expr.GetLocation().GetLineSpan()} is read where C++ has not declared it yet, and its value is not C#'s to write: nothing can stand for it there");
        }
        // a join of constant strings is the one string C# made of them; any other is refused (ObjectModel.Validate)
        if (expr.IsKind(SyntaxKind.AddExpression) && _model.GetConstantValue(expr) is { HasValue: true, Value: string })
            return Constant(expr) ?? throw new TranspileException(
                $"`{expr}` at {expr.GetLocation().GetLineSpan()} joins strings one of which is not C#'s to write: nothing can stand for the string they make");
        // a constant of the .NET library is the value C# gives it: its name is not there to read
        if (expr is MemberAccessExpressionSyntax or IdentifierNameSyntax && _model.GetSymbolInfo(expr).Symbol is IFieldSymbol { HasConstantValue: true } library && ObjectModel.Library(library)
            && Constant(expr) is { } worth)
            return worth;
        switch (expr)
        {
            // `a ?? b` on a T? (a pointer per the contract) is a null-guarded pick: GNU `?:` reads `a` once.
            case BinaryExpressionSyntax coalesce when coalesce.IsKind(SyntaxKind.CoalesceExpression):
                return new CppCond(Expr(coalesce.Left), null, Expr(coalesce.Right));
            case PrefixUnaryExpressionSyntax pre when pre.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression:
                return Step(pre, pre.Operand, pre.OperatorToken);
            case BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or CastExpressionSyntax:
                if (expr is BinaryExpressionSyntax bin) RequireOrder(bin);
                return Operator(expr, OperatorOperands(expr)!.Select(Expr).ToList());
            // the null-suppression operator is a C#-side annotation only
            case PostfixUnaryExpressionSyntax post when post.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                return Expr(post.Operand);
            case PostfixUnaryExpressionSyntax post:
                return Step(post, post.Operand, post.OperatorToken);
            case ParenthesizedExpressionSyntax paren:
                return Expr(paren.Expression);
            case ConditionalExpressionSyntax cond:
                return new CppCond(Expr(cond.Condition), ArmType(cond) is { } wide ? new CppCast(wide, Expr(cond.WhenTrue)) : Expr(cond.WhenTrue), Expr(cond.WhenFalse));
            // `ref x` (ref returns/locals) - C++ references need no marker
            case RefExpressionSyntax re:
                if (re.Parent is AssignmentExpressionSyntax rebound)
                    throw new TranspileException(
                        $"`{rebound}` at {rebound.GetLocation().GetLineSpan()} makes a `ref` name something else, and a C++ reference names one thing for good: "
                        + "declare another `ref` local, or bind a `ref` field in a [Constexpr] constructor (docs/dialect.md)");
                return Expr(re.Expression);
            case DefaultExpressionSyntax or LiteralExpressionSyntax { RawKind: (int)SyntaxKind.DefaultLiteralExpression }:
                return Empty(expr);
            case CollectionExpressionSyntax { Elements.Count: 0 } or ArrayCreationExpressionSyntax { Initializer.Expressions.Count: 0 } when !Lists.Braced(expr, _model):
                return Empty(expr);
            case MemberAccessExpressionSyntax access:
                return InlineRead(access, Member(access));
            case IdentifierNameSyntax id:
                if (!(_model.GetSymbolInfo(id).Symbol is IMethodSymbol && id.Parent is InvocationExpressionSyntax named && named.Expression == id))
                    RequirePresent(id, _model.GetSymbolInfo(id).Symbol);
                return InlineRead(id, Atom(TranslateIdentifier(id)));
            case ElementAccessExpressionSyntax elem:
                return Element(elem);
            case InvocationExpressionSyntax invocation:
                return Call(invocation);
            case BaseObjectCreationExpressionSyntax creation:
                return Creation(creation);
            case AssignmentExpressionSyntax assign:
                return Assignment(assign);
            // the self-assigned form is caught in Assignment
            case WithExpressionSyntax w when MemberMarkers.RegisterFieldsPrefix(_model.GetTypeInfo(w.Expression).Type) is string pfx:
                return RegisterWith(w, pfx);
        }
        return new CppText(Rendered(expr), expr switch
        {
            GenericNameSyntax or LiteralExpressionSyntax or ThisExpressionSyntax or BaseExpressionSyntax
                or SizeOfExpressionSyntax => CppPrec.Postfix,
            AwaitExpressionSyntax => CppPrec.Unary,
            _ => CppPrec.Assignment,
        });
    }

    // An operator with no translation must not reach a node, whoever builds it.
    internal static void RequireOperator(ExpressionSyntax expr)
    {
        // `is`/`as` are RTTI type tests with no minuteOS equivalent
        if (expr.Kind() is SyntaxKind.IsExpression or SyntaxKind.AsExpression)
            throw new TranspileException(
                $"'{((BinaryExpressionSyntax)expr).OperatorToken.Text}' type tests are not supported at {expr.GetLocation().GetLineSpan()} - minuteOS has no RTTI");
        if (expr.Kind() is SyntaxKind.UnsignedRightShiftExpression or SyntaxKind.UnsignedRightShiftAssignmentExpression
                or SyntaxKind.IndexExpression)
            throw new TranspileException(
                $"`{expr}` at {expr.GetLocation().GetLineSpan()} is not supported - C++ has no such operator");
    }

    // The one rule of a step (`++`, `--`): C++'s own operator on storage; an enum, a setter and a register field have none.
    private CppExpr Step(ExpressionSyntax step, ExpressionSyntax operand, SyntaxToken op)
    {
        RejectRegisterFieldMutation(operand, op);
        if (EnumStep(step, operand, op) is { } stored) return stored;
        var place = PropertyStep(step, operand, op) is { } backing ? Atom(backing) : Expr(operand);
        return step is PostfixUnaryExpressionSyntax ? new CppPostfix(place, op.Text) : new CppUnary(op.Text, place);
    }

    private string Rendered(ExpressionSyntax expr)
    {
        return expr switch
        {
            LiteralExpressionSyntax lit => TranslateLiteral(lit),
            // Standalone `this` is the object (*this) - except where the declared
            // target is a nullable class type, i.e. a pointer per the T? = T*
            // contract. `this.x` never reaches here (handled in Member).
            ThisExpressionSyntax t => Held.IsPointer(t, _model)
                ? (_asyncSelf ?? "this")
                : (_asyncSelf != null ? $"(*{_asyncSelf})" : "(*this)"),
            AwaitExpressionSyntax awaitExpr => TranslateAwait(awaitExpr),
            SizeOfExpressionSyntax so => $"(int)sizeof({MapType(so.Type)})",
            InitializerExpressionSyntax init => $"{{ {string.Join(", ", init.Expressions.Select(TranslateExpression))} }}",
            ArrayCreationExpressionSyntax ac when ac.Initializer != null => TranslateExpression(ac.Initializer),
            ImplicitArrayCreationExpressionSyntax iac => TranslateExpression(iac.Initializer),
            CollectionExpressionSyntax coll => $"{{ {string.Join(", ", coll.Elements.OfType<ExpressionElementSyntax>().Select(e => TranslateExpression(e.Expression)))} }}",
            GenericNameSyntax gn => TranslateGenericName(gn),
            AliasQualifiedNameSyntax { Alias.Identifier.Text: "global" } rooted => "::" + TranslateExpression(rooted.Name),
            BaseExpressionSyntax => "/* base */",
            LambdaExpressionSyntax lambda => TranslateLambda(lambda),
            // A commented-out expression can still parse as valid C++ (e.g. an
            // invocation target becomes a parenthesized value) - fail loud instead.
            _ => throw new TranspileException(
                $"Unsupported expression '{expr.Kind()}' at {expr.GetLocation().GetLineSpan()}"),
        };
    }

    // An explicitly-instantiated generic reference (Log<int>): the identifier rules
    // apply (free-function/static and split-state __self qualification), with the
    // mapped template arguments appended.
    protected string TranslateGenericName(GenericNameSyntax gn)
    {
        var sym = _model.GetSymbolInfo(gn).Symbol;
        var targs = $"<{string.Join(", ", gn.TypeArgumentList.Arguments.Select(MapType))}>";
        var native = MemberMarkers.CppName(sym);
        var name = native ?? Named(gn);
        // a native static is a global: no holder to name it through
        if (native == null && (_inFreeFunction || Foreign(gn, sym)) && sym is { IsStatic: true } and (IMethodSymbol or IFieldSymbol or IPropertySymbol))
            return $"{Holder(gn, sym)}::{name}{targs}";
        if (_asyncSelf != null && sym is { IsStatic: false } and IMethodSymbol)
            return $"{_asyncSelf}->{name}{targs}";
        return $"{name}{targs}";
    }

    protected string TranslateLambda(LambdaExpressionSyntax lambda)
    {
        // The body runs at call time, not statement time - splitting must never
        // hoist a computation out of it.
        var save = _stmtSplit;
        _stmtSplit = false;
        // what is only read is given by value, as an `in` is: it may be a constant or a converted value, which C++ binds no reference to
        string Taken(ParameterSyntax p) => Declare(p, byRef: !p.Modifiers.Any(SyntaxKind.ReadOnlyKeyword));
        // captures nothing (Closures.Validate), so it converts to a plain function pointer
        var result = lambda switch
        {
            SimpleLambdaExpressionSyntax { ExpressionBody: { } body } simple =>
                $"[]({Taken(simple.Parameter)}) {{ return {TranslateExpression(body)}; }}",
            ParenthesizedLambdaExpressionSyntax paren when paren.ExpressionBody != null =>
                $"[]({string.Join(", ", paren.ParameterList.Parameters.Select(Taken))}){Returned(paren)} {{ return {TranslateExpression((ExpressionSyntax)paren.ExpressionBody)}; }}",
            _ => throw new TranspileException(
                $"Only expression-bodied lambdas are supported at {lambda.GetLocation().GetLineSpan()}"),
        };
        _stmtSplit = save;
        return result;
    }

    // C++ deduces what the body is where C# converts it to what the lambda says it returns; to `void` there is nothing to convert.
    private string Returned(ParenthesizedLambdaExpressionSyntax lambda) => lambda.ReturnType switch
    {
        null or PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.VoidKeyword } => "",
        RefTypeSyntax by => $" -> {MapType(by.Type)}{(by.ReadOnlyKeyword.RawKind == 0 ? "&" : "")}",
        var type => $" -> {MapType(type)}",
    };

    protected string TranslateLiteral(LiteralExpressionSyntax lit)
    {
        return lit.Kind() switch
        {
            SyntaxKind.TrueLiteralExpression => "true",
            SyntaxKind.FalseLiteralExpression => "false",
            SyntaxKind.NullLiteralExpression => "NULL",
            // a decimal literal past `int` is a `uint` in C#, a 64-bit signed one in C++
            SyntaxKind.NumericLiteralExpression => TranslateNumericLiteral(lit.Token) is var number
                && _model.GetTypeInfo(lit).Type?.SpecialType == SpecialType.System_UInt32 && char.IsDigit(number[^1]) && !(number.Length > 1 && number[1] is 'x' or 'X' or 'b' or 'B')
                    ? number + "u" : number,
            _ => lit.Token.Text,
        };
    }

    // C# long/ulong are always 64-bit; C++ long is 32-bit on the MCU targets,
    // so an L suffix must become LL. C# digit separators (_) are not valid C++,
    // and the d/m real suffixes have no C++ spelling.
    private static string TranslateNumericLiteral(SyntaxToken token)
    {
        // a real is written from its value, as a constant is: C#'s suffixes and a missing point are not C++'s
        if (token.Value is float or double) return Real(token.Value);
        if (token.Value is decimal)
            throw new TranspileException($"decimal literal '{token.Text}' has no C++ equivalent");
        var text = token.Text.Replace("_", "");   // 1_000 / 0b1111_0000 -> C++ has no separators
        if (text.EndsWith("UL", StringComparison.OrdinalIgnoreCase)
            && !text.EndsWith("LU", StringComparison.OrdinalIgnoreCase))
            return text[..^2] + "ULL";
        if (text.EndsWith("LU", StringComparison.OrdinalIgnoreCase))
            return text[..^2] + "ULL";
        if (text.EndsWith("L", StringComparison.OrdinalIgnoreCase) && !text.EndsWith("UL", StringComparison.OrdinalIgnoreCase))
            return text[..^1] + "LL";
        return text;
    }

    protected bool IsPointerReceiver(ExpressionSyntax receiver) => Held.IsPointer(receiver, _model);

    // The element count of a table: an array-typed field with its elements, emitted as a C array (`T x[]`, GenerateField) that has no bound to ask.
    private static int? CArrayLength(ISymbol? symbol)
        => symbol is IFieldSymbol f && f.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax()
            is VariableDeclaratorSyntax { Initializer.Value: var table, Parent: VariableDeclarationSyntax { Type: ArrayTypeSyntax } }
            ? Held.Peeled(table) switch
            {
                InitializerExpressionSyntax list => list.Expressions.Count,
                ArrayCreationExpressionSyntax { Initializer: { } list } => list.Expressions.Count,
                ImplicitArrayCreationExpressionSyntax made => made.Initializer.Expressions.Count,
                CollectionExpressionSyntax list => list.Elements.Count,
                _ => null,
            } : null;

    // A class indexer lowers to `operator[]` on the value class; on a `T?` (= T*)
    // receiver, bare `n[i]` is C++'s built-in pointer subscript and bypasses the
    // operator, so the receiver is dereferenced - the same pointer discipline
    // member access applies with `->`. A raw pointer/array/Span subscript has no
    // indexer symbol and is emitted unchanged.
    private CppExpr Element(ElementAccessExpressionSyntax elem)
    {
        var indexer = _model.GetSymbolInfo(elem).Symbol as IPropertySymbol;
        // only the getter is emitted (operator[]): a write needs the ref it hands out
        if (indexer is { RefKind: RefKind.None }
            && (elem.Parent is AssignmentExpressionSyntax a && a.Left == elem
                || elem.Parent.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression
                    or SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression))
            throw new TranspileException(
                $"write to `{elem}` at {elem.GetLocation().GetLineSpan()} is not supported - an indexer has no "
                + "setter here: return a `ref` from its getter");
        var recv = Expr(elem.Expression);
        return new CppIndex(indexer == null ? recv : Held.IsEither(elem.Expression, _model) ? new CppUnary("*", At(recv))
                : IsPointerReceiver(elem.Expression) ? new CppUnary("*", recv) : recv,
            elem.ArgumentList.Arguments.Select(a => Expr(a.Expression)).ToList());
    }

    // A static member `using static` brings in is no member of anything C++ looks in: a bare name would find nothing, or another.
    private bool Foreign(SimpleNameSyntax name, ISymbol? member)
    {
        if (member is not ({ IsStatic: true } and (IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol or IFieldSymbol))
            || member.DeclaringSyntaxReferences.Length == 0 || member is IMethodSymbol { IsExtern: true } || ObjectModel.Native(member.ContainingType)
            || name.Parent is MemberAccessExpressionSyntax access && access.Name == name)
            return false;
        for (var from = _model.GetEnclosingSymbol(name.SpanStart)?.ContainingType; from != null; from = from.ContainingType)
            for (var at = from; at != null; at = at.BaseType)
                if (SymbolEqualityComparer.Default.Equals(at.OriginalDefinition, member.ContainingType.OriginalDefinition)) return false;
        return true;
    }

    private string Holder(SimpleNameSyntax name, ISymbol member)
        => Foreign(name, member) ? _typeMapper.MapObject(member.ContainingType) : member.ContainingType.ToDisplayString().Replace(".", "::");

    // What C# was given, not what C++ would deduce from the arguments as emitted; an array, a C array or a Span as declared, is left to deduce.
    private string Given(string method, GenericNameSyntax written)
        => written.TypeArgumentList.Arguments.Any(a => _model.GetTypeInfo(a).Type is IArrayTypeSymbol) ? method
            : $"template {method}<{string.Join(", ", written.TypeArgumentList.Arguments.Select(MapType))}>";

    private string Named(SimpleNameSyntax name)
        => _model.GetSymbolInfo(name).Symbol is IMethodSymbol m ? CppNames.Of(m, _model.Compilation) : name.Identifier.Text;

    // A type of the program that stands in no template of its own: inside one its name depends on where it is written. Given its arguments,
    // a template is a type like any other.
    private static INamedTypeSymbol? FullyNamed(ISymbol? symbol)
    {
        if (symbol is not INamedTypeSymbol { DeclaringSyntaxReferences.Length: > 0 } type) return null;
        for (var t = type; t != null; t = t.ContainingType)
            if (t.Arity > 0 && SymbolEqualityComparer.Default.Equals(t, t.OriginalDefinition)) return null;
        return type;
    }

    protected virtual string TranslateIdentifier(IdentifierNameSyntax id)
    {
        var sym = _model.GetSymbolInfo(id).Symbol;
        // an assignment to one is its right side (Assignment); anywhere else a discard still needs a place to be written to
        if (sym is IDiscardSymbol)
            throw new TranspileException(
                $"`{id.Parent}` at {id.Parent!.GetLocation().GetLineSpan()} discards what the callee must still write somewhere - declare a local and pass that");
        // an extension method's receiver is C++ `this`
        if (_receiver != null && SymbolEqualityComparer.Default.Equals(sym, _receiver)) return "this";
        // [CppName] pins an exact native name (macro/typedef/global); no getter call.
        if (MemberMarkers.CppName(sym) is string cpp) return cpp;
        // An [ExternC] reference is the flat C symbol - never type-qualified.
        if (MemberMarkers.ExternCName(sym) is string flat) return flat;
        // a `using` alias is a name only C# has
        if (_model.GetAliasInfo(id) is { Target: INamedTypeSymbol aliased })
            return id.Parent is MemberAccessExpressionSyntax through && through.Expression == id ? _typeMapper.MapObject(aliased) : _typeMapper.MapType(aliased);
        // a type is named in full: where the name is printed is not where it was written (a frame's state function)
        if (FullyNamed(sym) is { } type && id.Parent is MemberAccessExpressionSyntax of && of.Expression == id)
            return _typeMapper.MapObject(_typeMapper.Named(id, type));
        // A C# property maps to a C++ getter method, so a read is a call.
        var call = sym is IPropertySymbol && id != _accessor ? "()" : "";
        // In a free friend operator, a bare static-member reference needs its type.
        if ((_inFreeFunction || Foreign(id, sym)) && sym is { IsStatic: true } and (IMethodSymbol or IFieldSymbol or IPropertySymbol or IEventSymbol))
            return $"{Holder(id, sym)}::{Named(id)}{call}";
        // Split-state async body: implicit-this member access goes through __self.
        if (_asyncSelf != null && sym is { IsStatic: false } and (IMethodSymbol or IFieldSymbol or IPropertySymbol or IEventSymbol))
            return $"{_asyncSelf}->{Named(id)}{call}";
        return $"{Named(id)}{call}";
    }

    protected virtual CppExpr Assignment(AssignmentExpressionSyntax assign)
    {
        // Statement-level splitting applies to the RHS of `=` and the arithmetic/
        // bitwise compound assignments (`??=` short-circuits - its RHS must stay
        // folded), and is consumed here so nothing nested (LHS, register operands)
        // splits: a register RMW is volatile and must stay a single folded MODMASK.
        var statement = _stmtSplit;
        var split = statement && !assign.OperatorToken.IsKind(SyntaxKind.QuestionQuestionEqualsToken);
        _stmtSplit = false;
        var stored = _model.GetSymbolInfo(assign.Left).Symbol is not IDiscardSymbol;
        // C# reaches the target before it evaluates the value; C++ takes the value first
        using var anchors = statement && stored ? Anchor(assign.Left, EvaluationOf(assign.Right)) : null;
        if (!statement && stored) RequireOrder(assign);
        return Store(assign, split, null, how => how == ValueAs.Folded || !split ? Expr(assign.Right)
            : how == ValueAs.Operand ? SplitOperandExpr(assign.Right) : SplitExpr(assign.Right));
    }

    // How a store wants the value it is given: as a statement's root, under an operator, or never split (a register's one read-modify-write).
    protected enum ValueAs { Root, Operand, Folded }

    // The one rule of a store, whichever route brings the value (transpiler-architecture.md): where it lands decides what storing there is.
    // `old`: the target's value as it was, where the route read it ahead of the value (a compound store over an await).
    // `tested`: the route found a `??=` target empty ahead of the value, in the state this store prints in (over an await).
    protected CppExpr Store(AssignmentExpressionSyntax assign, bool split, CppExpr? old, Func<ValueAs, CppExpr> value, bool tested = false)
    {
        // a discard has no storage: the assignment is its right side
        if (_model.GetSymbolInfo(assign.Left).Symbol is IDiscardSymbol)
        {
            var kept = value(ValueAs.Root);
            return assign.Parent is ExpressionStatementSyntax ? new CppCast("void", kept) : kept;
        }
        // Constructed where the statement stands, not in the member-init list: the arguments may read earlier writes.
        if (assign.Right is BaseObjectCreationExpressionSyntax born && InlineMembers.IsBirth(born, _model))
            return new CppNew(assign.Left is MemberAccessExpressionSyntax ma
                ? Member(ma) : Atom(TranslateIdentifier((IdentifierNameSyntax)assign.Left)), Constructed(born));

        // Register-field write (X.R.F = v): one MODMASK over the field's Pos/Msk.
        // Compound ops are rejected - they would hide a second volatile read; the
        // whole-register `reg = reg with { ... }` form makes the RMW explicit.
        if (assign.Left is MemberAccessExpressionSyntax fma
            && MemberMarkers.RegisterFieldsPrefix(_model.GetTypeInfo(fma.Expression).Type) is string fpfx)
        {
            if (!assign.OperatorToken.IsKind(SyntaxKind.EqualsToken))
                throw new TranspileException(
                    $"Compound assignment to register field '{fma.Name}' at {assign.GetLocation().GetLineSpan()}"
                    + " - RMW the whole register explicitly: reg = reg with { ... }");
            // the store is one `MODMASK`, whose value is the register and not what was assigned
            if (!Unused(_model.GetOperation(assign)))
                throw new TranspileException(
                    $"`{assign}` at {assign.GetLocation().GetLineSpan()} is not supported - the value of a store to a register field is used, "
                    + "and the store has none to give: assign in a statement of its own");
            var f = $"{fpfx}_{fma.Name.Identifier.Text}";
            return new CppCall(Atom("MODMASK"), [Expr(fma.Expression), Atom($"{f}_Msk"), Positioned(value(ValueAs.Folded), f, fma.Name)]);
        }

        // Whole-register RMW (X.R = X.R with { F = v, ... }): the idiomatic single
        // MODMASK - one volatile read, one write, all listed fields in one pass.
        if (assign.OperatorToken.IsKind(SyntaxKind.EqualsToken)
            && assign.Right is WithExpressionSyntax we
            && MemberMarkers.RegisterFieldsPrefix(_model.GetTypeInfo(we.Expression).Type) is string wpfx
            && we.Expression.ToString() == assign.Left.ToString())
        {
            var fields = RegisterInit(we.Initializer, wpfx);
            if (fields.Count > 0)
                return new CppCall(Atom("MODMASK"),
                    [Expr(assign.Left), Or(fields.Select(f => f.Mask)), Or(fields.Select(f => f.Value))]);
        }

        if (assign.OperatorToken.IsKind(SyntaxKind.QuestionQuestionEqualsToken))
        {
            // the target prints three times, so it must be storage that reads the same each time
            if (!(IsPointerReceiver(assign.Left) || Held.IsEither(assign.Left, _model)) || !IsRepeatableRead(assign.Left))
                throw new TranspileException(
                    $"`{assign}` at {assign.GetLocation().GetLineSpan()} is not supported - `??=` needs a "
                    + "pointer (T?) field, local or parameter, reached without a call, to test and assign");
            var storage = Expr(assign.Left);
            var stored = new CppAssign(storage, "=", value(ValueAs.Folded));
            // C# stores whatever the target holds once the await is over
            return tested ? stored : new CppCond(storage, storage, stored);
        }

        // A ref the getter hands out is assigned through like any lvalue, and an indexer has a getter only.
        if (Accessed(assign.Left, _model) is { } prop)
        {
            if (CppHeaderGenerator.GetOnlyBacking(prop) is { } field)
                return Stored(assign, Atom(field), split, old, value);
            var target = PropertyTarget(assign.Left);
            // an extension property's accessors are statics of its holder: the receiver is their first argument
            IReadOnlyList<CppExpr> receiver = [];
            if (prop.ContainingType.TypeKind == TypeKind.Extension && target is CppCall getter) (target, receiver) = (getter.Callee, getter.Args);
            if (assign.OperatorToken.IsKind(SyntaxKind.EqualsToken))
                return Set(assign, prop, target, receiver, value(ValueAs.Root), split);
            // e.g. Prop += x  ->  Prop(Prop() <op> x)
            if (!ReachedTwice(assign.Left, _model))
                throw new TranspileException(
                    $"`{assign}` at {assign.GetLocation().GetLineSpan()} is not supported - a compound write to a "
                    + "property reads it through the getter and writes it through the setter, so its receiver would "
                    + "be evaluated twice: bind the receiver to a local first");
            var was = old ?? new CppCall(target, receiver);
            if (old == null && ReadsFirst(assign, split)) was = Taken(was, place: false, assign.Left);
            return Set(assign, prop, target, receiver, Operator(assign, [was, value(ValueAs.Operand)]), split);
        }
        // A slot takes its new owner once that exists, then lets go of the one it held (docs/handoff.md).
        if (OwnedContract.IsSlotStore(assign, _model))
        {
            var slot = Expr(assign.Left);
            return assign.Right.IsKind(SyntaxKind.NullLiteralExpression)
                ? new CppCall(Atom("::_own_drop"), [slot])
                : new CppCall(Atom("::_own_put"), [slot, value(ValueAs.Root)]);
        }
        // The LHS must render before the RHS: the async lowering's write-suppression
        // is consumed by the LHS identifier render (see TranslateIdentifier).
        return Stored(assign, Expr(assign.Left), split, old, value);
    }

    // A statement's value goes nowhere, nor does one given to a discard that goes nowhere.
    private static bool Unused(IOperation? stored) => stored?.Parent is Microsoft.CodeAnalysis.Operations.IExpressionStatementOperation
        || stored?.Parent is Microsoft.CodeAnalysis.Operations.ISimpleAssignmentOperation { Target: Microsoft.CodeAnalysis.Operations.IDiscardOperation } dropped
            && dropped.Value == stored && Unused(dropped);

    // The value of an assignment is what was assigned, and a setter's call has none: where the value is used, it is taken first, as the
    // property's type, and stands after the call.
    private CppExpr Set(AssignmentExpressionSyntax assign, IPropertySymbol prop, CppExpr setter, IReadOnlyList<CppExpr> receiver, CppExpr given, bool split)
    {
        if (Unused(_model.GetOperation(assign)))
            return new CppCall(setter, [.. receiver, given]);
        if (!split)
            throw new TranspileException(
                $"`{assign}` at {assign.GetLocation().GetLineSpan()} is not supported - the value of an assignment to a property is used "
                + "where no statement can take it first: assign in a statement of its own");
        var kept = Taken(new CppCast(_typeMapper.MapType(prop.Type), given), place: false, assign.Right);
        return new CppText($"({new CppCall(setter, [.. receiver, kept]).Print()}, {kept.Print()})", CppPrec.Postfix);
    }

    private bool ReadsFirst(AssignmentExpressionSyntax assign, bool split)
        => split && !assign.IsKind(SyntaxKind.SimpleAssignmentExpression)
            && Conflict(EvaluationOf(assign.Left), EvaluationOf(assign.Right));

    // A store into storage: C++ assigns there, unless the old value was read ahead or the operator is one an `enum class` lacks.
    private CppExpr Stored(AssignmentExpressionSyntax assign, CppExpr target, bool split, CppExpr? old, Func<ValueAs, CppExpr> value)
    {
        var readsFirst = old == null && ReadsFirst(assign, split);
        if (old == null && !IsEnumArithmetic(_model, assign) && !readsFirst)
            return new CppAssign(target, assign.OperatorToken.Text, assign.Kind() is SyntaxKind.LeftShiftAssignmentExpression
                or SyntaxKind.RightShiftAssignmentExpression ? Count(assign, value(ValueAs.Root)) : value(ValueAs.Root));
        // a target that would not read the same twice is reached once, and held
        if (!IsRepeatableRead(assign.Left) && !_anchored.ContainsKey(assign.Left))
            target = split ? Taken(target, place: true, assign.Left) : throw TwiceRead(assign, assign.Left);
        var was = old ?? (readsFirst ? Taken(target, place: false, assign.Left) : target);
        return new CppAssign(target, "=", Operator(assign, [was, value(readsFirst ? ValueAs.Operand : ValueAs.Root)]));
    }

    // `++`/`--` on an enum: stored as its value plus or minus one. The old value a postfix step yields has nowhere to wait.
    private CppExpr? EnumStep(ExpressionSyntax step, ExpressionSyntax operand, SyntaxToken op)
    {
        if (!IsEnumArithmetic(_model, step)) return null;
        if (Accessed(operand, _model) != null)
            throw new TranspileException(
                $"`{step}` at {step.GetLocation().GetLineSpan()} steps an enum through a property - assign it the stepped value (`P = P + 1`)");
        var dropped = step.Parent is ExpressionStatementSyntax or ForStatementSyntax
            || step.Parent is ArrowExpressionClauseSyntax { Parent: var body } && _model.GetDeclaredSymbol(body!) is IMethodSymbol { ReturnsVoid: true };
        if (step is PostfixUnaryExpressionSyntax && !dropped)
            throw new TranspileException(
                $"`{step}` at {step.GetLocation().GetLineSpan()} steps an enum where its old value is used - step it in a statement of its own");
        if (!IsRepeatableRead(operand)) throw TwiceRead(step, operand);
        var target = Expr(operand);
        return new CppAssign(target, "=", Operate(step, op.Text[..1], [target, Atom("1")]));
    }

    private static TranspileException TwiceRead(ExpressionSyntax store, ExpressionSyntax target)
        => new($"`{store}` at {store.GetLocation().GetLineSpan()} reads and stores an enum through `{target}`, which cannot be evaluated twice - "
            + "take the target into a local first");

    // ++/-- on a register field would translate through the masked-read path to an
    // increment of an rvalue; the register RMW must be explicit (reg = reg with {...}).
    private void RejectRegisterFieldMutation(ExpressionSyntax operand, SyntaxToken op)
    {
        if ((op.IsKind(SyntaxKind.PlusPlusToken) || op.IsKind(SyntaxKind.MinusMinusToken))
            && operand is MemberAccessExpressionSyntax ma
            && MemberMarkers.RegisterFieldsPrefix(_model.GetTypeInfo(ma.Expression).Type) is not null)
            throw new TranspileException(
                $"'{op.Text}' on register field '{ma.Name}' at {operand.GetLocation().GetLineSpan()}"
                + " - RMW the whole register explicitly: reg = reg with { ... }");
    }

    // `++`/`--` on a property would step the getter's result: only a get-only auto-property in
    // its constructor has storage to step - its backing field. Null for any other operand.
    private string? PropertyStep(ExpressionSyntax step, ExpressionSyntax operand, SyntaxToken op)
    {
        if (!(op.IsKind(SyntaxKind.PlusPlusToken) || op.IsKind(SyntaxKind.MinusMinusToken))
            || _model.GetSymbolInfo(operand).Symbol is not IPropertySymbol { RefKind: RefKind.None, IsIndexer: false } prop
            || MemberMarkers.CppName(prop) != null)
            return null;
        if (prop.SetMethod != null)
            throw new TranspileException(
                $"`{step}` at {step.GetLocation().GetLineSpan()} is not supported - a property is read and written "
                + $"through its accessors: write `{operand} {op.Text[0]}= 1`");
        return CppHeaderGenerator.GetOnlyBacking(prop)!;
    }

    /// <summary>The property a target is written through by its setter: not one whose getter hands out a ref, an indexer, or a native one, whose read is its pinned name (a field, a global).</summary>
    internal static IPropertySymbol? Accessed(ExpressionSyntax target, SemanticModel model)
        => model.GetSymbolInfo(target).Symbol is IPropertySymbol { RefKind: RefKind.None, IsIndexer: false } prop
            && MemberMarkers.CppName(prop) == null ? prop : null;

    /// <summary>Whether a target can be reached for its old value and again for the store: what it is reached through runs no code.</summary>
    internal static bool ReachedTwice(ExpressionSyntax target, SemanticModel model)
        => Accessed(target, model) != null
            ? target is not MemberAccessExpressionSyntax { Expression: var receiver } || IsRepeatableRead(receiver, model)
            : IsRepeatableRead(target, model);

    // An expression that may print more than once: nothing in it runs code or changes state.
    // A getter is a call; an instance [CppName] property is a duck-typed field.
    private bool IsRepeatableRead(ExpressionSyntax e) => IsRepeatableRead(e, _model);

    internal static bool IsRepeatableRead(ExpressionSyntax e, SemanticModel model)
        => !e.DescendantNodesAndSelf().Any(n => n is AssignmentExpressionSyntax or AwaitExpressionSyntax
                or AnonymousFunctionExpressionSyntax
            || n.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression
                or SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression
            || (n is ExpressionSyntax x && model.GetSymbolInfo(x).Symbol switch
            {
                IMethodSymbol m => m.MethodKind != MethodKind.BuiltinOperator,
                IPropertySymbol p => p.IsStatic || MemberMarkers.CppName(p) == null,
                _ => false,
            }));

    // The property a store writes through: named exactly as its read is, less the getter's call.
    private ExpressionSyntax? _accessor;

    // The setter/getter reference for a property, without the call parentheses.
    private CppExpr PropertyTarget(ExpressionSyntax target)
    {
        var outer = _accessor;
        _accessor = target;
        try { return target is MemberAccessExpressionSyntax ma ? Member(ma) : target is IdentifierNameSyntax id ? Atom(TranslateIdentifier(id)) : Expr(target); }
        finally { _accessor = outer; }
    }

    protected virtual string TranslateAwait(AwaitExpressionSyntax awaitExpr)
    {
        // minuteOS await passes the awaited function and its arguments separately:
        //   await Foo(a, b)  ->  await(Foo, a, b)
        if (awaitExpr.Expression is InvocationExpressionSyntax inv)
        {
            return $"await({string.Join(", ", TranslateArguments(inv).Prepend(Callee(inv).Print()))})";
        }
        return $"await({TranslateExpression(awaitExpr.Expression)})";
    }

    private CppExpr Access(MemberAccessExpressionSyntax access, string name)
    {
        var through = Expr(access.Expression);
        return _model.GetSymbolInfo(access.Expression).Symbol is INamespaceOrTypeSymbol ? Atom($"{through.Print()}::{name}")
            : Held.IsEither(access.Expression, _model) ? new CppMember(At(through), "->", name)
            : new CppMember(through,
                access.IsKind(SyntaxKind.PointerMemberAccessExpression) || IsPointerReceiver(access.Expression) ? "->" : ".", name);
    }

    // What a type parameter's value is reached through: the object or the pointer, whichever C++ was given for it.
    private static CppExpr At(CppExpr either) => new CppCall(Atom("::_at"), [either]);

    private CppExpr Member(MemberAccessExpressionSyntax access)
    {
        // [CppName] pins an exact native name. On a static/type member the C#
        // receiver is dropped (a global macro/typedef); on an instance member it
        // is a duck-typed field access through the receiver (structural
        // constraints - the property-call parentheses are dropped too).
        var symbol = _model.GetSymbolInfo(access).Symbol;
        if (MemberMarkers.CppName(symbol) is string cpp)
        {
            return symbol!.IsStatic || symbol is INamespaceOrTypeSymbol ? Atom(cpp) : Access(access, cpp);
        }
        // a type written through its namespace or its container is named in full, like any other (TranslateIdentifier)
        if (FullyNamed(symbol) is { } type) return Atom(_typeMapper.MapObject(_typeMapper.Named(access, type)));

        // An [ExternC] callee is the flat C symbol - the class qualifier dropped.
        if (MemberMarkers.ExternCName(symbol) is string flat)
            return Atom(flat);

        // A C# 14 extension property read `recv.P` lowers to the holder's static
        // getter `Holder::P(recv)` (an instance one's receiver is the getter's parameter).
        if (symbol is IPropertySymbol { ContainingType: { TypeKind: TypeKind.Extension } extProp, IsStatic: var onType })
            return new CppCall(Atom($"{extProp.ContainingType.ToDisplayString().Replace(".", "::")}::{access.Name.Identifier.Text}"),
                onType ? [] : [Expr(access.Expression)]);

        // Register-field read (E.F on a [RegisterFields] view): masked extract.
        if (symbol is IPropertySymbol
            && MemberMarkers.RegisterFieldsPrefix(_model.GetTypeInfo(access.Expression).Type) is string rpfx)
        {
            var f = $"{rpfx}_{access.Name.Identifier.Text}";
            var bits = new CppBinary(new CppBinary(Expr(access.Expression), "&", Atom($"{f}_Msk")), ">>", Atom($"{f}_Pos"));
            return NamedEnum((symbol as IPropertySymbol)?.Type) is { } read ? new CppCast(_typeMapper.MapType(read), bits) : bits;
        }

        // a table's length is its initializer's (the C array is declared without a bound); any other array, and a string, is a span,
        // which counts in `size_t` where C# counts in `int`
        if (access.Name.Identifier.Text == "Length"
            && _model.GetTypeInfo(access.Expression).Type is IArrayTypeSymbol or { SpecialType: SpecialType.System_String })
            return CArrayLength(_model.GetSymbolInfo(access.Expression).Symbol) is { } length
                ? Atom(length.ToString())
                : new CppCast("int", new CppCall(new CppMember(Expr(access.Expression), ".", "Length"), []));

        // a method that is called is the call's to judge, which knows what the map names for it
        if (!(symbol is IMethodSymbol && access.Parent is InvocationExpressionSyntax called && called.Expression == access)) RequirePresent(access, symbol);
        var right = Named(access.Name);
        if (access.Name is GenericNameSyntax generic && symbol is IMethodSymbol && !ObjectModel.Native(symbol.ContainingType))
            right = Given(right, generic);
        // A property read is a getter call.
        var call = symbol is IPropertySymbol && access != _accessor ? "()" : "";

        // base.Member is a qualified access on the base class (property read keeps
        // its getter parentheses); a split-state body reaches the object via __self.
        if (access.Expression is BaseExpressionSyntax)
        {
            var qualified = $"{_model.GetTypeInfo(access.Expression).Type?.Name}::{right}{call}";
            return Atom(_asyncSelf != null && symbol is { IsStatic: false }
                ? $"{_asyncSelf}->{qualified}" : qualified);
        }

        // `this.x` is always emitted as `this->x` - dropping the qualifier breaks
        // whenever a parameter OR local shadows the member. An extension receiver
        // (`self.x`) is `this`, so it takes the same path.
        if (access.Expression is ThisExpressionSyntax || IsReceiver(access.Expression))
            return Atom((_asyncSelf != null ? _asyncSelf + "->" : "this->") + right + call);

        var reached = Access(access, right);
        return call != "" ? new CppCall(reached, []) : reached;
    }

    /// <summary>Translates an invocation's arguments; an argument to a
    /// [CppType]-pinned parameter casts to the pinned type (the C# side
    /// carries pointers as nint in async signatures).</summary>
    // A call whose evaluation the TAC lowering may hoist or whose arguments it may
    // split: one into transpiled source. A native-mapped callee ([CppName],
    // config-mapped, or from a reference assembly) may be a MACRO, which can
    // stringize its argument or (ASSERT in release) not evaluate it at all -
    // hoisting would change behavior.
    protected bool IsHoistableCall(InvocationExpressionSyntax invocation)
        => _model.GetSymbolInfo(invocation).Symbol is IMethodSymbol callee0
            && callee0.DeclaringSyntaxReferences.Length > 0
            && MemberMarkers.CppName(callee0) == null
            && MemberMarkers.CppName(callee0.ContainingType) == null
            && MappedFunction(invocation) == null;

    protected IEnumerable<string> TranslateArguments(InvocationExpressionSyntax invocation)
        => Arguments(invocation).Select(a => a.Print());

    private IEnumerable<CppExpr> Arguments(InvocationExpressionSyntax invocation)
    {
        // Captured eagerly: the Select is lazy and the ambient flag may have been
        // switched (e.g. around the callee render) by the time the args materialize.
        bool native = !IsHoistableCall(invocation);
        var split = _stmtSplit && !native;
        if (!split) RequireOrder(invocation);
        var given = invocation.ArgumentList.Arguments.Select((a, i) =>
        {
            // operand position: a call argument that is itself a call hoists
            // into its own instruction (calls are instructions - docs/tac-ir.md)
            return Given(invocation, i, split
                ? TacIr.Expr(SplitArgument(a, Following(invocation.ArgumentList.Arguments, i)), TacIr.NoDefs)
                : Expr(a.Expression));
        });
        // an extension's receiver is its first argument
        return ExtensionReceiver(invocation) is { } receiver ? given.Prepend(Expr(receiver)) : given;
    }

    private CppExpr Unsplit(ExpressionSyntax e)
    {
        var save = _stmtSplit;
        _stmtSplit = false;
        try { return Expr(e); }
        finally { _stmtSplit = save; }
    }

    // What a call calls, named once for every route (transpiler-architecture.md).
    protected CppExpr Callee(InvocationExpressionSyntax call)
        // a configured function (a native name for a C# method) wins over the receiver
        => MappedFunction(call) is string fn ? Atom(fn)
            : ExtensionCall(call) is { } extension ? extension.Callee
            // the callee builds its own sub-renders (a method group, a receiver) that must not hoist temps to statement scope
            : Unsplit(call.Expression);

    // An extension method's receiver, which is its first argument: the call is the holder's static.
    private ExpressionSyntax? ExtensionReceiver(InvocationExpressionSyntax call)
        => MappedFunction(call) == null ? ExtensionCall(call)?.Receiver
            // a mapped method of a library's instance is a function of it: there is no object in C++ to call it on
            : _model.GetSymbolInfo(call).Symbol is IMethodSymbol { IsStatic: false } library && ObjectModel.Library(library)
                && call.Expression is MemberAccessExpressionSyntax of ? of.Expression : null;

    // The parameter argument `i` lands in: a `params` takes every one from its place on.
    private IParameterSymbol? Parameter(SyntaxNode call, int i)
        => _model.GetSymbolInfo(call).Symbol is not IMethodSymbol { Parameters: { Length: > 0 } taken } ? null
            : i < taken.Length ? taken[i] : taken[^1].IsParams ? taken[^1] : null;

    // The arguments C# wrote for a call, a creation or a chained constructor.
    private static SeparatedSyntaxList<ArgumentSyntax> Written(SyntaxNode call) => call switch
    {
        InvocationExpressionSyntax invoked => invoked.ArgumentList.Arguments,
        BaseObjectCreationExpressionSyntax born => born.ArgumentList?.Arguments ?? default,
        ConstructorInitializerSyntax chained => chained.ArgumentList.Arguments,
        _ => throw new InvalidOperationException(),
    };

    // What argument `i` of a call or a construction is given as, whichever route brought its value: pinned to its parameter's type, safe for a macro.
    private CppExpr Given(SyntaxNode call, int i, CppExpr value)
    {
        var parameter = Parameter(call, i);
        if (Pinned(parameter) is var pinned && (pinned != null || Unsaid(call, parameter) != null))
        {
            var said = Written(call)[i];
            // a string where a C++ type is pinned, or where a native stub does not say `string`: the C literal of one C# knows whole
            if (StringIsView && _model.GetTypeInfo(said.Expression) is var info && (info.Type ?? info.ConvertedType) is { SpecialType: SpecialType.System_String })
            {
                // any other string has no terminator: refused where a C string is surely taken; elsewhere cast to the pin, or left the view for C++ to deduce
                bool surely = pinned != null ? One(parameter!).SpecialType == SpecialType.System_String : Unsaid(call, parameter) is { SpecialType: SpecialType.System_Object };
                value = CString(value, pinned) ?? (surely ? throw new TranspileException(
                        $"`{said}` at {said.GetLocation().GetLineSpan()} is given where a C string is taken, which only the literal of a string C# knows whole can be - "
                        + (Picked(said.Expression)
                            ? "written in its place, where the order of this statement, or an `await` in it, holds it in a temp first: evaluate what its condition reads, or what follows it, into a local"
                            : "a constant, or what a conditional picks among constants: the view any other string is has no terminator")
                        + " (docs/dialect.md)")
                    : pinned != null ? TacIr.Pinned(pinned, value) : value);
            }
            else if (pinned != null)
                // a `ref` or `out` argument is the place itself, which a cast to the type would copy
                value = TacIr.Pinned(said.RefKindKeyword.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword ? pinned + "&" : pinned, value);
        }
        return call is InvocationExpressionSyntax invoked && !IsHoistableCall(invoked) ? MacroArgument(value) : value;
    }

    // The type one argument of a parameter is declared as: a `params` takes them one by one.
    private static ITypeSymbol One(IParameterSymbol parameter)
        => parameter.OriginalDefinition.Type is IArrayTypeSymbol many && parameter.IsParams ? many.ElementType : parameter.OriginalDefinition.Type;

    // What a parameter of a native stub is declared as where it does not say `string` and C's `...` may stand behind it: `object`, or a
    // type parameter of the method that C++ is left to deduce - one a call names, like a class's, is the type C# says.
    private ITypeSymbol? Unsaid(SyntaxNode call, IParameterSymbol? parameter)
        => parameter != null && ObjectModel.NativeMember(parameter.ContainingSymbol) && One(parameter) is var one
            && (one.SpecialType == SpecialType.System_Object || one is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method }
                && call is InvocationExpressionSyntax { Expression: not (GenericNameSyntax or MemberAccessExpressionSyntax { Name: GenericNameSyntax }) })
            ? one : null;

    // The C literal of a whole string, which ends in the terminator a view does not have: bare for a `const char*`, as a macro may take it
    // apart, cast to any other pin. Null for any other value.
    private static CppExpr? CString(CppExpr value, string? pinned) => value switch
    {
        CppString whole when pinned?.Replace(" ", "") is null or "constchar*" => Atom(whole.Literal ?? "nullptr"),
        CppString whole => new CppCast(pinned, Atom(whole.Literal ?? "nullptr")),
        CppCond { Then: { } then } picked when CString(then, pinned) is { } first && CString(picked.Else, pinned) is { } second => new CppCond(picked.If, first, second),
        _ => null,
    };

    // Whether an expression is written as a C string could be: a whole string, or a conditional that picks among them. For a message only.
    private bool Picked(ExpressionSyntax said) => said switch
    {
        ParenthesizedExpressionSyntax within => Picked(within.Expression),
        ConditionalExpressionSyntax pick => Picked(pick.WhenTrue) && Picked(pick.WhenFalse),
        _ => ObjectModel.WholeString(said, _model),
    };

    // What a constructor is given by `new`, `: base(...)` or `: this(...)`: its C++ tag, then each argument as a call's.
    protected List<CppExpr> Constructing(SyntaxNode at, string type, IEnumerable<CppExpr> values)
    {
        var given = values.Select((v, i) => Given(at, i, v)).ToList();
        if (CppConstructors.Argument(_model.GetSymbolInfo(at).Symbol as IMethodSymbol, type) is { } tag) given.Insert(0, Atom(tag));
        return given;
    }

    // A chained constructor's arguments, in its initializer list.
    internal string Chained(ConstructorInitializerSyntax chained, string target)
    {
        RequireOrder(chained);
        return string.Join(", ", Constructing(chained, target, chained.ArgumentList.Arguments.Select(a => Expr(a.Expression))).Select(a => a.Print()));
    }

    // A native callee may be a macro, which ends an argument at a comma no bracket holds: a template's.
    private static CppExpr MacroArgument(CppExpr value)
    {
        var text = value.Print();
        int depth = 0;
        char quote = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (quote != '\0') { if (ch == '\\') i++; else if (ch == quote) quote = '\0'; }
            else if (ch is '"' or '\'') quote = ch;
            else if (ch is '(' or '[' or '{') depth++;
            else if (ch is ')' or ']' or '}') depth--;
            else if (ch == ',' && depth == 0) return Atom($"({text})");
        }
        return value;
    }

    private CppExpr Call(InvocationExpressionSyntax invocation)
    {
        // a name no string view was made of (Whole): the literal, left for C++ to make of it what the type map says a string is
        if (invocation.Expression is IdentifierNameSyntax { Identifier.Text: "nameof" }
            && _model.GetConstantValue(invocation) is { HasValue: true, Value: string nm })
            return Atom($"\"{nm}\"");
        CheckOwnedReceipt(invocation);
        using var anchors = _stmtSplit && IsHoistableCall(invocation) ? AnchorCallee(invocation) : null;
        // lazy: the callee renders first, and an intrinsic renders its own arguments
        var args = Arguments(invocation);
        if (MappedFunction(invocation) == null && ExtensionCall(invocation) == null)
        {
            // an unsafe intrinsic builds its own sub-renders (punning casts, possibly lambdas) that must not hoist temps to statement scope
            var save = _stmtSplit;
            _stmtSplit = false;
            var intrinsic = UnsafeIntrinsic(invocation);
            _stmtSplit = save;
            if (intrinsic != null)
            {
                // it renders its own arguments, side by side; a method group prints as its member's name alone
                RequireOrder(invocation, [.. invocation.ArgumentList.Arguments.Where(a => !_model.GetConversion(a.Expression).IsMethodGroup).Select(EvaluationOf)]);
                return intrinsic;
            }
        }
        if (MappedFunction(invocation) == null) RequirePresent(invocation, _model.GetSymbolInfo(invocation).Symbol);
        return new CppCall(Callee(invocation), args.ToList());
    }

    // The framework is not there when the program runs: a member of it that no rule here writes, of a type the type map gives no C++ type
    // and itself not named there, would be emitted by its C# name, which nothing in the C++ answers to.
    private void RequirePresent(ExpressionSyntax at, ISymbol? member)
    {
        // an interface's member is whatever implements it, which C++ finds by its name
        if (member is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.ReducedExtension } or IPropertySymbol or IFieldSymbol
            && ObjectModel.Library(member) && !_typeMapper.Maps(member.ContainingType) && !(member.IsAbstract && member.ContainingType.TypeKind == TypeKind.Interface))
            throw new TranspileException(
                $"`{at}` at {at.GetLocation().GetLineSpan()} uses `{member.ContainingType.ToDisplayString()}.{member.Name}`, which is the .NET library's: "
                + "it is not there when the program runs, and nothing stands for it here (docs/dialect.md)");
    }

    // An extension's receiver is its first parameter (GenerateParameterList): the call is the holder's static.
    private (CppExpr Callee, ExpressionSyntax? Receiver)? ExtensionCall(InvocationExpressionSyntax invocation)
    {
        if (_model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol im || MemberMarkers.ExtensionHolder(im) is not { } holder
            || invocation.Expression is not MemberAccessExpressionSyntax ema) return null;
        var called = CppNames.Of(im, _model.Compilation);
        if (ema.Name is GenericNameSyntax generic && !ObjectModel.Native(holder))
            called = Given(called, generic);
        return (Atom($"{holder.ToDisplayString().Replace(".", "::")}::{called}"), im.IsStatic ? null : ema.Expression);
    }

    // System.Runtime.CompilerServices.Unsafe (plus the injected MinuteOS.Ptr) is
    // the C# surface for the reinterpretation C++ writes as casts (union punning,
    // header backrefs, untyped-memory <-> class-pointer conversions).
    private CppExpr? UnsafeIntrinsic(InvocationExpressionSyntax invocation)
    {
        if (_model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol m)
            return null;

        CppExpr Arg(int i) => Expr(invocation.ArgumentList.Arguments[i].Expression);
        IEnumerable<CppExpr> From(int i) => invocation.ArgumentList.Arguments.Skip(i).Select(a => Expr(a.Expression));
        string T(int i) => _typeMapper.MapType(m.TypeArguments[i]);
        if (m.ContainingType.ToDisplayString() is "MinuteOS.Ptr" or "System.Runtime.CompilerServices.Unsafe"
            && m.TypeArguments.FirstOrDefault(ObjectModel.IsReferenceClass) is { } fenced && !MemberMarkers.IsCollected(fenced))
            throw new TranspileException(
                $"`{invocation.Expression}` at {invocation.GetLocation().GetLineSpan()} on `{fenced.Name}`, a reference class - the Ptr "
                + "and Unsafe surfaces make or erase addresses the ownership analysis cannot see: mark the class [ByVal] (docs/byref.md)");

        if (m.ContainingType.ToDisplayString() == "MinuteOS.Ptr")
            return m.Name switch
            {
                "Cast" => new CppCast($"{T(0)}*", Arg(0)),
                "Of" => Arg(0),
                "Construct" => new CppNew(Arg(0), new CppCall(Atom(T(0)), [.. From(1)])),
                _ => null,
            };

        if (m.ContainingType.ToDisplayString() == "MinuteOS.KernelTask" && m.Name == "Run")
        {
            // the method-group argument names the member; obj's type qualifies it (AsyncClassifier.ValidateStart)
            var target = (IMethodSymbol)_model.GetSymbolInfo(invocation.ArgumentList.Arguments[1].Expression).Symbol!;
            // _drTaskRun binds the call synchronously: it names the member directly
            // (obj->method(Root(), args...)) rather than passing a method pointer.
            return new CppCall(Atom("_drTaskRun"), [MacroArgument(Arg(0)), Atom(CppNames.Of(target, _model.Compilation)), .. From(2).Select(MacroArgument)]);
        }

        if (m.ContainingType.ToDisplayString() == "MinuteOS.Va")
            return m.Name switch
            {
                "Arg" => new CppCall(Atom("va_arg"), [Arg(0), Atom(T(0))]),
                "Ptr" => new CppCall(Atom("va_arg"), [Arg(0), Atom($"{T(0)}*")]),
                "Copy" => new CppCall(Atom("va_copy"), [Arg(0), Arg(1)]),
                "End" => new CppCall(Atom("va_end"), [Arg(0)]),
                _ => null,
            };

        if (m.ContainingType.ToDisplayString() != "System.Runtime.CompilerServices.Unsafe")
            return null;

        CppExpr At() => new CppUnary("*", new CppCast($"{T(0)}*", Arg(0)));
        return m.Name switch
        {
            // As<TFrom, TTo>(ref x): the same storage viewed as TTo (assignable)
            "As" when m.TypeArguments.Length == 2 => new CppCast($"{T(1)}&", Arg(0)),
            // Read<T>(p) / Write<T>(p, v): typed access through an untyped pointer
            "Read" => At(),
            "Write" => new CppAssign(At(), "=", Arg(1)),
            // AsPointer<T>(ref x): the address of an lvalue
            "AsPointer" => new CppUnary("&", Arg(0)),
            "SizeOf" => Atom($"sizeof({T(0)})"),
            _ => throw new TranspileException(
                $"Unsupported Unsafe.{m.Name} at {invocation.GetLocation().GetLineSpan()}"),
        };
    }

    // What the type map names for a call. `<>` in it takes the first parameter's type: C# chose the overload, and C++ is told which.
    protected string? MappedFunction(InvocationExpressionSyntax invocation)
        => _model.GetSymbolInfo(invocation).Symbol is IMethodSymbol m
            && _typeMapper.Map.Functions.TryGetValue($"{m.ContainingType.ToDisplayString()}.{m.Name}", out var fn)
            ? fn.EndsWith("<>") && (m.GetConstructedReducedFrom() ?? m).Parameters is [var first, ..] ? $"{fn[..^1]}{_typeMapper.MapType(first.Type)}>" : fn : null;

    // A [Collected] allocation may suspend (the collector's safepoint, docs/gc.md),
    // so only the frame lowering may realize it - as the awaitable alloc plus a
    // placement-construct (GcAllocPart/GcNewPart). Reaching the plain translator
    // means the creation sits where that lowering never looks.
    protected TranspileException CollectedNewUnlowered(BaseObjectCreationExpressionSyntax creation)
        => new($"`new {_model.GetTypeInfo(creation).Type!.Name}` at {creation.GetLocation().GetLineSpan()} - a [Collected] "
            + "allocation may suspend, so it is lowered only inside an async method's own body (not a [Worker], a lambda, "
            + "a local function, a field initializer or a sync method), in a statement the frame lowering splits "
            + "(docs/gc.md)");

    private CppExpr Creation(BaseObjectCreationExpressionSyntax creation)
    {
        var type = _model.GetTypeInfo(creation).Type;
        if (MemberMarkers.IsCollected(type))
            throw CollectedNewUnlowered(creation);
        // a register view built from its fields is their `|`; unlisted fields are zero
        if (MemberMarkers.RegisterFieldsPrefix(type) is string pfx)
            return RegisterInit(creation.Initializer, pfx) is { Count: > 0 } fields ? Or(fields.Select(f => f.Value)) : Atom("0");
        if (InlineMembers.IsBirth(creation, _model))
            return Constructed(creation);
        if (SiteNew(creation) is { } site)
            return site;
        // A `new` used as a pointer (T?) is an owned heap allocation. The
        // materialized local shape (`T? x = new T()`) renders its backing value
        // here and is handled by EmitOwnedNew; a `new` flowing into any other
        // pointer target - a return, a field/assignment, an argument - escapes its
        // scope and needs Tier 1, so fail loud rather than emit a value where a
        // pointer is required (docs/memory.md).
        if (!(creation.Parent is EqualsValueClauseSyntax
                { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax } local } }
                && ObjectModel.IsPointer(local.Type, _model))
            && Held.Target(creation, _model))
        {
            // The producer half of Tier-1 return-transfer (docs/memory.md): a `new`
            // returned from an [Owned] method - or assigned to an [Owned] field in
            // its constructor - is pool-allocated and placement-constructed, handing
            // an owner onward. Any other pointer target still needs a release
            // placement Tier 1 does not yet emit - fail loud.
            if (IsOwnedSink(creation))
                return PoolNew(creation);
            if (IsBorrowedTemporary(creation))
                return Temporary(creation);
            throw new TranspileException(
                $"heap `{(creation is ObjectCreationExpressionSyntax named ? $"new {named.Type}" : "new()")}` at "
                + $"{creation.GetLocation().GetLineSpan()} flows into a pointer (T?) "
                + "target that carries no ownership - make every return of the enclosing method an owned source "
                + "so it is inferred as a producer, pin it [Owned], or hand the value to an [Owned] "
                + "parameter/field (docs/memory.md)");
        }
        var value = Constructed(creation);
        return creation is ImplicitObjectCreationExpressionSyntax && value.Args.Count == 0 ? Empty(creation) : value;
    }

    // A read of an inline member (docs/byref.md) is the embedded object's address, as the field's declared type.
    private CppExpr InlineRead(ExpressionSyntax e, CppExpr lvalue)
    {
        if (_model.GetSymbolInfo(e).Symbol is not IFieldSymbol f || InlineMembers.CreatedType(f) is not { } created)
            return lvalue;
        // `&Base::e` alone would be a pointer to member
        if (e is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } && _asyncSelf == null)
            lvalue = Atom("this->" + lvalue.Print());
        CppExpr address = InlineMembers.IsRaw(f) ? new CppCast($"{_typeMapper.MapObject(created)}*", lvalue) : new CppUnary("&", lvalue);
        // C# bound the members that follow against the declared type, not the created one
        return SymbolEqualityComparer.Default.Equals(created, ObjectModel.Pointee(f.Type))
            ? address
            : new CppCall(Atom($"static_cast<{_typeMapper.MapType(f.Type)}>"), [address]);
    }

    /// <summary>The value a `new` constructs: `T(args)` of the created type.</summary>
    protected CppCall Constructed(BaseObjectCreationExpressionSyntax born)
    {
        // No C++ equivalent in expression position - dropping the member
        // assignments would compile and run with default-valued members.
        if (born.Initializer != null)
            throw new TranspileException(
                $"Object initializer at {born.GetLocation().GetLineSpan()} is not supported - assign the members after construction");
        var type = _typeMapper.MapObject(_typeMapper.Written(born, _model.GetTypeInfo(born).Type!));
        // a type parameter may be a pointer where it is instantiated, and `T()` of one is null: `_made` has C++ refuse it there
        return _model.GetTypeInfo(born).Type is ITypeParameterSymbol ? new CppCall(Atom(type), [new CppCall(Atom($"::_made<{type}>"), [])])
            : new CppCall(Atom(type), Constructing(born, type, CreationArguments(born.ArgumentList)));
    }

    // The creation whose arguments split: the one the splitter is rendering, never one nested in a folded operand.
    private BaseObjectCreationExpressionSyntax? _splitCreation;

    private List<CppExpr> CreationArguments(BaseArgumentListSyntax? list)
    {
        bool split = list != null && list.Parent == _splitCreation;
        if (!split && list?.Parent is { } printed) RequireOrder(printed);
        return list?.Arguments.Select((a, i) => split
            ? TacIr.Expr(SplitArgument(a, Following(list.Arguments, i)), TacIr.NoDefs)
            : Expr(a.Expression)).ToList() ?? [];
    }

    // A pool-allocated owner (docs/memory.md Tier 1): raw memory from the type's
    // size-class pool, placement-constructed in place, yielding a `T*` the caller
    // owns. `MemPoolGet<T>()` is the same allocator async frames already use.
    private CppExpr PoolNew(BaseObjectCreationExpressionSyntax creation)
    {
        RejectKeptThis(creation);
        return new CppNew(Atom($"::MemPoolGet<{_typeMapper.MapObject(_typeMapper.Written(creation, _model.GetTypeInfo(creation).Type!))}>()->Alloc()"),
            Constructed(creation));
    }

    // Receipt invocations the middle end sanctioned with a placed release (the
    // built body carries them; RestoreBuilt loads them before the body prints).
    protected readonly HashSet<SyntaxNode> _ownedReceipts = new();

    // The owned-return oracle: pinned [Owned] plus the middle end's bottom-up
    // inference (docs/memory.md Tier 1 slice 5). The emitter wires it to
    // MiddleEnd.OwnsReturn; a bare generator falls back to the pins alone.
    internal Func<IMethodSymbol, bool>? OwnsReturnOracle { get; set; }
    private bool OwnsReturn(IMethodSymbol? m)
        => m != null && (OwnsReturnOracle?.Invoke(m) ?? MemberMarkers.IsOwnedReturn(m));

    // An [Owned] call yields an owner the receiving scope must release. A receipt
    // the middle end placed a release for is sanctioned; pure pass-through (the
    // call is directly returned from another [Owned] member) transfers the
    // obligation onward; anything else - stored, passed, discarded - needs a
    // placement Tier 1 does not yet emit, so fail loud rather than leak silently
    // (docs/memory.md). Guards both call-render routes: the direct one and the
    // hoisted-operand one, which lowers through its own TAC path.
    private void CheckOwnedReceipt(InvocationExpressionSyntax invocation)
    {
        if (!_ownedReceipts.Contains(invocation)
            && _model.GetSymbolInfo(invocation).Symbol is IMethodSymbol callee
            && OwnsReturn(callee)
            && !IsOwnedSink(invocation))
            throw new TranspileException(
                $"result of owned call `{invocation.Expression}` at {invocation.GetLocation().GetLineSpan()} is "
                + "received into a scope that must release it - Tier-1 consumer release placement not yet supported (docs/memory.md)");
    }

    private bool IsOwnedSink(ExpressionSyntax e)
        => IsOwnedReturnContext(e) || IsOwnedFieldCtorAssign(e) || OwnedContract.IsOwnedArgument(e, _model)
        || (e.Parent is AssignmentExpressionSyntax store && store.Right == e && OwnedContract.IsSlotStore(store, _model));

    // The [Owned]-field definite-assignment write in a constructor of the
    // field's own type - the one place an owned value lands in a field
    // (docs/memory.md slice 3); OwnedContract has already enforced its
    // exactly-once shape, so recognizing the shape here is sound.
    private bool IsOwnedFieldCtorAssign(ExpressionSyntax rhs)
        => rhs.Parent is AssignmentExpressionSyntax { Parent: ExpressionStatementSyntax { Parent: BlockSyntax
                { Parent: ConstructorDeclarationSyntax ctor } } } a
        && a.Right == rhs && a.IsKind(SyntaxKind.SimpleAssignmentExpression)
        && _model.GetSymbolInfo(a.Left).Symbol is IFieldSymbol fld && MemberMarkers.IsOwnedField(fld)
        && _model.GetDeclaredSymbol(ctor) is IMethodSymbol cm
        && SymbolEqualityComparer.Default.Equals(cm.ContainingType, fld.ContainingType);

    /// <summary>A birth site's placement construction, or null for any other
    /// `new`: only a built body knows its sites (docs/byref.md).</summary>
    protected virtual CppExpr? SiteNew(BaseObjectCreationExpressionSyntax creation) => null;

    /// <summary>Whether emitted text needs the ABI floor's header. The text is
    /// the witness: bodies render through generators that share no flag.</summary>
    internal static bool UsesAbiFloor(string text, bool slots)
        => text.Contains("MemPoolGet<") || text.Contains("_temporary(") || text.Contains("new (__own_") || slots && s_slotFloor.IsMatch(text);

    /// <summary>Whether emitted text reaches or makes a type parameter's value through `::_at` or `::_made`, whose header it then needs.</summary>
    internal static bool UsesEither(string text) => s_either.IsMatch(text);

    internal const string EitherInclude = "base/Either.h";
    private static readonly Regex s_either = new(@"(?<![A-Za-z0-9_>])::_(at\(|made<)");

    // not a longer name that ends like one of the floor's
    private static readonly Regex s_slotFloor = new(@"(?<![A-Za-z0-9_>])::_own_(put|drop|take)\(");

    /// <summary>The escape summary (MiddleEnd.Escapes); a bare generator has
    /// none and treats every callee as keeping what it is passed.</summary>
    internal EscapeOracle? EscapesOracle { get; set; }

    /// <summary>The quiet-callee summary (MiddleEnd.Quiet); a bare generator has
    /// none and takes every call for one that may change what an operand reads.</summary>
    internal Func<IMethodSymbol, bool>? QuietOracle { get; set; }

    // A `new` passed to a parameter the callee only borrows is a temporary
    // (docs/byref.md) - unless something can hold it past the call: an awaitable
    // callee's activation, or the splitter in a statement that awaits.
    private bool IsBorrowedTemporary(BaseObjectCreationExpressionSyntax creation)
        => creation.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call }
        && EscapesOracle is { } escapes && !TacEscape.PointerUseEscapes(creation, _model, escapes)
        && _model.GetSymbolInfo(call).Symbol is IMethodSymbol { IsAsync: false } callee
        && callee.ReturnType.ContainingNamespace?.ToDisplayString() != "System.Threading.Tasks"
        && (creation.FirstAncestorOrSelf<StatementSyntax>() ?? (SyntaxNode?)creation.FirstAncestorOrSelf<ArrowExpressionClauseSyntax>())
            ?.DescendantNodes().OfType<AwaitExpressionSyntax>().Any() != true;

    private CppExpr Temporary(BaseObjectCreationExpressionSyntax creation)
    {
        RejectKeptThis(creation);
        return new CppCall(Atom("_temporary"), [Constructed(creation)]);
    }

    private void RejectKeptThis(BaseObjectCreationExpressionSyntax creation)
        => TacEscape.RejectKeptThis(creation, _model, EscapesOracle ?? ((_, _, _) => true));

    // Whether an expression is the return value of an enclosing [Owned] member -
    // the one context where an owned pointer flows out without a local release
    // obligation (the ownership transfers to the caller). Stops at a lambda
    // boundary (its return type is inferred, its ownership contract unknown).
    private bool IsOwnedReturnContext(ExpressionSyntax e)
    {
        if (e.Parent is not (ReturnStatementSyntax or ArrowExpressionClauseSyntax))
            return false;
        foreach (var a in e.Ancestors())
            switch (a)
            {
                case AnonymousFunctionExpressionSyntax: return false;
                case MethodDeclarationSyntax or LocalFunctionStatementSyntax or AccessorDeclarationSyntax:
                    return OwnsReturn(_model.GetDeclaredSymbol(a) as IMethodSymbol);
            }
        return false;
    }

    // ---- register field views ([RegisterFields(prefix)]): a [CppName("uint32_t")]
    // struct whose properties name one hardware register's fields; every member
    // lowers through the CMSIS <prefix>_<FIELD>_Pos/_Msk defines. ----

    /// <summary>An object/with initializer's `F = v` entries: each field's mask, and its value positioned and masked.</summary>
    private List<(CppExpr Mask, CppExpr Value)> RegisterInit(InitializerExpressionSyntax? init, string pfx)
        => init?.Expressions.Select(e =>
        {
            if (e is not AssignmentExpressionSyntax a || a.Left is not IdentifierNameSyntax f)
                throw new TranspileException(
                    $"Register view initializer entry '{e}' at {e.GetLocation().GetLineSpan()} must be 'Field = value'");
            var name = $"{pfx}_{f.Identifier.Text}";
            return ((CppExpr)Atom($"{name}_Msk"), Positioned(Expr(a.Right), name, f));
        }).ToList() ?? [];

    private static CppExpr Or(IEnumerable<CppExpr> values) => values.Aggregate((l, r) => new CppBinary(l, "|", r));

    // A field declared as an enum is that enum in C# and bits of the register's word in C++, which no `enum class` shifts
    // into: it goes there as its underlying type, as it does to any arithmetic (Operate).
    private CppExpr Positioned(CppExpr value, string field, SimpleNameSyntax named)
        => new CppBinary(new CppBinary(NamedEnum((_model.GetSymbolInfo(named).Symbol as IPropertySymbol)?.Type) is { } stored
            ? new CppCast(_typeMapper.MapType(stored.EnumUnderlyingType!), value) : value, "<<", Atom($"{field}_Pos")), "&", Atom($"{field}_Msk"));

    /// <summary>`v with { F = x, ... }` as a value: masked merge over v.</summary>
    private CppExpr RegisterWith(WithExpressionSyntax w, string pfx)
    {
        var fields = RegisterInit(w.Initializer, pfx);
        var from = Expr(w.Expression);
        return fields.Count == 0 ? from
            : fields.Aggregate((CppExpr)new CppBinary(from, "&", new CppUnary("~", Or(fields.Select(f => f.Mask)))),
                (merged, f) => new CppBinary(merged, "|", f.Value));
    }

    // The receiver of the C# 14 extension block whose member is being emitted out of
    // line; prepended to the parameter list so the definition matches the declaration.
    protected ParameterSyntax? _extensionReceiver;

    protected string GenerateParameterList(ParameterListSyntax paramList)
    {
        var parms = new List<string>();
        if (_extensionReceiver is { Type: not null } recv)
            parms.Add(Declare(MemberMarkers.CppTypeOf(recv, _model) ?? MapType(recv.Type), recv.Identifier.Text));
        foreach (var p in paramList.Parameters)
        {
            // Default arguments belong only on the header declaration, never the definition.
            if (p.Type != null) parms.Add(Declare(p));
        }
        return string.Join(", ", parms);
    }

    // A lambda's parameter may have no declared type, which C++ writes `auto`.
    private string Declare(ParameterSyntax p, bool byRef = true)
    {
        var type = MemberMarkers.CppTypeOf(p, _model) ?? (p.Type != null ? MapType(p.Type) : "auto");
        if (MemberMarkers.IsConstPointer(p, _model)) type = "const " + type;
        bool isRef = byRef && p.Modifiers.Any(m => m.IsKind(SyntaxKind.RefKeyword) || m.IsKind(SyntaxKind.OutKeyword));
        return Declare(type + (isRef ? "&" : ""), p.Identifier.Text);
    }

    protected static bool HasModifier(MemberDeclarationSyntax member, SyntaxKind kind)
        => member.Modifiers.Any(m => m.IsKind(kind));

    protected virtual void WriteLine(string line)
        => _sb.AppendLine($"{new string(' ', _indent * 4)}{line}");

    protected void WriteComment(string comment) => WriteLine($"// {comment}");
}
