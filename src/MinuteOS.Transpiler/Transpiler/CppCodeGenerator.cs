using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>
/// Shared C# -> C++ statement/expression translator: turns a method body into
/// plain C++. This is the single "ordinary code generator" used wherever a body
/// is emitted - the implementation .cpp, and (in time) full-body inline emission
/// in the header. The async state-machine lowering subclasses this and injects its
/// behavior through the virtual hooks (TranslateIdentifier, GenerateReturn,
/// GenerateLocalDeclaration, ForInit, WriteLine).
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

    /// <summary>Renders a single expression, optionally substituting one identifier
    /// (a conversion operator's parameter becomes (*this)).</summary>
    public string RenderExpression(ExpressionSyntax expr, ISymbol? substitute = null, string? replacement = null,
        IParameterSymbol? receiver = null)
    {
        if (substitute != null) _identifierOverrides[substitute] = replacement!;
        _receiver = receiver;
        var result = TranslateExpression(expr);
        _receiver = null;
        if (substitute != null) _identifierOverrides.Remove(substitute);
        return result;
    }

    /// <summary>Renders a statement body to indented C++ lines (used for full-body
    /// inline emission of constexpr/inline members in the header). When emitting an
    /// extension method as a member of the synthesized subclass, <paramref
    /// name="receiver"/> is the `this T self` parameter - it renders as C++ `this`.</summary>
    public string RenderBody(BlockSyntax block, int indent, IParameterSymbol? receiver = null)
    {
        _receiver = receiver;
        var r = RenderStatements(block.Statements, indent);
        _receiver = null;
        return r;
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

    /// <summary>Renders the given statements (kept as original nodes so the semantic
    /// model still resolves them) to indented C++ lines.</summary>
    public string RenderStatements(IEnumerable<StatementSyntax> statements, int indent)
    {
        _sb.Clear();
        _indent = indent;
        ResetLineDirective();
        BeginBody(statements.FirstOrDefault()?.Parent);
        foreach (var s in statements)
            GenerateStatement(s);
        return _sb.ToString();
    }

    /// <summary>Forms a declarator: function-pointer types splice the name into
    /// the (*) slot, everything else is `type name`.</summary>
    internal static string Declare(string type, string name)
        => type.Contains("(*)") ? type.Replace("(*)", $"(*{name})") : $"{type} {name}";

    // A goto-case target label derived from the case value ('d' -> __case_d).
    protected static string CaseLabelName(string caseValue)
        => "__case_" + new string(caseValue.Where(char.IsLetterOrDigit).ToArray());

    /// <summary>Resolves a type syntax to its symbol and maps it to C++.
    /// A nullable class type (T?) maps to a pointer (T*).</summary>
    protected string MapType(TypeSyntax syntax)
    {
        // T? on a user class is a pointer (T*); object/string carry their own null
        // representation (void*/Span), so the annotation adds no extra pointer.
        if (syntax is NullableTypeSyntax n && _model.GetTypeInfo(n.ElementType).Type is { IsReferenceType: true, SpecialType: SpecialType.None })
            return MapType(n.ElementType) + "*";
        if (syntax is RefTypeSyntax r)
            return MapType(r.Type) + "&";
        var symbol = _model.GetTypeInfo(syntax).Type;
        if (symbol == null || symbol is IErrorTypeSymbol)
            throw new TranspileException(
                $"Could not resolve type '{syntax}' at {syntax.GetLocation().GetLineSpan()}");
        return _typeMapper.MapType(symbol);
    }

    // ===== statements =====

    protected void GenerateBlock(BlockSyntax block)
    {
        foreach (var stmt in block.Statements)
            GenerateStatement(stmt);
    }

    protected void GenerateStatement(StatementSyntax stmt)
    {
        EmitLineDirective(stmt);
        // Jump scope: a case label or goto may pass over this statement, and C++
        // forbids jumping over an initialized declaration - so a statement whose
        // lowering emits temps gets its own brace scope, and the jump passes over
        // a complete block. Only these kinds emit temps at statement scope (the
        // loop rewrites confine theirs inside the for(;;) block they open); whether
        // one actually splits is known only after rendering, so: mark, render,
        // wrap if temps appeared.
        bool wrap = _jumpScope && stmt is ExpressionStatementSyntax or ReturnStatementSyntax or IfStatementSyntax;
        int wrapMark = _sb.Length, wrapN = _tempN;
        switch (stmt)
        {
            case ReturnStatementSyntax ret:
                GenerateReturn(ret);
                break;

            case ExpressionStatementSyntax expr:
            {
                // The statement's assignment RHS / call arguments lower to TAC temps;
                // re-assert the statement's #line afterwards (each temp carried its own).
                int n0 = _tempN;
                _stmtSplit = true;
                var s = TranslateExpression(expr.Expression);
                _stmtSplit = false;
                if (_tempN != n0) EmitLineDirective(expr, force: true);
                WriteLine($"{s};");
                break;
            }

            case LocalDeclarationStatementSyntax local:
                // A jump-scope declaration must stay visible to the statements after
                // it (switch sections share one C# declaration scope, goto-body locals
                // are visible past the label), so braces are not an option: its
                // initializer keeps the fold - the recorded residue (docs/tac-ir.md).
                _noSplit = _jumpScope;
                GenerateLocalDeclaration(local);
                _noSplit = false;
                break;

            case IfStatementSyntax ifStmt:
            {
                // The condition of a reached `if` evaluates unconditionally - TAC
                // it. An else-if recurses through GenerateEmbeddedStatement, which
                // braces split statements, so its temps evaluate inside the else
                // branch - the hoisting stays conditional-correct.
                int nc = _tempN;
                var cond = SplitExpr(ifStmt.Condition);
                if (_tempN != nc) EmitLineDirective(ifStmt, force: true);
                WriteLine($"if ({cond})");
                GenerateEmbeddedStatement(ifStmt.Statement);
                if (ifStmt.Else != null)
                {
                    WriteLine("else");
                    GenerateEmbeddedStatement(ifStmt.Else.Statement);
                }
                break;
            }

            case WhileStatementSyntax whileStmt:
                NoteBackedge();
                // A condition with a call rewrites so the condition is TAC inside
                // the loop, re-evaluated per iteration (docs/tac-ir.md M2);
                // `continue` lands on the loop top = the condition. Trivial
                // conditions stay folded as a printing choice.
                if (ContainsInvocation(whileStmt.Condition))
                {
                    WriteLine("for (;;)");
                    WriteLine("{");
                    _indent++;
                    int nw = _tempN;
                    var wc = SplitExpr(whileStmt.Condition);
                    if (_tempN != nw) EmitLineDirective(whileStmt, force: true);
                    WriteLine($"if (!({wc})) break;");
                    _continueRewrite.Push(null);
                    GenerateLoopBody(whileStmt.Statement);
                    _continueRewrite.Pop();
                    _indent--;
                    WriteLine("}");
                }
                else
                {
                    WriteLine($"while ({TranslateExpression(whileStmt.Condition)})");
                    _continueRewrite.Push(null);
                    GenerateEmbeddedStatement(whileStmt.Statement);
                    _continueRewrite.Pop();
                }
                break;

            case DoStatementSyntax doStmt:
                NoteBackedge();
                // The do-while variant of the M2 rewrite (docs/tac-ir.md M3): the
                // condition TACs at the loop tail, `continue` rewrites to a jump
                // onto it (a synthesized label - what the block lowering prints).
                // The body keeps its own brace scope, so the jump never crosses an
                // initialization; the condition cannot reference body locals in
                // either language, so the tighter scope changes nothing.
                if (ContainsInvocation(doStmt.Condition))
                {
                    var label = $"__cond{_condLabelN++}";
                    WriteLine("for (;;)");
                    WriteLine("{");
                    _indent++;
                    _continueRewrite.Push(label);
                    GenerateEmbeddedStatement(doStmt.Statement);
                    _continueRewrite.Pop();
                    WriteLine($"{label}:;");
                    int nd = _tempN;
                    var dc = SplitExpr(doStmt.Condition);
                    if (_tempN != nd) EmitLineDirective(doStmt, force: true);
                    WriteLine($"if (!({dc})) break;");
                    _indent--;
                    WriteLine("}");
                }
                else
                {
                    WriteLine("do");
                    _continueRewrite.Push(null);
                    GenerateEmbeddedStatement(doStmt.Statement);
                    _continueRewrite.Pop();
                    WriteLine($"while ({TranslateExpression(doStmt.Condition)});");
                }
                break;

            case ForStatementSyntax forStmt:
            {
                NoteBackedge();
                var forInc = string.Join(", ", forStmt.Incrementors.Select(TranslateExpression));
                if (forStmt.Condition != null && ContainsInvocation(forStmt.Condition))
                {
                    // brace-wrapped so the hoisted init keeps for-scope; the
                    // incrementor stays in the header so `continue` runs it
                    WriteLine("{");
                    _indent++;
                    if (forStmt.Declaration != null || forStmt.Initializers.Count > 0)
                        WriteLine($"{ForInit(forStmt)};");
                    WriteLine($"for (;; {forInc})");
                    WriteLine("{");
                    _indent++;
                    int nf = _tempN;
                    var fc = SplitExpr(forStmt.Condition);
                    if (_tempN != nf) EmitLineDirective(forStmt, force: true);
                    WriteLine($"if (!({fc})) break;");
                    _continueRewrite.Push(null);
                    GenerateLoopBody(forStmt.Statement);
                    _continueRewrite.Pop();
                    _indent--;
                    WriteLine("}");
                    _indent--;
                    WriteLine("}");
                }
                else
                {
                    var forCond = forStmt.Condition != null ? TranslateExpression(forStmt.Condition) : "";
                    WriteLine($"for ({ForInit(forStmt)}; {forCond}; {forInc})");
                    _continueRewrite.Push(null);
                    GenerateEmbeddedStatement(forStmt.Statement);
                    _continueRewrite.Pop();
                }
                break;
            }

            case ForEachStatementSyntax forEach:
                NoteBackedge();
                WriteLine($"for (auto {forEach.Identifier.Text} : {TranslateExpression(forEach.Expression)})");
                _continueRewrite.Push(null);
                GenerateEmbeddedStatement(forEach.Statement);
                _continueRewrite.Pop();
                break;

            case SwitchStatementSyntax switchStmt:
                // C++ has no `goto case X`; every case targeted by one gets a real
                // label (__case_X:) right after its case label.
                var gotoTargets = switchStmt.DescendantNodes().OfType<GotoStatementSyntax>()
                    .Where(g => g.IsKind(SyntaxKind.GotoCaseStatement) || g.IsKind(SyntaxKind.GotoDefaultStatement))
                    .Select(g => g.Expression != null ? CaseLabelName(TranslateExpression(g.Expression)) : "__case_default")
                    .ToHashSet();

                WriteLine($"switch ({TranslateExpression(switchStmt.Expression)})");
                WriteLine("{");
                _indent++;
                foreach (var section in switchStmt.Sections)
                {
                    foreach (var label in section.Labels)
                    {
                        if (label is CaseSwitchLabelSyntax caseLabel)
                        {
                            var value = TranslateExpression(caseLabel.Value);
                            WriteLine($"case {value}:");
                            if (gotoTargets.Contains(CaseLabelName(value)))
                                WriteLine($"{CaseLabelName(value)}:;");
                        }
                        else if (label is DefaultSwitchLabelSyntax)
                        {
                            WriteLine("default:");
                            if (gotoTargets.Contains("__case_default"))
                                WriteLine("__case_default:;");
                        }
                        else
                        {
                            // A pattern label (`case T x`, `case ... when ...`) has no
                            // C++ switch equivalent; emitting `default:` would silently
                            // reroute control flow. Fail loud instead.
                            throw new TranspileException(
                                $"Pattern switch label '{label}' at {label.GetLocation().GetLineSpan()} " +
                                "cannot be lowered to a C++ switch");
                        }
                    }
                    _indent++;
                    _condDepth++;   // only the matched section runs
                    // Case labels cross anything declared at section scope, and the
                    // sections share one C# declaration space - jump-scope rules.
                    var jump = _jumpScope;
                    _jumpScope = true;
                    foreach (var s in section.Statements)
                        GenerateStatement(s);
                    _jumpScope = jump;
                    _condDepth--;
                    _indent--;
                }
                _indent--;
                WriteLine("}");
                break;

            case LabeledStatementSyntax labeled:
                NoteBackedge();
                WriteLine($"{labeled.Identifier.Text}:;");
                GenerateStatement(labeled.Statement);
                break;

            case GotoStatementSyntax g when g.IsKind(SyntaxKind.GotoCaseStatement):
                NoteBackedge();
                WriteLine($"goto {CaseLabelName(TranslateExpression(g.Expression!))};");
                break;

            case GotoStatementSyntax g when g.IsKind(SyntaxKind.GotoDefaultStatement):
                NoteBackedge();
                WriteLine("goto __case_default;");
                break;

            case GotoStatementSyntax g:
                NoteBackedge();
                WriteLine($"goto {TranslateExpression(g.Expression!)};");
                break;

            case BreakStatementSyntax brk:
                GenerateBreak(brk);
                break;

            case ContinueStatementSyntax cont:
                GenerateContinue(cont);
                break;

            case BlockSyntax block:
                WriteLine("{");
                _indent++;
                GenerateBlock(block);
                _indent--;
                WriteLine("}");
                break;

            case ThrowStatementSyntax throwStmt:
                GenerateThrow(throwStmt);
                break;

            // C# requires pointer work in async methods to sit in unsafe blocks
            // (await cannot); C++ is all unsafe, so it is a plain scope.
            case UnsafeStatementSyntax unsafeStmt:
                WriteLine("{");
                _indent++;
                GenerateBlock(unsafeStmt.Block);
                _indent--;
                WriteLine("}");
                break;

            case TryStatementSyntax tryStmt:
                WriteComment("try-catch not directly supported in minuteOS");
                GenerateEmbeddedStatement(tryStmt.Block);
                break;

            case UsingStatementSyntax usingStmt:
                throw new TranspileException(
                    $"`using` is not supported at {usingStmt.GetLocation().GetLineSpan()} - the dialect has no dispose semantics");

            default:
                // Silently commenting a statement out produces code that compiles
                // and misbehaves (a dropped do-while cost a debugging session).
                throw new TranspileException(
                    $"Unsupported statement '{stmt.Kind()}' at {stmt.GetLocation().GetLineSpan()}");
        }
        // A CHECK_REFS scratch render goes to the state sink, not _sb - wrapping is
        // meaningless there (only refs are compared), so _sb must have grown.
        if (wrap && _tempN != wrapN && _sb.Length > wrapMark)
        {
            _sb.Insert(wrapMark, $"{new string(' ', _indent * 4)}{{{Environment.NewLine}");
            WriteLine("}");
        }
    }

    // The body of a conditional/loop statement may not execute; the async lowering
    // reads this depth so a frame write emitted here is not treated as a definite
    // kill (which would truncate liveness and let coloring clobber a live value).
    protected int _condDepth;

    // Called when an await-free loop or goto/label is emitted; the async lowering
    // overrides it to flag the current state as containing an intra-state backedge.
    protected virtual void NoteBackedge() { }

    // Does the expression call anything? (the rewrite trigger; descends whole -
    // a lambda-contained call triggers the rewrite harmlessly, folding rules
    // inside the lambda are unaffected)
    protected static bool ContainsInvocation(ExpressionSyntax e)
        => e.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any();

    // A rewritten loop's body statements land inside the braces we already
    // opened (no extra brace level for a block body).
    private void GenerateLoopBody(StatementSyntax stmt)
    {
        _condDepth++;
        if (stmt is BlockSyntax block) GenerateBlock(block);
        else GenerateStatement(stmt);
        _condDepth--;
    }

    protected void GenerateEmbeddedStatement(StatementSyntax stmt)
    {
        _condDepth++;
        if (stmt is BlockSyntax block)
        {
            WriteLine("{");
            _indent++;
            GenerateBlock(block);
            _indent--;
            WriteLine("}");
        }
        else
        {
            // A split statement is several statements - a single-statement position
            // (unbraced if/else/loop body) must brace them or only the first temp
            // would bind to the condition.
            WriteLine("{");
            _indent++;
            GenerateStatement(stmt);
            _indent--;
            WriteLine("}");
        }
        _condDepth--;
    }

    // Hooks the async lowering overrides; the base behavior is ordinary C++.

    protected virtual void GenerateReturn(ReturnStatementSyntax ret)
    {
        if (ret.Expression == null) { WriteLine("return;"); return; }
        int n0 = _tempN;
        var rhs = SplitExpr(ret.Expression);   // may emit debug primitives + their #lines
        if (_tempN != n0) EmitLineDirective(ret, force: true);
        WriteLine($"return {rhs};");
    }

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

    // Kernel exceptions are async-result values; only async methods can throw
    // (the async generator overrides this with the direct-resume lowering).
    protected virtual void GenerateThrow(ThrowStatementSyntax t)
        => throw new TranspileException(
            $"throw outside an async method at {t.GetLocation().GetLineSpan()} - kernel exceptions are async results");

    /// <summary>Deconstructs `throw new ExType(value)` for an [Exception] type;
    /// null value expression means 0. The type stays syntax - its C++ spelling
    /// is a print-time decision (MapType at the render sites).</summary>
    protected (TypeSyntax Type, ExpressionSyntax? Value)? ExceptionParts(ThrowStatementSyntax t)
    {
        if (t.Expression is ObjectCreationExpressionSyntax oc
            && MemberMarkers.IsExceptionType(_model.GetTypeInfo(oc.Type).Type))
            return (oc.Type, oc.ArgumentList?.Arguments.FirstOrDefault()?.Expression);
        return null;
    }

    // The dialect has no dispose semantics, so a `using` declaration would silently
    // leak; reject it everywhere a local declaration is lowered.
    protected static void RejectUsingDeclaration(LocalDeclarationStatementSyntax local)
    {
        if (local.UsingKeyword.IsKind(SyntaxKind.UsingKeyword))
            throw new TranspileException(
                $"`using` declarations are not supported at {local.GetLocation().GetLineSpan()} - the dialect has no dispose semantics");
    }

    protected virtual void GenerateLocalDeclaration(LocalDeclarationStatementSyntax local)
    {
        RejectUsingDeclaration(local);
        var type = local.Declaration.Type.IsVar ? "auto" : MapType(local.Declaration.Type);
        foreach (var v in local.Declaration.Variables)
        {
            // `byte* buf = stackalloc byte[16]` is a local array; the C# variable
            // is the decayed pointer.
            if (v.Initializer?.Value is StackAllocArrayCreationExpressionSyntax sa
                && sa.Type is ArrayTypeSyntax saArr)
            {
                var size = TranslateExpression(saArr.RankSpecifiers[0].Sizes[0]);
                WriteLine($"{MapType(saArr.ElementType)} {v.Identifier.Text}[{size}];");
                continue;
            }
            int n0 = _tempN;
            var rhs = v.Initializer != null ? SplitExpr(v.Initializer.Value) : null;   // may emit debug primitives
            if (_tempN != n0) EmitLineDirective(v, force: true);
            WriteLine($"{Declare(type, v.Identifier.Text)}{(rhs != null ? $" = {rhs}" : "")};");
        }
    }

    protected virtual string ForInit(ForStatementSyntax forStmt)
    {
        if (forStmt.Declaration != null)
        {
            var type = forStmt.Declaration.Type.IsVar ? "auto" : MapType(forStmt.Declaration.Type);
            return $"{type} {string.Join(", ", forStmt.Declaration.Variables.Select(v => v.Identifier.Text + (v.Initializer != null ? " = " + TranslateExpression(v.Initializer.Value) : "")))}";
        }
        return string.Join(", ", forStmt.Initializers.Select(TranslateExpression));
    }

    // ===== expressions =====

    // TAC lowering of an expression: build typed instructions (docs/tac-ir.md M3 -
    // the splitter builds, printing is a separate display decision), left-deep so
    // evaluation order and value match the folded form - the optimizer folds the
    // printed temps straight back (verified -Os-identical). A linear step prints
    // immediately as a debug-mapped `auto&&` temp; a branch diamond's arms are
    // captured unprinted and the printer folds the diamond back into its source
    // operator (or prints the explicit branch when folding could re-evaluate).
    // Returns a safe-to-embed atom: a temp name, or a rendering - parenthesized
    // only in operand position (a root atom lands in an assignment/argument/return
    // slot, where parens would be pure churn against the folded form).
    protected string SplitExpr(ExpressionSyntax e) => TacIr.Val(SplitVal(e, operand: false), TacIr.NoDefs, operand: false);

    /// <summary>Operand-position TAC lowering: the returned atom re-embeds into a
    /// parent operator, so an opaque leaf is parenthesized unless primary. Used by the
    /// async decomposition for its pure sub-lowerings.</summary>
    protected string SplitOperand(ExpressionSyntax e) => TacIr.Val(SplitVal(e, operand: true), TacIr.NoDefs, operand: true);

    // While building a diamond arm, steps are captured here instead of printing -
    // they run conditionally, so they must not print at statement scope.
    private List<TacInstr>? _tacCapture;

    private TacVal SplitVal(ExpressionSyntax e, bool operand)
    {
        if (_noSplit) return Leaf(e, TranslateExpression(e));
        // A compile-time-constant subexpression has no runtime step to observe, and
        // splitting it only perturbs the backend - fold it whole.
        if (_model.GetConstantValue(e).HasValue) return Leaf(e, TranslateExpression(e));
        switch (e)
        {
            case ParenthesizedExpressionSyntax p:
                return SplitVal(p.Expression, operand);
            case BinaryExpressionSyntax b when IsSplittableBinary(b):
            {
                var l = SplitVal(b.Left, operand: true);
                var r = SplitVal(b.Right, operand: true);
                return EmitStep(new TacBin(_tempN++, b.OperatorToken.Text, l, r, b));
            }
            case PrefixUnaryExpressionSyntax u when u.Kind() is SyntaxKind.UnaryMinusExpression
                    or SyntaxKind.UnaryPlusExpression or SyntaxKind.BitwiseNotExpression
                    or SyntaxKind.LogicalNotExpression:
                return EmitStep(new TacUn(_tempN++, u.OperatorToken.Text, SplitVal(u.Operand, operand: true), u));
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
                return EmitCond(new TacCond(dst, isAnd ? TacShape.And : TacShape.Or, "bool",
                    left.Steps, left.Value, arm, null, CanFold: true, sc));
            }
            case BinaryExpressionSyntax co when co.IsKind(SyntaxKind.CoalesceExpression):
            {
                var left = CaptureArm(co.Left);
                int dst = _tempN++;
                var arm = CaptureArm(co.Right);
                // The fold prints the left value twice; only a plain storage read
                // whose repetition is free may fold - a temp's definition would be
                // inlined (and evaluated) twice, anything else could re-evaluate.
                bool canFold = left.Value is TacLeaf
                    && _model.GetSymbolInfo(co.Left).Symbol is IFieldSymbol or ILocalSymbol or IParameterSymbol;
                return EmitCond(new TacCond(dst, TacShape.Coalesce, ExprCppType(co),
                    left.Steps, left.Value, arm, null, canFold, co));
            }
            case ConditionalExpressionSyntax ce:
            {
                var cond = CaptureArm(ce.Condition);
                int dst = _tempN++;
                var whenTrue = CaptureArm(ce.WhenTrue);
                var whenFalse = CaptureArm(ce.WhenFalse);
                return EmitCond(new TacCond(dst, TacShape.Conditional, ExprCppType(ce),
                    cond.Steps, cond.Value, whenTrue, whenFalse, CanFold: true, ce));
            }
            case CastExpressionSyntax c:
                return EmitStep(new TacCast(_tempN++, MapType(c.Type), SplitVal(c.Expression, operand: true), c));
            // An operand-position call is its own instruction (a potential
            // ownership-transfer point - docs/tac-ir.md), built structured -
            // callee text plus typed argument values - so its argument steps stay
            // visible to the printer's fold. Only a transpiled callee: a
            // native-mapped one may be a macro whose argument/evaluation
            // semantics hoisting changes, and the intrinsic surfaces (Ptr/Va/
            // Unsafe/KernelTask) have their own renderings.
            case InvocationExpressionSyntax hi when operand && IsHoistableCall(hi)
                && (_model.GetSymbolInfo(hi).Symbol as IMethodSymbol)?.ContainingType.ToDisplayString()
                    is not ("MinuteOS.Ptr" or "MinuteOS.Va" or "MinuteOS.KernelTask"
                        or "System.Runtime.CompilerServices.Unsafe"):
            {
                var save = _stmtSplit;
                _stmtSplit = false;
                var callee = TranslateExpression(hi.Expression);
                _stmtSplit = save;
                var callArgs = new List<TacArg>();
                var sym = _model.GetSymbolInfo(hi).Symbol as IMethodSymbol;
                for (int ai = 0; ai < hi.ArgumentList.Arguments.Count; ai++)
                {
                    var a = hi.ArgumentList.Arguments[ai];
                    // only a by-value argument may split - ref/out needs the lvalue
                    var v = a.RefKindKeyword.IsKind(SyntaxKind.None)
                        ? SplitVal(a.Expression, operand: true)
                        : Leaf(a.Expression, TranslateExpression(a.Expression));
                    string? pin = sym != null && ai < sym.Parameters.Length
                        && sym.Parameters[ai].DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is ParameterSyntax ps
                        ? MemberMarkers.CppTypeOf(ps, _model.Compilation.GetSemanticModel(ps.SyntaxTree)) : null;
                    callArgs.Add(new TacArg(v, pin));
                }
                return EmitStep(new TacCall(_tempN++, callee, callArgs, hi));
            }
            default:
            {
                // Opaque leaf: fold it. Statement-level splitting propagates only into an
                // invocation (its arguments may split - SplitExpr is statement-level by
                // contract); any other leaf renders with splitting off, so a lambda body
                // can never have computation hoisted out to statement scope.
                var save = _stmtSplit;
                _stmtSplit = e is InvocationExpressionSyntax;
                var r0 = TranslateExpression(e);
                _stmtSplit = save;
                return Leaf(e, r0);
            }
        }
    }

    // A rendered leaf atom; Primary mirrors the C++ grammar (re-embedding a
    // primary expression under an operator can't change precedence).
    private static TacVal Leaf(ExpressionSyntax e, string rendered)
        => new TacLeaf(rendered, e is IdentifierNameSyntax or LiteralExpressionSyntax
            or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax
            or InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax
            or ThisExpressionSyntax or ParenthesizedExpressionSyntax);

    private TacVal EmitStep(TacInstr i)
    {
        if (_tacCapture != null) _tacCapture.Add(i);
        else PrintStep(i, TacIr.NoDefs);
        return new TacTemp(i.Dst);
    }

    private TacVal EmitCond(TacCond c)
    {
        if (_tacCapture != null) { _tacCapture.Add(c); return new TacTemp(c.Dst); }
        if (TacIr.Foldable(c)) return new TacLeaf(TacIr.Fold(c, TacIr.NoDefs), Primary: false);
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
        WriteRaw($"{new string(' ', col)}auto&& __t{i.Dst} = {TacIr.Rhs(i, defs)};");
    }

    // The explicit-branch print of a diamond that must not fold (a step consumed
    // outside the value graph, or a ?? whose left re-read could re-evaluate):
    // the Pre steps print unconditionally, then a declared typed local assigned
    // per path - branch-assigned, so it can't be auto&&.
    private void PrintCondBranches(TacCond c, IReadOnlyDictionary<int, TacInstr> outer)
    {
        var defs = PrintSteps(c.Pre, outer);
        var cond = TacIr.Val(c.Cond, defs, operand: true);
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
        WriteLine($"__t{dst} = {TacIr.Val(a.Value, defs, operand: true)};");
        _indent--;
        WriteLine("}");
    }

    // Statement-level splitting is active for the expression being rendered: set around
    // an expression-statement's root render, consumed by TranslateAssignment (simple-`=`
    // RHS) and TranslateArguments (by-value args), and switched off wherever rendering
    // descends into a context that must stay folded (lambda bodies, callees, register
    // RMWs, unsafe intrinsics).
    protected bool _stmtSplit;

    // Splitting introduces declarations, which C++ forbids jumping over. A jump
    // scope - a switch section, or a body containing a plain goto/label - handles
    // that per statement (GenerateStatement): a splitting statement brace-wraps
    // its temps, a local declaration keeps its initializer folded.
    protected bool _jumpScope;

    // Render fully folded (no TAC structure): set around a jump-scope
    // declaration's initializer, where neither temps nor braces are legal.
    protected bool _noSplit;

    // Marks the start of a member body for the TAC lowering: temp and label
    // numbering restart; a body carrying plain jumps becomes a jump scope.
    protected void BeginBody(SyntaxNode? body)
    {
        _tempN = 0;
        _condLabelN = 0;
        _noSplit = false;
        _jumpScope = body != null && body.DescendantNodes().Any(n =>
            (n is GotoStatementSyntax g && g.IsKind(SyntaxKind.GotoStatement)) || n is LabeledStatementSyntax);
    }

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
        var t = _model.GetTypeInfo(e).Type
            ?? throw new TranspileException(
                $"Could not resolve type of '{e}' at {e.GetLocation().GetLineSpan()}");
        return _typeMapper.MapType(t);
    }

    // Emits a line verbatim (no structural indent) - used for TAC primitives whose
    // leading whitespace encodes the C# source column. The async lowering redirects
    // this into the current state's sink.
    protected virtual void WriteRaw(string line) => _sb.AppendLine(line);

    protected string TranslateExpression(ExpressionSyntax expr)
    {
        return expr switch
        {
            LiteralExpressionSyntax lit => TranslateLiteral(lit),
            // `a ?? b` on a T? (a pointer per the contract) is a null-guarded pick.
            // `is`/`as` are RTTI type tests with no minuteOS equivalent - fail loud.
            BinaryExpressionSyntax coalesce when coalesce.IsKind(SyntaxKind.CoalesceExpression)
                => $"({TranslateExpression(coalesce.Left)} ? {TranslateExpression(coalesce.Left)} : {TranslateExpression(coalesce.Right)})",
            BinaryExpressionSyntax typeTest when typeTest.IsKind(SyntaxKind.IsExpression) || typeTest.IsKind(SyntaxKind.AsExpression)
                => throw new TranspileException(
                    $"'{typeTest.OperatorToken.Text}' type tests are not supported at {typeTest.GetLocation().GetLineSpan()} - minuteOS has no RTTI"),
            BinaryExpressionSyntax bin => $"{TranslateExpression(bin.Left)} {bin.OperatorToken.Text} {TranslateExpression(bin.Right)}",
            PrefixUnaryExpressionSyntax pre => $"{RejectRegisterFieldMutation(pre.Operand, pre.OperatorToken)}{pre.OperatorToken.Text}{TranslateExpression(pre.Operand)}",
            // the null-suppression operator is a C#-side annotation only
            PostfixUnaryExpressionSyntax post when post.IsKind(SyntaxKind.SuppressNullableWarningExpression)
                => TranslateExpression(post.Operand),
            PostfixUnaryExpressionSyntax post => $"{RejectRegisterFieldMutation(post.Operand, post.OperatorToken)}{TranslateExpression(post.Operand)}{post.OperatorToken.Text}",
            ParenthesizedExpressionSyntax paren => $"({TranslateExpression(paren.Expression)})",
            MemberAccessExpressionSyntax access => TranslateMemberAccess(access),
            InvocationExpressionSyntax invocation => TranslateInvocation(invocation),
            ObjectCreationExpressionSyntax creation => TranslateObjectCreation(creation),
            // A register view built from scratch (reg = new() { F = v, ... }): the
            // listed fields compose into one value, unlisted fields are zero.
            ImplicitObjectCreationExpressionSyntax ioc
                when MemberMarkers.RegisterFieldsPrefix(_model.GetTypeInfo(ioc).Type) is string pfx
                => ComposeRegisterInit(ioc.Initializer, pfx).Values is { Length: > 0 } v ? v : "0",
            ImplicitObjectCreationExpressionSyntax { Initializer: not null } ioc
                => throw new TranspileException(
                    $"Object initializer at {ioc.GetLocation().GetLineSpan()} is not supported - assign the members after construction"),
            // `new()`: value-init for no args, else a constructor call on the target type
            ImplicitObjectCreationExpressionSyntax ioc => ioc.ArgumentList.Arguments.Count == 0
                ? "{}"
                : $"{_typeMapper.MapType(_model.GetTypeInfo(ioc).Type!)}({string.Join(", ", ioc.ArgumentList.Arguments.Select(a => TranslateExpression(a.Expression)))})",
            // A register view derived from another value (v with { F = x }): general
            // masked merge; the self-assigned form is caught in TranslateAssignment.
            WithExpressionSyntax w
                when MemberMarkers.RegisterFieldsPrefix(_model.GetTypeInfo(w.Expression).Type) is string pfx
                => TranslateRegisterWith(w, pfx),
            CastExpressionSyntax cast => $"({MapType(cast.Type)}){TranslateExpression(cast.Expression)}",
            IdentifierNameSyntax id => TranslateIdentifier(id),
            // Standalone `this` is the object (*this) - except where the declared
            // target is a nullable class type, i.e. a pointer per the T? = T*
            // contract. `this.x` never reaches here (handled in TranslateMemberAccess).
            ThisExpressionSyntax t => ThisTargetIsPointer(t)
                ? (_asyncSelf ?? "this")
                : (_asyncSelf != null ? $"(*{_asyncSelf})" : "(*this)"),
            ConditionalExpressionSyntax cond => $"{TranslateExpression(cond.Condition)} ? {TranslateExpression(cond.WhenTrue)} : {TranslateExpression(cond.WhenFalse)}",
            AssignmentExpressionSyntax assign => TranslateAssignment(assign),
            ElementAccessExpressionSyntax elem => $"{TranslateExpression(elem.Expression)}[{string.Join(", ", elem.ArgumentList.Arguments.Select(a => TranslateExpression(a.Expression)))}]",
            AwaitExpressionSyntax awaitExpr => TranslateAwait(awaitExpr),
            DefaultExpressionSyntax => "{}",
            SizeOfExpressionSyntax so => $"sizeof({MapType(so.Type)})",
            // `ref x` (ref returns/locals) - C++ references need no marker
            RefExpressionSyntax re => TranslateExpression(re.Expression),
            InitializerExpressionSyntax init => $"{{ {string.Join(", ", init.Expressions.Select(TranslateExpression))} }}",
            ArrayCreationExpressionSyntax ac when ac.Initializer != null => TranslateExpression(ac.Initializer),
            ImplicitArrayCreationExpressionSyntax iac => TranslateExpression(iac.Initializer),
            CollectionExpressionSyntax coll => $"{{ {string.Join(", ", coll.Elements.OfType<ExpressionElementSyntax>().Select(e => TranslateExpression(e.Expression)))} }}",
            GenericNameSyntax gn => TranslateGenericName(gn),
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
        var name = MemberMarkers.CppName(sym) is string cpp ? cpp : gn.Identifier.Text;
        if (_inFreeFunction && sym is { IsStatic: true } and (IMethodSymbol or IFieldSymbol or IPropertySymbol))
            return $"{sym.ContainingType.ToDisplayString().Replace(".", "::")}::{name}{targs}";
        if (_asyncSelf != null && sym is { IsStatic: false } and IMethodSymbol)
            return $"{_asyncSelf}->{name}{targs}";
        return $"{name}{targs}";
    }

    protected string TranslateLambda(LambdaExpressionSyntax lambda)
    {
        // The body runs at call time, not statement time - splitting must never
        // hoist a computation out of it (captured values may change in between).
        var save = _stmtSplit;
        _stmtSplit = false;
        // A lambda parameter without a declared type must become `auto x` - C++
        // rejects a bare identifier as a parameter.
        string Param(ParameterSyntax p) => p.Type != null ? $"{MapType(p.Type)} {p.Identifier.Text}" : $"auto {p.Identifier.Text}";
        // [&] covers locals, this, and the split-state __self alike; a hard-coded
        // [this] fails in free functions and never captures locals.
        var result = lambda switch
        {
            SimpleLambdaExpressionSyntax simple =>
                $"[&]({Param(simple.Parameter)}) {{ return {TranslateExpression((ExpressionSyntax)simple.ExpressionBody!)}; }}",
            ParenthesizedLambdaExpressionSyntax paren when paren.ExpressionBody != null =>
                $"[&]({string.Join(", ", paren.ParameterList.Parameters.Select(Param))}) {{ return {TranslateExpression((ExpressionSyntax)paren.ExpressionBody)}; }}",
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
            SyntaxKind.DefaultLiteralExpression => "{}",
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

    // Per-scope identifier substitutions (e.g. a conversion operator's parameter
    // becomes (*this)).
    protected readonly Dictionary<ISymbol, string> _identifierOverrides = new(SymbolEqualityComparer.Default);

    protected bool IsPointerReceiver(ExpressionSyntax receiver)
    {
        switch (_model.GetSymbolInfo(receiver).Symbol)
        {
            case IParameterSymbol p: return IsPointerType(p.Type);
            case IFieldSymbol f: return IsPointerType(f.Type);
            case IPropertySymbol pr: return IsPointerType(pr.Type);
            case IMethodSymbol m: return IsPointerType(m.ReturnType);
            case ILocalSymbol l: return IsPointerLocal(l);
            default: return IsPointerType(_model.GetTypeInfo(receiver).Type);
        }
    }

    private static bool IsPointerType(ITypeSymbol? t)
        => t is { IsReferenceType: true, NullableAnnotation: NullableAnnotation.Annotated };

    // Whether standalone `this` flows into a declared T? (= pointer) target.
    // Roslyn flow-types `this` as non-null, so the conversion target's annotation
    // is unusable - the *declared* type of the destination decides.
    private bool ThisTargetIsPointer(ThisExpressionSyntax t)
    {
        switch (t.Parent)
        {
            // argument: the corresponding parameter's declared type
            case ArgumentSyntax arg when arg.Parent is BaseArgumentListSyntax list
                && _model.GetSymbolInfo(list.Parent!).Symbol is IMethodSymbol m:
                int idx = list.Arguments.IndexOf(arg);
                return idx >= 0 && idx < m.Parameters.Length && IsPointerType(m.Parameters[idx].Type);

            // assignment: the declared type of the left-hand side
            case AssignmentExpressionSyntax a when a.Right == t:
                return IsPointerType(_model.GetSymbolInfo(a.Left).Symbol switch
                {
                    IFieldSymbol f => f.Type,
                    IPropertySymbol p => p.Type,
                    IParameterSymbol p => p.Type,
                    ILocalSymbol l => l.Type,
                    IMethodSymbol m => m.ReturnType,   // ref-returning target (Unsafe.As)
                    _ => null,
                });

            // return: the enclosing member's declared return type (a method, a
            // property/indexer accessor, or a local function - not the outer method).
            case ReturnStatementSyntax:
            case ArrowExpressionClauseSyntax:
                return EnclosingReturnType(t) is NullableTypeSyntax;

            // initializer: the declared type of the local
            case EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax decl } }:
                return decl.Type is NullableTypeSyntax;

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
        if (local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not VariableDeclaratorSyntax d
            || d.Parent is not VariableDeclarationSyntax decl)
            return IsPointerType(local.Type);
        if (!decl.Type.IsVar)
            return decl.Type is NullableTypeSyntax;
        return d.Initializer != null && IsPointerReceiver(d.Initializer.Value);
    }

    protected virtual string TranslateIdentifier(IdentifierNameSyntax id)
    {
        var sym = _model.GetSymbolInfo(id).Symbol;
        // an extension method's receiver is C++ `this`
        if (_receiver != null && SymbolEqualityComparer.Default.Equals(sym, _receiver)) return "this";
        if (sym != null && _identifierOverrides.TryGetValue(sym, out var subst)) return subst;
        // [CppName] pins an exact native name (macro/typedef/global); no getter call.
        if (MemberMarkers.CppName(sym) is string cpp) return cpp;
        // An [ExternC] reference is the flat C symbol - never type-qualified.
        if (MemberMarkers.ExternCName(sym) is string flat) return flat;
        // A C# property maps to a C++ getter method, so a read is a call.
        var call = sym is IPropertySymbol ? "()" : "";
        // In a free friend operator, a bare static-member reference needs its type.
        if (_inFreeFunction && sym is { IsStatic: true } and (IMethodSymbol or IFieldSymbol or IPropertySymbol or IEventSymbol))
            return $"{sym.ContainingType.ToDisplayString().Replace(".", "::")}::{id.Identifier.Text}{call}";
        // Split-state async body: implicit-this member access goes through __self.
        if (_asyncSelf != null && sym is { IsStatic: false } and (IMethodSymbol or IFieldSymbol or IPropertySymbol or IEventSymbol))
            return $"{_asyncSelf}->{id.Identifier.Text}{call}";
        return $"{id.Identifier.Text}{call}";
    }

    // C# property writes/compound-assignments become setter/getter calls; everything
    // else is a plain C++ assignment.
    protected virtual string TranslateAssignment(AssignmentExpressionSyntax assign)
    {
        // Statement-level splitting applies to the RHS of `=` and the arithmetic/
        // bitwise compound assignments (`??=` short-circuits - its RHS must stay
        // folded), and is consumed here so nothing nested (LHS, register operands)
        // splits: a register RMW is volatile and must stay a single folded MODMASK.
        var split = _stmtSplit && !assign.OperatorToken.IsKind(SyntaxKind.QuestionQuestionEqualsToken);
        _stmtSplit = false;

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
            return $"MODMASK({TranslateExpression(fma.Expression)}, {f}_Msk, "
                + $"({TranslateExpression(assign.Right)}) << {f}_Pos & {f}_Msk)";
        }

        // Whole-register RMW (X.R = X.R with { F = v, ... }): the idiomatic single
        // MODMASK - one volatile read, one write, all listed fields in one pass.
        if (assign.OperatorToken.IsKind(SyntaxKind.EqualsToken)
            && assign.Right is WithExpressionSyntax we
            && MemberMarkers.RegisterFieldsPrefix(_model.GetTypeInfo(we.Expression).Type) is string wpfx
            && we.Expression.ToString() == assign.Left.ToString())
        {
            var (masks, values) = ComposeRegisterInit(we.Initializer, wpfx);
            if (masks.Length > 0)
                return $"MODMASK({TranslateExpression(assign.Left)}, {masks}, {values})";
        }

        if (_model.GetSymbolInfo(assign.Left).Symbol is IPropertySymbol prop
            // an instance [CppName] property is a duck-typed field, not a setter
            && !(MemberMarkers.CppName(prop) != null && !prop.IsStatic))
        {
            var target = PropertyTarget(assign.Left);
            var rhs = split ? SplitExpr(assign.Right) : TranslateExpression(assign.Right);
            if (assign.OperatorToken.IsKind(SyntaxKind.EqualsToken))
                return $"{target}({rhs})";
            // e.g. Prop += x  ->  Prop(Prop() <op> x)
            var op = assign.OperatorToken.Text.TrimEnd('=');
            return $"{target}({target}() {op} {rhs})";
        }
        // The LHS must render before the RHS: the async lowering's write-suppression
        // is consumed by the LHS identifier render (see TranslateIdentifier).
        return $"{TranslateExpression(assign.Left)} {assign.OperatorToken.Text} "
            + (split ? SplitExpr(assign.Right) : TranslateExpression(assign.Right));
    }

    // ++/-- on a register field would translate through the masked-read path to an
    // increment of an rvalue; the register RMW must be explicit (reg = reg with {...}).
    // Returns "" for anything else (so it composes into the operator rendering).
    private string RejectRegisterFieldMutation(ExpressionSyntax operand, SyntaxToken op)
    {
        if ((op.IsKind(SyntaxKind.PlusPlusToken) || op.IsKind(SyntaxKind.MinusMinusToken))
            && operand is MemberAccessExpressionSyntax ma
            && MemberMarkers.RegisterFieldsPrefix(_model.GetTypeInfo(ma.Expression).Type) is not null)
            throw new TranspileException(
                $"'{op.Text}' on register field '{ma.Name}' at {operand.GetLocation().GetLineSpan()}"
                + " - RMW the whole register explicitly: reg = reg with { ... }");
        return "";
    }

    // The setter/getter reference for a property, without the call parentheses.
    private string PropertyTarget(ExpressionSyntax target)
    {
        if (target is MemberAccessExpressionSyntax ma)
        {
            if (ma.Expression is ThisExpressionSyntax || IsReceiver(ma.Expression))
                return (_asyncSelf != null ? _asyncSelf + "->" : "") + ma.Name.Identifier.Text;
            // Match TranslateMemberAccess: static/type uses ::, a pointer receiver
            // (T? contract or a C# pointer) uses ->, value access uses . — the write
            // path must not diverge from the read path.
            var op = _model.GetSymbolInfo(ma.Expression).Symbol is INamespaceOrTypeSymbol ? "::"
                : ma.IsKind(SyntaxKind.PointerMemberAccessExpression) || IsPointerReceiver(ma.Expression) ? "->"
                : ".";
            return $"{TranslateExpression(ma.Expression)}{op}{ma.Name.Identifier.Text}";
        }
        if (target is IdentifierNameSyntax id)
            return _asyncSelf != null && _model.GetSymbolInfo(id).Symbol is { IsStatic: false } and IPropertySymbol
                ? $"{_asyncSelf}->{id.Identifier.Text}"
                : id.Identifier.Text;
        return TranslateExpression(target);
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
                return (_asyncSelf != null ? _asyncSelf + "->" : "") + ma.Name.Identifier.Text;
            // Static access through a type/namespace uses ::, a pointer receiver
            // (T? contract) uses ->, instance access uses .
            var op = _model.GetSymbolInfo(ma.Expression).Symbol is INamespaceOrTypeSymbol ? "::"
                : IsPointerReceiver(ma.Expression) ? "->"
                : ".";
            return $"{TranslateExpression(ma.Expression)}{op}{ma.Name.Identifier.Text}";
        }
        if (callee is IdentifierNameSyntax cid)
            return _asyncSelf != null && _model.GetSymbolInfo(cid).Symbol is { IsStatic: false } and IMethodSymbol
                ? $"{_asyncSelf}->{cid.Identifier.Text}"
                : cid.Identifier.Text;
        return TranslateExpression(callee);
    }

    protected string TranslateMemberAccess(MemberAccessExpressionSyntax access)
    {
        // [CppName] pins an exact native name. On a static/type member the C#
        // receiver is dropped (a global macro/typedef); on an instance member it
        // is a duck-typed field access through the receiver (structural
        // constraints - the property-call parentheses are dropped too).
        var symbol = _model.GetSymbolInfo(access).Symbol;
        if (MemberMarkers.CppName(symbol) is string cpp)
        {
            if (symbol!.IsStatic || symbol is INamespaceOrTypeSymbol) return cpp;
            var recv = TranslateExpression(access.Expression);
            var accessOp = IsPointerReceiver(access.Expression) ? "->" : ".";
            return $"{recv}{accessOp}{cpp}";
        }

        // An [ExternC] callee is the flat C symbol - the class qualifier dropped.
        if (MemberMarkers.ExternCName(symbol) is string flat)
            return flat;

        // Register-field read (E.F on a [RegisterFields] view): masked extract.
        // Fully parenthesized - `>>` binds looser than arithmetic around it.
        if (symbol is IPropertySymbol
            && MemberMarkers.RegisterFieldsPrefix(_model.GetTypeInfo(access.Expression).Type) is string rpfx)
        {
            var f = $"{rpfx}_{access.Name.Identifier.Text}";
            return $"((({TranslateExpression(access.Expression)}) & {f}_Msk) >> {f}_Pos)";
        }

        // `.Length` on an array: countof() for a C-style array (a const/constexpr
        // static table field emitted as `T x[]`), else the array is a TypedSpan
        // value, whose element count is Count().
        if (access.Name.Identifier.Text == "Length"
            && _model.GetTypeInfo(access.Expression).Type is IArrayTypeSymbol)
            return IsCArrayField(_model.GetSymbolInfo(access.Expression).Symbol)
                ? $"countof({TranslateExpression(access.Expression)})"
                : $"{TranslateExpression(access.Expression)}.Count()";

        var right = access.Name.Identifier.Text;
        // A property read is a getter call.
        var call = _model.GetSymbolInfo(access).Symbol is IPropertySymbol ? "()" : "";

        // base.Member is a qualified access on the base class (property read keeps
        // its getter parentheses); a split-state body reaches the object via __self.
        if (access.Expression is BaseExpressionSyntax)
        {
            var qualified = $"{_model.GetTypeInfo(access.Expression).Type?.Name}::{right}{call}";
            return _asyncSelf != null && symbol is { IsStatic: false }
                ? $"{_asyncSelf}->{qualified}" : qualified;
        }

        var left = TranslateExpression(access.Expression);

        // `this.x` is always emitted as `this->x` - dropping the qualifier breaks
        // whenever a parameter OR local shadows the member. An extension receiver
        // (`self.x`) is `this`, so it takes the same path.
        if (access.Expression is ThisExpressionSyntax || IsReceiver(access.Expression))
            return (_asyncSelf != null ? _asyncSelf + "->" : "this->") + right + call;

        // Static/type/namespace access uses :: ; a pointer receiver (C# pointer
        // member access, or a nullable class per the T? = T* contract) uses -> ;
        // value access uses .
        var op = _model.GetSymbolInfo(access.Expression).Symbol is INamespaceOrTypeSymbol ? "::"
            : access.IsKind(SyntaxKind.PointerMemberAccessExpression) || IsPointerReceiver(access.Expression) ? "->"
            : ".";
        return $"{left}{op}{right}{call}";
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
    {
        // Captured eagerly: the Select is lazy and the ambient flag may have been
        // switched (e.g. around the callee render) by the time the args materialize.
        // Only a by-value argument may split - ref/out needs the original lvalue.
        var split = _stmtSplit && IsHoistableCall(invocation);
        return invocation.ArgumentList.Arguments.Select((a, i) =>
        {
            // operand position: a call argument that is itself a call hoists
            // into its own instruction (calls are instructions - docs/tac-ir.md)
            var text = split && a.RefKindKeyword.IsKind(SyntaxKind.None)
                ? SplitOperand(a.Expression) : TranslateExpression(a.Expression);
            if (_model.GetSymbolInfo(invocation).Symbol is IMethodSymbol callee
                && i < callee.Parameters.Length
                && callee.Parameters[i].DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is ParameterSyntax ps
                && MemberMarkers.CppTypeOf(ps, _model.Compilation.GetSemanticModel(ps.SyntaxTree)) is string pinned)
                return $"({pinned})({text})";
            return text;
        });
    }

    protected string TranslateInvocation(InvocationExpressionSyntax invocation)
    {
        // nameof(x) is a compile-time constant string, not a call.
        if (invocation.Expression is IdentifierNameSyntax { Identifier.Text: "nameof" }
            && _model.GetConstantValue(invocation) is { HasValue: true, Value: string nm })
            return $"\"{nm}\"";
        var args = TranslateArguments(invocation);
        // Config-mapped functions (System.Math.Min -> std::min) win over the receiver.
        if (MappedFunction(invocation) is string fn)
            return $"{fn}({string.Join(", ", args)})";
        // The unsafe intrinsics and the callee render with splitting off - they build
        // their own sub-renders (method groups, punning casts, possibly lambdas) that
        // must not hoist temps to statement scope.
        var save = _stmtSplit;
        _stmtSplit = false;
        var unsafeExpr = TranslateUnsafeIntrinsic(invocation);
        if (unsafeExpr != null) { _stmtSplit = save; return unsafeExpr; }
        var expr = TranslateExpression(invocation.Expression);
        _stmtSplit = save;
        return $"{expr}({string.Join(", ", args)})";
    }

    // System.Runtime.CompilerServices.Unsafe (plus the injected MinuteOS.Ptr) is
    // the C# surface for the reinterpretation C++ writes as casts (union punning,
    // header backrefs, untyped-memory <-> class-pointer conversions).
    private string? TranslateUnsafeIntrinsic(InvocationExpressionSyntax invocation)
    {
        if (_model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol m)
            return null;

        string Arg(int i) => TranslateExpression(invocation.ArgumentList.Arguments[i].Expression);
        string T(int i) => _typeMapper.MapType(m.TypeArguments[i]);

        if (m.ContainingType.ToDisplayString() == "MinuteOS.Ptr")
            return m.Name switch
            {
                "Cast" => $"(({T(0)}*)({Arg(0)}))",
                "Of" => $"({Arg(0)})",
                "Construct" => $"new({Arg(0)}) {T(0)}({string.Join(", ",
                    invocation.ArgumentList.Arguments.Skip(1).Select(a => TranslateExpression(a.Expression)))})",
                _ => null,
            };

        if (m.ContainingType.ToDisplayString() == "MinuteOS.KernelTask" && m.Name == "Run")
        {
            // the method-group argument names the member; obj's type qualifies it
            var methodArg = invocation.ArgumentList.Arguments[1].Expression;
            if (_model.GetSymbolInfo(methodArg).Symbol is not IMethodSymbol target)
                throw new TranspileException(
                    $"KernelTask.Run requires a method group at {invocation.GetLocation().GetLineSpan()}");
            var extra = string.Join("", invocation.ArgumentList.Arguments.Skip(2)
                .Select(a => ", " + TranslateExpression(a.Expression)));
            // _drTaskRun binds the call synchronously: it names the member directly
            // (obj->method(Root(), args...)) rather than passing a method pointer.
            return $"_drTaskRun({Arg(0)}, {target.Name}{extra})";
        }

        if (m.ContainingType.ToDisplayString() == "MinuteOS.Va")
            return m.Name switch
            {
                "Arg" => $"va_arg({Arg(0)}, {T(0)})",
                "Ptr" => $"va_arg({Arg(0)}, {T(0)}*)",
                "Copy" => $"va_copy({Arg(0)}, {Arg(1)})",
                "End" => $"va_end({Arg(0)})",
                _ => null,
            };

        if (m.ContainingType.ToDisplayString() != "System.Runtime.CompilerServices.Unsafe")
            return null;

        return m.Name switch
        {
            // As<TFrom, TTo>(ref x): the same storage viewed as TTo (assignable);
            // outer parens so member access binds to the cast, not through it
            "As" when m.TypeArguments.Length == 2 => $"(({T(1)}&)({Arg(0)}))",
            // Read<T>(p) / Write<T>(p, v): typed access through an untyped pointer
            "Read" => $"(*({T(0)}*)({Arg(0)}))",
            "Write" => $"*({T(0)}*)({Arg(0)}) = {Arg(1)}",
            // AsPointer<T>(ref x): the address of an lvalue
            "AsPointer" => $"(&({Arg(0)}))",
            "SizeOf" => $"sizeof({T(0)})",
            _ => throw new TranspileException(
                $"Unsupported Unsafe.{m.Name} at {invocation.GetLocation().GetLineSpan()}"),
        };
    }

    protected string? MappedFunction(InvocationExpressionSyntax invocation)
        => _model.GetSymbolInfo(invocation).Symbol is IMethodSymbol m
            && _typeMapper.Map.Functions.TryGetValue($"{m.ContainingType.ToDisplayString()}.{m.Name}", out var fn)
            ? fn : null;

    protected string TranslateObjectCreation(ObjectCreationExpressionSyntax creation)
    {
        // An explicit register-view creation composes like the target-typed form.
        if (MemberMarkers.RegisterFieldsPrefix(_model.GetTypeInfo(creation).Type) is string pfx)
            return ComposeRegisterInit(creation.Initializer, pfx).Values is { Length: > 0 } v ? v : "0";
        // No C++ equivalent in expression position - dropping the member
        // assignments would compile and run with default-valued members.
        if (creation.Initializer != null)
            throw new TranspileException(
                $"Object initializer at {creation.GetLocation().GetLineSpan()} is not supported - assign the members after construction");
        var type = MapType(creation.Type);
        var args = creation.ArgumentList?.Arguments.Select(a => TranslateExpression(a.Expression)) ?? Array.Empty<string>();
        return $"{type}({string.Join(", ", args)})";
    }

    // ---- register field views ([RegisterFields(prefix)]): a [CppName("uint32_t")]
    // struct whose properties name one hardware register's fields; every member
    // lowers through the CMSIS <prefix>_<FIELD>_Pos/_Msk defines. ----

    /// <summary>Composes an object/with initializer's `F = v` entries into the
    /// OR-of-masks and OR-of-positioned-values pair.</summary>
    private (string Masks, string Values) ComposeRegisterInit(InitializerExpressionSyntax? init, string pfx)
    {
        var masks = new List<string>();
        var values = new List<string>();
        if (init != null)
            foreach (var e in init.Expressions)
            {
                if (e is not AssignmentExpressionSyntax a || a.Left is not IdentifierNameSyntax f)
                    throw new TranspileException(
                        $"Register view initializer entry '{e}' at {e.GetLocation().GetLineSpan()} must be 'Field = value'");
                var name = $"{pfx}_{f.Identifier.Text}";
                masks.Add($"{name}_Msk");
                values.Add($"(({TranslateExpression(a.Right)}) << {name}_Pos & {name}_Msk)");
            }
        return (string.Join(" | ", masks), string.Join(" | ", values));
    }

    /// <summary>`v with { F = x, ... }` as a value: masked merge over v.</summary>
    private string TranslateRegisterWith(WithExpressionSyntax w, string pfx)
    {
        var (masks, values) = ComposeRegisterInit(w.Initializer, pfx);
        return masks.Length == 0
            ? TranslateExpression(w.Expression)
            : $"((({TranslateExpression(w.Expression)}) & ~({masks})) | {values})";
    }

    protected string GenerateParameterList(ParameterListSyntax paramList)
    {
        var parms = new List<string>();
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
