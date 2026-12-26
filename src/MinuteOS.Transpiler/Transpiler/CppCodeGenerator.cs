using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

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
        => $"__case_{CurrentSwitchId}_{Sanitize(_model.GetConstantValue(caseValue).Value?.ToString() ?? "")}";
    protected string DefaultGotoLabel() => $"__case_{CurrentSwitchId}_default";
    private static string Sanitize(string s) => new(s.Where(char.IsLetterOrDigit).ToArray());

    /// <summary>Resolves a type syntax to its symbol and maps it to C++.</summary>
    protected string MapType(TypeSyntax syntax)
    {
        // T? on a user class is a pointer (T*); object/string carry their own null
        // representation (void*/Span), so the annotation adds no extra pointer.
        if (syntax is NullableTypeSyntax n && _model.GetTypeInfo(n.ElementType).Type is { IsReferenceType: true, SpecialType: SpecialType.None } pointee)
            return ObjectModel.IsPointer(pointee) ? MapType(n.ElementType) : MapType(n.ElementType) + "*";
        if (syntax is RefTypeSyntax r)
            return MapType(r.Type) + "&";
        var symbol = _model.GetTypeInfo(syntax).Type;
        if (symbol == null || symbol is IErrorTypeSymbol)
            throw new TranspileException(
                $"Could not resolve type '{syntax}' at {syntax.GetLocation().GetLineSpan()}");
        return _typeMapper.MapType(symbol);
    }

    protected string MapObject(TypeSyntax syntax) => _typeMapper.MapObject(_model.GetTypeInfo(syntax).Type!);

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
        => WriteLine(_continueRewrite.Count > 0 && _continueRewrite.Peek() is string l ? $"goto {l};" : "continue;");

    // The continue target of each enclosing loop: a rewritten do-while's tail
    // label, null where plain `continue` is correct. The async block printer
    // pushes around its folded loop chains for the same binding.
    protected readonly Stack<string?> _continueRewrite = new();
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
        // A compile-time-constant subexpression has no runtime step to observe, and
        // splitting it only perturbs the backend - fold it whole.
        if (_model.GetConstantValue(e).HasValue) return new TacLeaf(Expr(e));
        TacVal v;
        // evaluated by a step of its own, into a value nothing later can change
        bool settled = true;
        // Statement-level splitting propagates only into an invocation (its arguments may
        // split - SplitExpr is statement-level by contract); any other leaf renders with
        // splitting off, so a lambda body can never have computation hoisted out to statement scope.
        TacVal Whole()
        {
            var save = _stmtSplit;
            _stmtSplit = e is InvocationExpressionSyntax;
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
            {
                var l = SplitVal(b.Left, operand: true, EvaluationOf(b.Right));
                var r = SplitVal(b.Right, operand: true);
                v = EmitStep(new TacBin(_tempN++, b.OperatorToken.Text, l, r, b, EnumCasts(b)));
                break;
            }
            case PrefixUnaryExpressionSyntax u when u.Kind() is SyntaxKind.UnaryMinusExpression
                    or SyntaxKind.UnaryPlusExpression or SyntaxKind.BitwiseNotExpression
                    or SyntaxKind.LogicalNotExpression:
                v = EmitStep(new TacUn(_tempN++, u.OperatorToken.Text, SplitVal(u.Operand, operand: true), u, EnumCasts(u)));
                break;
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
                var whenTrue = CaptureArm(ce.WhenTrue);
                var whenFalse = CaptureArm(ce.WhenFalse);
                v = EmitCond(new TacCond(dst, TacShape.Conditional, ExprCppType(ce),
                    cond.Steps, cond.Value, whenTrue, whenFalse, OrderMatters(ce), ce));
                settled = v is TacTemp && _tacCapture == null;
                break;
            }
            case CastExpressionSyntax c:
                v = EmitStep(new TacCast(_tempN++, MapType(c.Type), SplitVal(c.Expression, operand: true), c));
                break;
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
                var callArgs = new List<TacArg>();
                using (AnchorCallee(hi))
                {
                    var save = _stmtSplit;
                    _stmtSplit = false;
                    if (ExtensionCall(hi) is { } extension)
                    {
                        callee = extension.Callee;
                        callArgs.Add(new TacArg(new TacLeaf(Expr(extension.Receiver)), null));
                    }
                    else callee = Expr(hi.Expression);
                    _stmtSplit = save;
                }
                var sym = _model.GetSymbolInfo(hi).Symbol as IMethodSymbol;
                for (int ai = 0; ai < arguments.Count; ai++)
                {
                    string? pin = sym != null && ai < sym.Parameters.Length
                        && sym.Parameters[ai].DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is ParameterSyntax ps
                        ? MemberMarkers.CppTypeOf(ps, _model.Compilation.GetSemanticModel(ps.SyntaxTree)) : null;
                    callArgs.Add(new TacArg(CallArgument(arguments[ai], Following(arguments, ai)), pin));
                }
                v = EmitStep(new TacCall(_tempN++, callee, callArgs, hi));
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
        return settled || !Conflict(EvaluationOf(e), after) ? v : EmitStep(new TacTake(_tempN++, v, place || IsObject(e), e));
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

    // A brace list as an argument compiles and means something else: a span parameter takes
    // `{ 0, 2 }` for pointer and length (docs/tac-ir.md, residue 7).
    private TacVal CallArgument(ArgumentSyntax a, Evaluation after)
        => a.Expression is CollectionExpressionSyntax or ArrayCreationExpressionSyntax or ImplicitArrayCreationExpressionSyntax
            ? throw new TranspileException(
                $"`{a}` at {a.GetLocation().GetLineSpan()} is not supported - a list of values as a call's argument "
                + "has no C++ spelling that means the same (docs/tac-ir.md)")
            : SplitArgument(a, after);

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
        if (_evaluations.TryGetValue(e, out var known)) return known;
        if (_model.GetConstantValue(e).HasValue) return _evaluations[e] = Evaluation.Nothing;
        var (effect, read, written) = (Effect.None, new HashSet<ISymbol>(SymbolEqualityComparer.Default), new HashSet<ISymbol>(SymbolEqualityComparer.Default));
        void Does(Effect one) { if (one > effect) effect = one; }
        HashSet<ISymbol>? exposed = null;
        bool Private(ISymbol? s) => MiddleEnd.IsOwnLocal(s) && !(exposed ??= Exposed(e)).Contains(s!);
        // a lambda's body runs when it is called, not where it is written
        foreach (var n in e.DescendantNodesAndSelf(n => n is not AnonymousFunctionExpressionSyntax).OfType<ExpressionSyntax>())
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
        return _evaluations[e] = new Evaluation(effect, read, written);
    }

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
            // an extension's receiver prints as its first argument
            || i.Expression is MemberAccessExpressionSyntax && _model.GetSymbolInfo(i).Symbol is IMethodSymbol m
                && MemberMarkers.ExtensionHolder(m) != null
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
        && e.DescendantNodesAndSelf(n => n is not AnonymousFunctionExpressionSyntax).Any(OperandsUnordered);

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

    private TacArm CaptureArm(ExpressionSyntax e)
    {
        var prev = _tacCapture;
        var buf = new List<TacInstr>();
        _tacCapture = buf;
        var v = SplitVal(e, operand: true);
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
    {
        // a target-typed conditional has no type of its own, only the one it converts to
        var info = _model.GetTypeInfo(e);
        var t = info.Type ?? info.ConvertedType
            ?? throw new TranspileException(
                $"Could not resolve type of '{e}' at {e.GetLocation().GetLineSpan()}");
        return _typeMapper.MapType(t);
    }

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
            ReturnStatementSyntax or ArrowExpressionClauseSyntax
                => EnclosingReturnType(e) is { Parent: var member } && !AsyncResult(member, out _),
            // a constructor's argument says its type: `{}` there is whatever a constructor of that count takes, C++'s copy among them
            ArgumentSyntax { Parent.Parent: BaseObjectCreationExpressionSyntax or ConstructorInitializerSyntax } => false,
            ArgumentSyntax or CastExpressionSyntax or InitializerExpressionSyntax => true,
            _ => false,
        };
        if (initializes) return new CppBraces();
        var type = _model.GetTypeInfo(value).Type!;
        // null or an empty object: Roslyn's annotation of a `default` is flow state, so the declared target decides
        if (type.IsReferenceType)
            type = type.WithNullableAnnotation(value is DefaultExpressionSyntax { Type: NullableTypeSyntax } || TargetIsPointer(e)
                ? NullableAnnotation.Annotated : NullableAnnotation.NotAnnotated);
        return Atom($"({_typeMapper.MapType(type)}){{}}");
    }

    private bool AsyncResult(SyntaxNode? member, out ITypeSymbol? result)
    {
        result = member is MethodDeclarationSyntax method
            && _model.GetDeclaredSymbol(method) is { IsAsync: true, ReturnType: INamedTypeSymbol { TypeArguments: [var word] } } ? word : null;
        return result != null;
    }

    // A C# enum is a C++ `enum class`, which has no arithmetic and compares only with itself: an operator on one runs
    // on its underlying type, written out. Comparisons stay: both sides are the enum once the constant 0 is cast (Expr).
    private CppCasts EnumCasts(ExpressionSyntax op)
    {
        if (EnumArithmetic(_model, op) is not { Parameters: var operands } builtin) return default;
        string? Under(ITypeSymbol t) => t is INamedTypeSymbol { EnumUnderlyingType: { } under } ? _typeMapper.MapType(under) : null;
        // the result goes back to the type C# gives it, the enum or - for a difference of two - what underlies it: C++ would leave an `int`
        return new(Under(operands[0].Type), operands.Length > 1 ? Under(operands[1].Type) : null, _typeMapper.MapType(builtin.ReturnType));
    }

    // The built-in operator of an enum that `op` applies, comparisons aside; null for anything else. An enum the native side
    // declares is its header's: what it is there (an enum, an integer) and which operators it has is not this side's to know.
    internal static IMethodSymbol? EnumArithmetic(SemanticModel model, ExpressionSyntax op)
        => op.Kind() is not (SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression or SyntaxKind.LessThanExpression
                or SyntaxKind.LessThanOrEqualExpression or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression)
            && model.GetSymbolInfo(op).Symbol is IMethodSymbol { MethodKind: MethodKind.BuiltinOperator } builtin
            && builtin.Parameters.Any(o => o.Type.TypeKind == TypeKind.Enum && !ObjectModel.Native(o.Type as INamedTypeSymbol)) ? builtin : null;

    // The C++ expression for a C# one: a node, or the text a translator still renders whole.
    protected CppExpr Expr(ExpressionSyntax expr)
    {
        if (_anchored.TryGetValue(expr, out var temp)) return temp;
        return ZeroAsEnum(_model, expr) is { } en ? new CppCast(_typeMapper.MapType(en), Node(expr)) : Node(expr);
    }

    // The enum a constant 0 becomes by itself, which C++ wants told: not a native one (its header's), nor where it meets a register field (a word).
    internal static ITypeSymbol? ZeroAsEnum(SemanticModel model, ExpressionSyntax zero)
        => model.GetConversion(zero) is { IsEnumeration: true, IsImplicit: true } && model.GetTypeInfo(zero).ConvertedType is INamedTypeSymbol en
            && !ObjectModel.Native(en)
            && !(zero.Parent switch
                {
                    AssignmentExpressionSyntax a when a.Right == zero => a.Left,
                    BinaryExpressionSyntax b => b.Left == zero ? b.Right : b.Left,
                    _ => null,
                } is { } other && MemberMarkers.RegisterFieldsPrefix(model.GetSymbolInfo(other).Symbol?.ContainingType) != null)
            ? en : null;

    private CppExpr Node(ExpressionSyntax expr)
    {
        RequireOperator(expr);
        switch (expr)
        {
            // `a ?? b` on a T? (a pointer per the contract) is a null-guarded pick: GNU `?:` reads `a` once.
            case BinaryExpressionSyntax coalesce when coalesce.IsKind(SyntaxKind.CoalesceExpression):
                return new CppCond(Expr(coalesce.Left), null, Expr(coalesce.Right));
            case BinaryExpressionSyntax bin:
                RequireOrder(bin);
                return EnumCasts(bin).Binary(Expr(bin.Left), bin.OperatorToken.Text, Expr(bin.Right));
            case PrefixUnaryExpressionSyntax pre:
                return EnumStep(pre, pre.Operand, pre.OperatorToken)
                    ?? EnumCasts(pre).Unary(pre.OperatorToken.Text, Stepped(pre, pre.Operand, pre.OperatorToken));
            // the null-suppression operator is a C#-side annotation only
            case PostfixUnaryExpressionSyntax post when post.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                return Expr(post.Operand);
            case PostfixUnaryExpressionSyntax post:
                return EnumStep(post, post.Operand, post.OperatorToken)
                    ?? new CppPostfix(Stepped(post, post.Operand, post.OperatorToken), post.OperatorToken.Text);
            case ParenthesizedExpressionSyntax paren:
                return Expr(paren.Expression);
            case CastExpressionSyntax cast:
                return new CppCast(MapType(cast.Type), Expr(cast.Expression));
            case ConditionalExpressionSyntax cond:
                return new CppCond(Expr(cond.Condition), Expr(cond.WhenTrue), Expr(cond.WhenFalse));
            // `ref x` (ref returns/locals) - C++ references need no marker
            case RefExpressionSyntax re:
                return Expr(re.Expression);
            case DefaultExpressionSyntax or LiteralExpressionSyntax { RawKind: (int)SyntaxKind.DefaultLiteralExpression }:
                return Empty(expr);
            case MemberAccessExpressionSyntax access:
                return InlineRead(access, Member(access));
            case IdentifierNameSyntax id:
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

    // What `++`/`--` steps: the operand, or a get-only auto-property's backing field.
    private CppExpr Stepped(ExpressionSyntax step, ExpressionSyntax operand, SyntaxToken op)
    {
        RejectRegisterFieldMutation(operand, op);
        return PropertyStep(step, operand, op) is { } backing ? Atom(backing) : Expr(operand);
    }

    private string Rendered(ExpressionSyntax expr)
    {
        return expr switch
        {
            LiteralExpressionSyntax lit => TranslateLiteral(lit),
            // Standalone `this` is the object (*this) - except where the declared
            // target is a nullable class type, i.e. a pointer per the T? = T*
            // contract. `this.x` never reaches here (handled in Member).
            ThisExpressionSyntax t => ObjectModel.IsReferenceClass(_model.GetTypeInfo(t).Type) || TargetIsPointer(t)
                ? (_asyncSelf ?? "this")
                : (_asyncSelf != null ? $"(*{_asyncSelf})" : "(*this)"),
            AwaitExpressionSyntax awaitExpr => TranslateAwait(awaitExpr),
            SizeOfExpressionSyntax so => $"sizeof({MapType(so.Type)})",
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
        var name = MemberMarkers.CppName(sym) is string cpp ? cpp : Named(gn);
        if ((_inFreeFunction || Foreign(gn, sym)) && sym is { IsStatic: true } and (IMethodSymbol or IFieldSymbol or IPropertySymbol))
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
        // A lambda parameter without a declared type must become `auto x` - C++
        // rejects a bare identifier as a parameter.
        string Param(ParameterSyntax p) => p.Type != null ? $"{MapType(p.Type)} {p.Identifier.Text}" : $"auto {p.Identifier.Text}";
        // captures nothing (Closures.Validate), so it converts to a plain function pointer
        var result = lambda switch
        {
            SimpleLambdaExpressionSyntax { ExpressionBody: { } body } simple =>
                $"[]({Param(simple.Parameter)}) {{ return {TranslateExpression(body)}; }}",
            ParenthesizedLambdaExpressionSyntax paren when paren.ExpressionBody != null =>
                $"[]({string.Join(", ", paren.ParameterList.Parameters.Select(Param))}) {{ return {TranslateExpression((ExpressionSyntax)paren.ExpressionBody)}; }}",
            _ => throw new TranspileException(
                $"Only expression-bodied lambdas are supported at {lambda.GetLocation().GetLineSpan()}"),
        };
        _stmtSplit = save;
        return result;
    }

    protected string TranslateLiteral(LiteralExpressionSyntax lit)
    {
        return lit.Kind() switch
        {
            SyntaxKind.TrueLiteralExpression => "true",
            SyntaxKind.FalseLiteralExpression => "false",
            SyntaxKind.NullLiteralExpression => "NULL",
            SyntaxKind.NumericLiteralExpression => TranslateNumericLiteral(lit.Token),
            _ => lit.Token.Text,
        };
    }

    // C# long/ulong are always 64-bit; C++ long is 32-bit on the MCU targets,
    // so an L suffix must become LL. C# digit separators (_) are not valid C++,
    // and the d/m real suffixes have no C++ spelling.
    private static string TranslateNumericLiteral(SyntaxToken token)
    {
        var text = token.Text.Replace("_", "");   // 1_000 / 0b1111_0000 -> C++ has no separators
        // C#-only real suffixes: decimal has no C++ type; double is the default, so
        // its suffix is simply dropped (an `f` float suffix is valid C++, kept).
        if (text.EndsWith("m", StringComparison.OrdinalIgnoreCase))
            throw new TranspileException($"decimal literal '{token.Text}' has no C++ equivalent");
        if (text.EndsWith("d", StringComparison.OrdinalIgnoreCase) && !text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            text = text[..^1];
        if (text.EndsWith("UL", StringComparison.OrdinalIgnoreCase)
            && !text.EndsWith("LU", StringComparison.OrdinalIgnoreCase))
            return text[..^2] + "ULL";
        if (text.EndsWith("LU", StringComparison.OrdinalIgnoreCase))
            return text[..^2] + "ULL";
        if (text.EndsWith("L", StringComparison.OrdinalIgnoreCase) && !text.EndsWith("UL", StringComparison.OrdinalIgnoreCase))
            return text[..^1] + "LL";
        return text;
    }

    protected bool IsPointerReceiver(ExpressionSyntax receiver)
    {
        switch (_model.GetSymbolInfo(receiver).Symbol)
        {
            case IParameterSymbol p: return ObjectModel.IsPointer(p.Type);
            case IFieldSymbol f: return ObjectModel.IsPointer(f.Type);
            case IPropertySymbol pr: return ObjectModel.IsPointer(pr.Type);
            case IMethodSymbol m: return ObjectModel.IsPointer(m.ReturnType);
            case ILocalSymbol l: return IsPointerLocal(l);
            default: return ObjectModel.IsPointer(_model.GetTypeInfo(receiver).Type);
        }
    }

    // Whether an expression flows into a declared T? (= pointer) target. Used for
    // `this` (Roslyn flow-types it non-null, so the conversion target's annotation
    // is unusable - the *declared* type of the destination decides), for a
    // heap `new` (whose own type is non-nullable - the target decides likewise)
    // and for a `default` (whose annotation is flow state).
    private bool TargetIsPointer(ExpressionSyntax e)
    {
        // A target reached through parentheses, a conditional arm or a coalesce
        // is the same target: classify the outermost such operand.
        while (e.Parent is ParenthesizedExpressionSyntax
               || (e.Parent is ConditionalExpressionSyntax ce && ce.Condition != e)
               || e.Parent is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression })
            e = (ExpressionSyntax)e.Parent;
        switch (e.Parent)
        {
            // cast: the cast's own type
            case CastExpressionSyntax cast:
                return ObjectModel.IsPointer(cast.Type, _model);

            // argument: the corresponding parameter's declared type
            case ArgumentSyntax arg when arg.Parent is BaseArgumentListSyntax list
                && _model.GetSymbolInfo(list.Parent!).Symbol is IMethodSymbol m:
                int idx = list.Arguments.IndexOf(arg);
                return idx >= 0 && idx < m.Parameters.Length && ObjectModel.IsPointer(m.Parameters[idx].Type);

            // assignment: the declared type of the left-hand side
            case AssignmentExpressionSyntax a when a.Right == e:
                return ObjectModel.IsPointer(_model.GetSymbolInfo(a.Left).Symbol switch
                {
                    IFieldSymbol f => f.Type,
                    IPropertySymbol p => p.Type,
                    IParameterSymbol p => p.Type,
                    ILocalSymbol l => l.Type,
                    IMethodSymbol m => m.ReturnType,   // ref-returning target (Unsafe.As)
                    _ => _model.GetTypeInfo(a.Left).Type,   // an element
                });

            // return: the enclosing member's declared return type (a method, a
            // property/indexer accessor, or a local function - not the outer method).
            case ReturnStatementSyntax:
            case ArrowExpressionClauseSyntax:
                var returned = EnclosingReturnType(e);
                return AsyncResult(returned?.Parent, out var result) ? ObjectModel.IsPointer(result) : returned != null && ObjectModel.IsPointer(returned, _model);

            // initializer: the declared type of the local
            case EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax decl } }:
                return ObjectModel.IsPointer(decl.Type, _model);
            case EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax property }:
                return ObjectModel.IsPointer(property.Type, _model);

            default:
                return false;
        }
    }

    // The declared return type of the member a node returns from: a method, a
    // property/indexer accessor (the property's type), or a local function. Stops at
    // lambda boundaries (their return type is inferred, so pointer-ness is unknown).
    private static TypeSyntax? EnclosingReturnType(SyntaxNode n)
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

    // A field emitted as a C-style array (`T x[]`): an array-typed field with an
    // initializer (the table idiom). Matches GenerateField; every other C# array
    // is a TypedSpan value.
    private static bool IsCArrayField(ISymbol? symbol)
        => symbol is IFieldSymbol f
        && f.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax()
            is VariableDeclaratorSyntax { Initializer: not null, Parent: VariableDeclarationSyntax { Type: ArrayTypeSyntax } };

    // A `var` local is always nullable-annotated in Roslyn, so its pointer-ness comes
    // from the declaration: an explicit `T?`, or the declared type of the initializer.
    private bool IsPointerLocal(ILocalSymbol local)
    {
        if (!local.Type.IsReferenceType) return false;
        if (ObjectModel.IsReferenceClass(local.Type)) return true;
        if (local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not VariableDeclaratorSyntax d
            || d.Parent is not VariableDeclarationSyntax decl)
            return ObjectModel.IsPointer(local.Type);
        if (!decl.Type.IsVar)
            return decl.Type is NullableTypeSyntax;
        return d.Initializer != null && IsPointerReceiver(d.Initializer.Value);
    }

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
        return new CppIndex(indexer != null && IsPointerReceiver(elem.Expression) ? new CppUnary("*", recv) : recv,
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

    // A type of the program that no template stands around: inside a template its name depends on where it is written.
    private static INamedTypeSymbol? FullyNamed(ISymbol? symbol)
    {
        if (symbol is not INamedTypeSymbol { DeclaringSyntaxReferences.Length: > 0 } type) return null;
        for (var t = type; t != null; t = t.ContainingType)
            if (t.Arity > 0) return null;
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
            return _typeMapper.MapObject(type);
        // A C# property maps to a C++ getter method, so a read is a call.
        var call = sym is IPropertySymbol ? "()" : "";
        // In a free friend operator, a bare static-member reference needs its type.
        if ((_inFreeFunction || Foreign(id, sym)) && sym is { IsStatic: true } and (IMethodSymbol or IFieldSymbol or IPropertySymbol or IEventSymbol))
            return $"{Holder(id, sym)}::{Named(id)}{call}";
        // Split-state async body: implicit-this member access goes through __self.
        if (_asyncSelf != null && sym is { IsStatic: false } and (IMethodSymbol or IFieldSymbol or IPropertySymbol or IEventSymbol))
            return $"{_asyncSelf}->{Named(id)}{call}";
        return $"{Named(id)}{call}";
    }

    // C# property writes/compound-assignments become setter/getter calls; everything
    // else is a plain C++ assignment.
    protected virtual CppExpr Assignment(AssignmentExpressionSyntax assign)
    {
        // Statement-level splitting applies to the RHS of `=` and the arithmetic/
        // bitwise compound assignments (`??=` short-circuits - its RHS must stay
        // folded), and is consumed here so nothing nested (LHS, register operands)
        // splits: a register RMW is volatile and must stay a single folded MODMASK.
        var statement = _stmtSplit;
        var split = statement && !assign.OperatorToken.IsKind(SyntaxKind.QuestionQuestionEqualsToken);
        _stmtSplit = false;
        // a discard has no storage: the assignment is its right side
        if (_model.GetSymbolInfo(assign.Left).Symbol is IDiscardSymbol)
        {
            var kept = split ? SplitExpr(assign.Right) : Expr(assign.Right);
            return assign.Parent is ExpressionStatementSyntax ? new CppCast("void", kept) : kept;
        }
        // C# reaches the target before it evaluates the value; C++ takes the value first
        using var anchors = statement ? Anchor(assign.Left, EvaluationOf(assign.Right)) : null;
        if (!statement) RequireOrder(assign);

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
            var f = $"{fpfx}_{fma.Name.Identifier.Text}";
            return new CppCall(Atom("MODMASK"), [Expr(fma.Expression), Atom($"{f}_Msk"), Positioned(Expr(assign.Right), f)]);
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
            if (!IsPointerReceiver(assign.Left) || !IsRepeatableRead(assign.Left))
                throw new TranspileException(
                    $"`{assign}` at {assign.GetLocation().GetLineSpan()} is not supported - `??=` needs a "
                    + "pointer (T?) field, local or parameter, reached without a call, to test and assign");
            var storage = Expr(assign.Left);
            return new CppCond(storage, storage, new CppAssign(storage, "=", Expr(assign.Right)));
        }

        // A ref the getter hands out is assigned through like any lvalue, and an indexer has a getter only.
        if (_model.GetSymbolInfo(assign.Left).Symbol is IPropertySymbol { RefKind: RefKind.None, IsIndexer: false } prop
            // an instance [CppName] property is a duck-typed field, not a setter
            && !(MemberMarkers.CppName(prop) != null && !prop.IsStatic))
        {
            if (CppHeaderGenerator.GetOnlyBacking(prop) is { } field)
                return Store(assign, Atom(field), split);
            var target = PropertyTarget(assign.Left);
            if (assign.OperatorToken.IsKind(SyntaxKind.EqualsToken))
                return new CppCall(target, [split ? SplitExpr(assign.Right) : Expr(assign.Right)]);
            // e.g. Prop += x  ->  Prop(Prop() <op> x)
            if (assign.Left is MemberAccessExpressionSyntax { Expression: var receiver } && !IsRepeatableRead(receiver))
                throw new TranspileException(
                    $"`{assign}` at {assign.GetLocation().GetLineSpan()} is not supported - a compound write to a "
                    + "property reads it through the getter and writes it through the setter, so its receiver would "
                    + "be evaluated twice: bind the receiver to a local first");
            CppExpr old = new CppCall(target, []);
            if (ReadsFirst(assign, split)) old = Taken(old, place: false, assign.Left);
            return new CppCall(target, [StoreCasts(assign, EnumCasts(assign)).Binary(old, assign.OperatorToken.Text.TrimEnd('='),
                split ? SplitOperandExpr(assign.Right) : Expr(assign.Right))]);
        }
        // A slot takes its new owner once that exists, then lets go of the one it held (docs/handoff.md).
        if (OwnedContract.IsSlotStore(assign, _model))
        {
            var slot = Expr(assign.Left);
            return assign.Right.IsKind(SyntaxKind.NullLiteralExpression)
                ? new CppCall(Atom("::_own_drop"), [slot])
                : new CppCall(Atom("::_own_put"), [slot, split ? SplitExpr(assign.Right) : Expr(assign.Right)]);
        }
        // The LHS must render before the RHS: the async lowering's write-suppression
        // is consumed by the LHS identifier render (see TranslateIdentifier).
        return Store(assign, Expr(assign.Left), split);
    }

    private bool ReadsFirst(AssignmentExpressionSyntax assign, bool split)
        => split && !assign.IsKind(SyntaxKind.SimpleAssignmentExpression)
            && Conflict(EvaluationOf(assign.Left), EvaluationOf(assign.Right));

    private CppExpr Store(AssignmentExpressionSyntax assign, CppExpr target, bool split)
    {
        // an enum has no compound operator in C++: the target is read, and the result stored
        var casts = assign.IsKind(SyntaxKind.SimpleAssignmentExpression) ? default : EnumCasts(assign);
        var readsFirst = ReadsFirst(assign, split);
        if (casts == default && !readsFirst)
            return new CppAssign(target, assign.OperatorToken.Text, split ? SplitExpr(assign.Right) : Expr(assign.Right));
        // a target that would not read the same twice is reached once, and held
        if (!IsRepeatableRead(assign.Left) && !_anchored.ContainsKey(assign.Left))
            target = split ? Taken(target, place: true, assign.Left) : throw TwiceRead(assign, assign.Left);
        var old = readsFirst ? Taken(target, place: false, assign.Left) : target;
        return new CppAssign(target, "=", StoreCasts(assign, casts).Binary(old, assign.OperatorToken.Text.TrimEnd('='),
            readsFirst ? SplitOperandExpr(assign.Right) : split ? SplitExpr(assign.Right) : Expr(assign.Right)));
    }

    // A compound store's value goes back to its target's type, whatever the operator alone yields (`e -= x`, a difference).
    private CppCasts StoreCasts(AssignmentExpressionSyntax assign, CppCasts casts)
        => casts == default ? casts : casts with { To = _typeMapper.MapType(_model.GetTypeInfo(assign.Left).Type!) };

    // `++`/`--` on an enum: stored as its value plus or minus one. The old value a postfix step yields has nowhere to wait.
    private CppExpr? EnumStep(ExpressionSyntax step, ExpressionSyntax operand, SyntaxToken op)
    {
        if (!(op.IsKind(SyntaxKind.PlusPlusToken) || op.IsKind(SyntaxKind.MinusMinusToken)) || EnumCasts(step) is not { L: { } under, To: { } en })
            return null;
        RejectRegisterFieldMutation(operand, op);
        // a native instance property is a field of the native object (Store)
        if (_model.GetSymbolInfo(operand).Symbol is IPropertySymbol { IsIndexer: false, RefKind: RefKind.None } prop
            && !(MemberMarkers.CppName(prop) != null && !prop.IsStatic))
            throw new TranspileException(
                $"`{step}` at {step.GetLocation().GetLineSpan()} steps an enum through a property - assign it the stepped value (`P = P + 1`)");
        var dropped = step.Parent is ExpressionStatementSyntax or ForStatementSyntax
            || step.Parent is ArrowExpressionClauseSyntax { Parent: var body } && _model.GetDeclaredSymbol(body!) is IMethodSymbol { ReturnsVoid: true };
        if (step is PostfixUnaryExpressionSyntax && !dropped)
            throw new TranspileException(
                $"`{step}` at {step.GetLocation().GetLineSpan()} steps an enum where its old value is used - step it in a statement of its own");
        if (!IsRepeatableRead(operand)) throw TwiceRead(step, operand);
        var target = Expr(operand);
        return new CppAssign(target, "=", new CppCast(en, new CppBinary(new CppCast(under, target), op.Text[..1], Atom("1"))));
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

    // The setter/getter reference for a property, without the call parentheses.
    private CppExpr PropertyTarget(ExpressionSyntax target)
    {
        if (target is MemberAccessExpressionSyntax ma)
        {
            // `this->`, as a read has it: a parameter or a local may be named as the property is
            if (ma.Expression is ThisExpressionSyntax || IsReceiver(ma.Expression))
                return Atom((_asyncSelf != null ? _asyncSelf + "->" : "this->") + ma.Name.Identifier.Text);
            return Access(ma, ma.Name.Identifier.Text);
        }
        if (target is IdentifierNameSyntax id)
            return Atom(_asyncSelf != null && _model.GetSymbolInfo(id).Symbol is { IsStatic: false } and IPropertySymbol
                ? $"{_asyncSelf}->{id.Identifier.Text}"
                : id.Identifier.Text);
        return Expr(target);
    }

    protected virtual string TranslateAwait(AwaitExpressionSyntax awaitExpr)
    {
        // minuteOS await passes the awaited function and its arguments separately:
        //   await Foo(a, b)  ->  await(Foo, a, b)
        if (awaitExpr.Expression is InvocationExpressionSyntax inv)
        {
            var parts = new List<string> { TranslateAwaitCallee(inv.Expression) };
            parts.AddRange(inv.ArgumentList.Arguments.Select(a => TranslateExpression(a.Expression)));
            return $"await({string.Join(", ", parts)})";
        }
        return $"await({TranslateExpression(awaitExpr.Expression)})";
    }

    protected string TranslateAwaitCallee(ExpressionSyntax callee)
    {
        // A [CppName] callee is a native entity - the exact name, receiver dropped
        // (covers both `WaitMask(...)` via using static and `Async.WaitMask(...)`).
        if (MemberMarkers.CppName(_model.GetSymbolInfo(callee).Symbol) is string cpp)
            return cpp;
        // 'this.Method' and a bare 'Method' both reduce to the method name.
        if (callee is MemberAccessExpressionSyntax ma)
        {
            if (ma.Expression is ThisExpressionSyntax)
                return (_asyncSelf != null ? _asyncSelf + "->" : "") + Named(ma.Name);
            return Access(ma, Named(ma.Name)).Print();
        }
        if (callee is IdentifierNameSyntax cid)
        {
            var sym = _model.GetSymbolInfo(cid).Symbol;
            if (_asyncSelf != null && sym is IMethodSymbol { IsStatic: false })
                return $"{_asyncSelf}->{Named(cid)}";
            // A state function prints at namespace scope (a frame-struct static),
            // so a bare same-class static needs its type - the same rule
            // TranslateIdentifier applies to plain calls in that scope.
            if ((_inFreeFunction || Foreign(cid, sym)) && sym is IMethodSymbol { IsStatic: true } m)
                return $"{Holder(cid, m)}::{Named(cid)}";
            return Named(cid);
        }
        return TranslateExpression(callee);
    }

    private CppExpr Access(MemberAccessExpressionSyntax access, string name)
    {
        var through = Expr(access.Expression);
        return _model.GetSymbolInfo(access.Expression).Symbol is INamespaceOrTypeSymbol
            ? Atom($"{through.Print()}::{name}")
            : new CppMember(through,
                access.IsKind(SyntaxKind.PointerMemberAccessExpression) || IsPointerReceiver(access.Expression) ? "->" : ".", name);
    }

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
        // a constant string's length is a number: a literal is no object to ask
        if (symbol is IPropertySymbol { Name: "Length", ContainingType.SpecialType: SpecialType.System_String }
            && _model.GetConstantValue(access.Expression) is { HasValue: true, Value: string text })
            return Atom($"{text.Length}");
        // a type written through its namespace or its container is named in full, like any other (TranslateIdentifier)
        if (FullyNamed(symbol) is { } type) return Atom(_typeMapper.MapObject(type));

        // An [ExternC] callee is the flat C symbol - the class qualifier dropped.
        if (MemberMarkers.ExternCName(symbol) is string flat)
            return Atom(flat);

        // A C# 14 extension property read `recv.P` lowers to the holder's static
        // getter `Holder::P(recv)` (the receiver is the getter's parameter).
        if (symbol is IPropertySymbol { ContainingType: { TypeKind: TypeKind.Extension } extProp })
            return new CppCall(Atom($"{extProp.ContainingType.ToDisplayString().Replace(".", "::")}::{access.Name.Identifier.Text}"),
                [Expr(access.Expression)]);

        // Register-field read (E.F on a [RegisterFields] view): masked extract.
        if (symbol is IPropertySymbol
            && MemberMarkers.RegisterFieldsPrefix(_model.GetTypeInfo(access.Expression).Type) is string rpfx)
        {
            var f = $"{rpfx}_{access.Name.Identifier.Text}";
            return new CppBinary(new CppBinary(Expr(access.Expression), "&", Atom($"{f}_Msk")), ">>", Atom($"{f}_Pos"));
        }

        // `.Length` on an array: countof() for a C-style array (a const/constexpr
        // static table field emitted as `T x[]`), else the array is a TypedSpan
        // value, whose element count is Count().
        if (access.Name.Identifier.Text == "Length"
            && _model.GetTypeInfo(access.Expression).Type is IArrayTypeSymbol)
            return IsCArrayField(_model.GetSymbolInfo(access.Expression).Symbol)
                ? new CppCall(Atom("countof"), [Expr(access.Expression)])
                : new CppCall(new CppMember(Expr(access.Expression), ".", "Count"), []);

        var right = Named(access.Name);
        if (access.Name is GenericNameSyntax generic && symbol is IMethodSymbol && !ObjectModel.Native(symbol.ContainingType))
            right = Given(right, generic);
        // A property read is a getter call.
        var call = symbol is IPropertySymbol ? "()" : "";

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
        return symbol is IPropertySymbol ? new CppCall(reached, []) : reached;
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
        return invocation.ArgumentList.Arguments.Select((a, i) =>
        {
            // operand position: a call argument that is itself a call hoists
            // into its own instruction (calls are instructions - docs/tac-ir.md)
            var value = split
                ? TacIr.Expr(CallArgument(a, Following(invocation.ArgumentList.Arguments, i)), TacIr.NoDefs)
                : Expr(a.Expression);
            // A pointer (T?) argument to a by-value user-class parameter (T) would
            // pass a pointer where a value is required; the dialect inserts no
            // deref/copy, so fail loud rather than emit broken `f(n)` (docs/dialect.md).
            if (a.RefKindKeyword.IsKind(SyntaxKind.None)
                && _model.GetSymbolInfo(invocation).Symbol is IMethodSymbol byVal && i < byVal.Parameters.Length
                && !byVal.Parameters[i].IsParams
                && byVal.Parameters[i].Type is { IsReferenceType: true, TypeKind: TypeKind.Class, SpecialType: SpecialType.None } taken
                && !ObjectModel.IsPointer(taken)
                && IsPointerReceiver(a.Expression))
                throw new TranspileException(
                    $"pointer (T?) argument at {a.GetLocation().GetLineSpan()} passed to by-value parameter "
                    + $"`{byVal.Parameters[i].Name}` of type `{byVal.Parameters[i].Type.Name}` - pass a T? parameter "
                    + "or copy explicitly; the dialect does not deref here (docs/dialect.md)");
            if (_model.GetSymbolInfo(invocation).Symbol is IMethodSymbol callee
                && i < callee.Parameters.Length
                && callee.Parameters[i].DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is ParameterSyntax ps
                && MemberMarkers.CppTypeOf(ps, _model.Compilation.GetSemanticModel(ps.SyntaxTree)) is string pinned)
                value = TacIr.Pinned(pinned, value);
            return native ? MacroArgument(value) : value;
        });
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
        // nameof(x) is a compile-time constant string, not a call.
        if (invocation.Expression is IdentifierNameSyntax { Identifier.Text: "nameof" }
            && _model.GetConstantValue(invocation) is { HasValue: true, Value: string nm })
            return Atom($"\"{nm}\"");
        CheckOwnedReceipt(invocation);
        using var anchors = _stmtSplit && IsHoistableCall(invocation) ? AnchorCallee(invocation) : null;
        // lazy: the callee renders first, and an intrinsic renders its own arguments
        var args = Arguments(invocation);
        if (Library(invocation, args) is { } lowered) return lowered;
        // Config-mapped functions (a native name for a C# method) win over the receiver.
        if (MappedFunction(invocation) is string fn)
            return new CppCall(Atom(fn), args.ToList());
        if (ExtensionCall(invocation) is { } extension)
            return new CppCall(extension.Callee, args.Prepend(Expr(extension.Receiver)).ToList());
        // The unsafe intrinsics and the callee render with splitting off - they build
        // their own sub-renders (method groups, punning casts, possibly lambdas) that
        // must not hoist temps to statement scope.
        var save = _stmtSplit;
        _stmtSplit = false;
        if (UnsafeIntrinsic(invocation) is { } intrinsic)
        {
            _stmtSplit = save;
            // it renders its own arguments, side by side; a method group prints as its member's name alone
            RequireOrder(invocation, [.. invocation.ArgumentList.Arguments.Where(a => !_model.GetConversion(a.Expression).IsMethodGroup).Select(EvaluationOf)]);
            return intrinsic;
        }
        var callee = Expr(invocation.Expression);
        _stmtSplit = save;
        return new CppCall(callee, args.ToList());
    }

    // An extension's receiver is its first parameter (GenerateParameterList): the call is the holder's static.
    private (CppExpr Callee, ExpressionSyntax Receiver)? ExtensionCall(InvocationExpressionSyntax invocation)
    {
        if (_model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol im || MemberMarkers.ExtensionHolder(im) is not { } holder
            || invocation.Expression is not MemberAccessExpressionSyntax ema) return null;
        var called = CppNames.Of(im, _model.Compilation);
        if (ema.Name is GenericNameSyntax generic && !ObjectModel.Native(holder))
            called = Given(called, generic);
        return (Atom($"{holder.ToDisplayString().Replace(".", "::")}::{called}"), ema.Expression);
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

    // What the BCL offers and a device has, each written out on what the compiler has built in: no header, no overload set and
    // no library decides (docs/dialect.md, BCL mappings). The rest of these classes, and a member of a primitive, is refused.
    private CppExpr? Library(InvocationExpressionSyntax call, IEnumerable<CppExpr> arguments)
    {
        if (_model.GetSymbolInfo(call).Symbol is not IMethodSymbol { ContainingType: { DeclaringSyntaxReferences.Length: 0 } holder } m
            || MemberMarkers.CppName(m) != null || MemberMarkers.CppName(holder) != null || MappedFunction(call) != null)
            return null;
        var library = holder.ToDisplayString();
        var known = library is "System.Math" or "System.MathF" or "System.BitConverter" or "System.Numerics.BitOperations";
        if (!known && holder.SpecialType == SpecialType.None && holder.TypeKind != TypeKind.Enum) return null;
        TranspileException None() => new(
            $"`{call}` at {call.GetLocation().GetLineSpan()} has no lowering: `{library}.{m.Name}` is not among what a device is given "
            + "(docs/dialect.md, BCL mappings)");
        if (!known) throw None();

        var args = arguments.ToList();
        var written = call.ArgumentList.Arguments;
        var of = m.Parameters[0].Type.SpecialType;
        string T(int i) => _typeMapper.MapType(m.Parameters[i].Type);
        // the conversion C# made at the argument is written, unless there was none
        CppExpr As(int i) => SymbolEqualityComparer.Default.Equals(_model.GetTypeInfo(written[i].Expression).Type, m.Parameters[i].Type)
            ? args[i] : new CppCast(T(i), args[i]);
        CppExpr Builtin(string fn) => new CppCall(Atom("__builtin_" + fn), [.. args.Select((_, i) => As(i))]);
        // an operand the lowering uses twice is read once: as it stands where reading it again is the same, else into a local of a statement expression
        CppExpr Once(Func<IReadOnlyList<CppExpr>, CppExpr> body)
        {
            if (written.All(a => IsRepeatableRead(a.Expression))) return body([.. args.Select((_, i) => As(i))]);
            if (!call.Ancestors().Any(a => a is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or ArrowExpressionClauseSyntax or AnonymousFunctionExpressionSyntax))
                throw new TranspileException(
                    $"`{call}` at {call.GetLocation().GetLineSpan()} takes an operand that cannot be read twice, where no statement can hold it - "
                    + "compute it in a method");
            var locals = args.Select((a, i) => $"{T(i)} __{(char)('a' + i)} = {a.Print()}; ");
            return new CppText($"({{ {string.Concat(locals)}{body([.. args.Select((_, i) => Atom($"__{(char)('a' + i)}"))]).Print()}; }})", CppPrec.Postfix);
        }
        var integral = of is >= SpecialType.System_SByte and <= SpecialType.System_UInt64 or SpecialType.System_IntPtr or SpecialType.System_UIntPtr;
        var suffix = library == "System.MathF" ? "f" : "";
        return (library, m.Name) switch
        {
            ("System.Math", "Min") when integral => Once(v => new CppCond(new CppBinary(v[0], "<", v[1]), v[0], v[1])),
            ("System.Math", "Max") when integral => Once(v => new CppCond(new CppBinary(v[0], ">", v[1]), v[0], v[1])),
            ("System.Math", "Clamp") when integral => Once(v => new CppCond(new CppBinary(v[0], "<", v[1]), v[1],
                new CppCond(new CppBinary(v[0], ">", v[2]), v[2], v[0]))),
            ("System.Math", "Abs") => of switch
            {
                SpecialType.System_Int32 => Builtin("abs"),
                SpecialType.System_SByte or SpecialType.System_Int16 => new CppCast(T(0), Builtin("abs")),
                SpecialType.System_Int64 => Builtin("llabs"),
                SpecialType.System_Single => Builtin("fabsf"),
                SpecialType.System_Double => Builtin("fabs"),
                _ => throw None(),
            },
            ("System.MathF", "Abs") => Builtin("fabsf"),
            ("System.Math" or "System.MathF", "Sqrt" or "Sin" or "Cos" or "Tan" or "Atan2") when of is SpecialType.System_Single or SpecialType.System_Double
                => Builtin(m.Name.ToLowerInvariant() + suffix),
            // every `XToYBits` and `YBitsToX` is the same bits under another type
            ("System.BitConverter", _) when m.Name.Contains("Bits") && m.Parameters.Length == 1
                => new CppCall(Atom("__builtin_bit_cast"), [Atom(_typeMapper.MapType(m.ReturnType)), As(0)]),
            ("System.Numerics.BitOperations", "PopCount") when of is SpecialType.System_UInt32 or SpecialType.System_UInt64
                => Builtin(of == SpecialType.System_UInt32 ? "popcount" : "popcountll"),
            // the builtins leave zero undefined; C# counts the whole width
            ("System.Numerics.BitOperations", "LeadingZeroCount" or "TrailingZeroCount") when of is SpecialType.System_UInt32 or SpecialType.System_UInt64
                    or SpecialType.System_Int32 or SpecialType.System_Int64
                => Once(v => new CppCond(v[0], new CppCall(Atom("__builtin_" + (m.Name[0] == 'L' ? "clz" : "ctz")
                    + (of is SpecialType.System_UInt64 or SpecialType.System_Int64 ? "ll" : "")), [v[0]]),
                    Atom(of is SpecialType.System_UInt64 or SpecialType.System_Int64 ? "64" : "32"))),
            _ => throw None(),
        };
    }

    protected string? MappedFunction(InvocationExpressionSyntax invocation)
        => _model.GetSymbolInfo(invocation).Symbol is IMethodSymbol m
            && _typeMapper.Map.Functions.TryGetValue($"{m.ContainingType.ToDisplayString()}.{m.Name}", out var fn)
            ? fn : null;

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
            && TargetIsPointer(creation))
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
        var type = _typeMapper.MapObject(_model.GetTypeInfo(born).Type!);
        var arguments = CreationArguments(born.ArgumentList);
        if (CppConstructors.Argument(_model.GetSymbolInfo(born).Symbol as IMethodSymbol, type) is { } tag) arguments.Insert(0, Atom(tag));
        return new CppCall(Atom(type), arguments);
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
        return new CppNew(Atom($"::MemPoolGet<{_typeMapper.MapObject(_model.GetTypeInfo(creation).Type!)}>()->Alloc()"),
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

    /// <summary>Whether a body pool-allocates a Tier-1 owner (docs/memory.md):
    /// it then names the pool and constructs a COMPLETE type, which a body
    /// emitted inside a class that precedes that type's definition cannot.</summary>
    public bool PoolAllocates(SyntaxNode body)
        => body.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>().Any(c =>
            TargetIsPointer(c) && IsOwnedSink(c));

    /// <summary>A birth site's placement construction, or null for any other
    /// `new`: only a built body knows its sites (docs/byref.md).</summary>
    protected virtual CppExpr? SiteNew(BaseObjectCreationExpressionSyntax creation) => null;

    /// <summary>Whether emitted text needs the ABI floor's header. The text is
    /// the witness: bodies render through generators that share no flag.</summary>
    internal static bool UsesAbiFloor(string text, bool slots)
        => text.Contains("MemPoolGet<") || text.Contains("_temporary(") || text.Contains("new (__own_") || text.Contains("::Timeout")
            || slots && s_slotFloor.IsMatch(text);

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
            return ((CppExpr)Atom($"{name}_Msk"), Positioned(Expr(a.Right), name));
        }).ToList() ?? [];

    private static CppExpr Or(IEnumerable<CppExpr> values) => values.Aggregate((l, r) => new CppBinary(l, "|", r));

    private static CppExpr Positioned(CppExpr value, string field)
        => new CppBinary(new CppBinary(value, "<<", Atom($"{field}_Pos")), "&", Atom($"{field}_Msk"));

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
            if (p.Type == null) continue;
            var type = MemberMarkers.CppTypeOf(p, _model) ?? MapType(p.Type);
            if (MemberMarkers.IsConstPointer(p, _model)) type = "const " + type;
            bool isRef = p.Modifiers.Any(m => m.IsKind(SyntaxKind.RefKeyword) || m.IsKind(SyntaxKind.OutKeyword));
            var refSuffix = isRef ? "&" : "";
            // Default arguments belong only on the header declaration, never the definition.
            parms.Add(Declare(type + refSuffix, p.Identifier.Text));
        }
        return string.Join(", ", parms);
    }

    protected static bool HasModifier(MemberDeclarationSyntax member, SyntaxKind kind)
        => member.Modifiers.Any(m => m.IsKind(kind));

    protected virtual void WriteLine(string line)
        => _sb.AppendLine($"{new string(' ', _indent * 4)}{line}");

    protected void WriteComment(string comment) => WriteLine($"// {comment}");
}
