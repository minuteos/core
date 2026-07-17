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
    private static string CaseLabelName(string caseValue)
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
                GenerateLocalDeclaration(local);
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
                if (!_noSplit && ContainsInvocation(whileStmt.Condition))
                {
                    WriteLine("for (;;)");
                    WriteLine("{");
                    _indent++;
                    int nw = _tempN;
                    var wc = SplitExpr(whileStmt.Condition);
                    if (_tempN != nw) EmitLineDirective(whileStmt, force: true);
                    WriteLine($"if (!({wc})) break;");
                    GenerateLoopBody(whileStmt.Statement);
                    _indent--;
                    WriteLine("}");
                }
                else
                {
                    WriteLine($"while ({TranslateExpression(whileStmt.Condition)})");
                    GenerateEmbeddedStatement(whileStmt.Statement);
                }
                break;

            case DoStatementSyntax doStmt:
                NoteBackedge();
                WriteLine("do");
                GenerateEmbeddedStatement(doStmt.Statement);
                WriteLine($"while ({TranslateExpression(doStmt.Condition)});");
                break;

            case ForStatementSyntax forStmt:
            {
                NoteBackedge();
                var forInc = string.Join(", ", forStmt.Incrementors.Select(TranslateExpression));
                if (!_noSplit && forStmt.Condition != null && ContainsInvocation(forStmt.Condition))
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
                    GenerateLoopBody(forStmt.Statement);
                    _indent--;
                    WriteLine("}");
                    _indent--;
                    WriteLine("}");
                }
                else
                {
                    var forCond = forStmt.Condition != null ? TranslateExpression(forStmt.Condition) : "";
                    WriteLine($"for ({ForInit(forStmt)}; {forCond}; {forInc})");
                    GenerateEmbeddedStatement(forStmt.Statement);
                }
                break;
            }

            case ForEachStatementSyntax forEach:
                NoteBackedge();
                WriteLine($"for (auto {forEach.Identifier.Text} : {TranslateExpression(forEach.Expression)})");
                GenerateEmbeddedStatement(forEach.Statement);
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
                    // No splitting here: a temp declaration would be crossed by
                    // the later case labels, and braces would break C#'s shared
                    // declaration space across sections.
                    var noSplit = _noSplit;
                    _noSplit = true;
                    foreach (var s in section.Statements)
                        GenerateStatement(s);
                    _noSplit = noSplit;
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
    protected virtual void GenerateContinue(ContinueStatementSyntax stmt) => WriteLine("continue;");

    // Kernel exceptions are async-result values; only async methods can throw
    // (the async generator overrides this with the direct-resume lowering).
    protected virtual void GenerateThrow(ThrowStatementSyntax t)
        => throw new TranspileException(
            $"throw outside an async method at {t.GetLocation().GetLineSpan()} - kernel exceptions are async results");

    /// <summary>Deconstructs `throw new ExType(value)` for an [Exception] type;
    /// null value expression means 0.</summary>
    protected (string Type, ExpressionSyntax? Value)? ExceptionParts(ThrowStatementSyntax t)
    {
        if (t.Expression is ObjectCreationExpressionSyntax oc
            && MemberMarkers.IsExceptionType(_model.GetTypeInfo(oc.Type).Type))
            return (MapType(oc.Type), oc.ArgumentList?.Arguments.FirstOrDefault()?.Expression);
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

    // TAC lowering of an expression: split into one-primitive-per-statement plain-local
    // temps (`auto&& __tN = ...;`), left-deep so evaluation order and value match the
    // folded form - the optimizer folds them straight back (verified -Os-identical).
    // Only pure, order-neutral node kinds split; anything with control flow or side
    // effects (calls, &&/||/??, ?:, ++/--, assignments) stays an opaque leaf emitted folded.
    // Returns a safe-to-embed atom: a temp name, or a leaf rendering - parenthesized
    // only in operand position (a root atom lands in an assignment/argument/return
    // slot, where parens would be pure churn against the folded form).
    protected string SplitExpr(ExpressionSyntax e) => SplitExpr(e, operand: false);

    /// <summary>Operand-position TAC lowering: the returned atom re-embeds into a
    /// parent operator, so an opaque leaf is parenthesized unless primary. Used by the
    /// async decomposition for its pure sub-lowerings.</summary>
    protected string SplitOperand(ExpressionSyntax e) => SplitExpr(e, operand: true);

    private string SplitExpr(ExpressionSyntax e, bool operand)
    {
        if (_noSplit) return Wrap(e, TranslateExpression(e), operand);
        // A compile-time-constant subexpression has no runtime step to observe, and
        // splitting it only perturbs the backend - fold it whole.
        if (_model.GetConstantValue(e).HasValue) return Wrap(e, TranslateExpression(e), operand);
        switch (e)
        {
            case ParenthesizedExpressionSyntax p:
                return SplitExpr(p.Expression, operand);
            case BinaryExpressionSyntax b when IsSplittableBinary(b):
            {
                var l = SplitExpr(b.Left, operand: true);
                var r = SplitExpr(b.Right, operand: true);
                return EmitTemp(b, $"{l} {b.OperatorToken.Text} {r}");
            }
            case PrefixUnaryExpressionSyntax u when u.Kind() is SyntaxKind.UnaryMinusExpression
                    or SyntaxKind.UnaryPlusExpression or SyntaxKind.BitwiseNotExpression
                    or SyntaxKind.LogicalNotExpression:
                return EmitTemp(u, $"{u.OperatorToken.Text}{SplitExpr(u.Operand, operand: true)}");
            // Short-circuit and conditional expressions expand into explicit
            // branches around TAC (docs/tac-ir.md M2): control flow never hides
            // inside an instruction, and the conditionally-evaluated side really
            // is conditional in the emitted code. The temp is a declared typed
            // local (assigned per branch), so it stays a plain local.
            case BinaryExpressionSyntax sc when sc.Kind() is SyntaxKind.LogicalAndExpression
                    or SyntaxKind.LogicalOrExpression:
            {
                bool isAnd = sc.IsKind(SyntaxKind.LogicalAndExpression);
                var l = SplitExpr(sc.Left, operand: true);
                var t = DeclareTemp(sc, "bool", l);
                WriteLine($"if ({(isAnd ? t : $"!{t}")})");
                WriteLine("{");
                _indent++;
                WriteLine($"{t} = {SplitExpr(sc.Right, operand: true)};");
                _indent--;
                WriteLine("}");
                return t;
            }
            case BinaryExpressionSyntax co when co.IsKind(SyntaxKind.CoalesceExpression):
            {
                var l = SplitExpr(co.Left, operand: true);
                var t = DeclareTemp(co, ExprCppType(co), l);
                WriteLine($"if (!{t})");
                WriteLine("{");
                _indent++;
                WriteLine($"{t} = {SplitExpr(co.Right, operand: true)};");
                _indent--;
                WriteLine("}");
                return t;
            }
            case ConditionalExpressionSyntax ce:
            {
                var c = SplitExpr(ce.Condition, operand: true);
                var t = DeclareTemp(ce, ExprCppType(ce), value: null);
                WriteLine($"if ({c})");
                WriteLine("{");
                _indent++;
                WriteLine($"{t} = {SplitExpr(ce.WhenTrue, operand: true)};");
                _indent--;
                WriteLine("}");
                WriteLine("else");
                WriteLine("{");
                _indent++;
                WriteLine($"{t} = {SplitExpr(ce.WhenFalse, operand: true)};");
                _indent--;
                WriteLine("}");
                return t;
            }
            case CastExpressionSyntax c:
                return EmitTemp(c, $"({MapType(c.Type)}){SplitExpr(c.Expression, operand: true)}");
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
                // An operand-position call hoists into its own temp, so every call
                // is a distinct instruction (a potential ownership-transfer point -
                // docs/tac-ir.md). Only a transpiled callee: a native-mapped one may
                // be a macro whose argument/evaluation semantics hoisting changes.
                if (operand && e is InvocationExpressionSyntax hi && IsHoistableCall(hi))
                    return EmitTemp(e, r0);
                return Wrap(e, r0, operand);
            }
        }
    }

    // In operand position, parenthesize unless the expression is primary, so
    // re-embedding in a parent operator can't change precedence.
    private static string Wrap(ExpressionSyntax e, string rendered, bool operand)
        => !operand || e is IdentifierNameSyntax or LiteralExpressionSyntax
            or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax
            or InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax
            or ThisExpressionSyntax or ParenthesizedExpressionSyntax
            ? rendered : $"({rendered})";

    // Statement-level splitting is active for the expression being rendered: set around
    // an expression-statement's root render, consumed by TranslateAssignment (simple-`=`
    // RHS) and TranslateArguments (by-value args), and switched off wherever rendering
    // descends into a context that must stay folded (lambda bodies, callees, register
    // RMWs, unsafe intrinsics).
    protected bool _stmtSplit;

    // Splitting introduces declarations, which C++ forbids jumping over: inside a
    // switch section (case labels cross them; braces would break C#'s shared section
    // scope) and in any body containing a plain goto/label, splitting is suppressed.
    protected bool _noSplit;

    // Marks the start of a member body for the TAC lowering: temp numbering restarts
    // and jump-carrying bodies suppress splitting entirely.
    protected void BeginBody(SyntaxNode? body)
    {
        _tempN = 0;
        _noSplit = body != null && body.DescendantNodes().Any(n =>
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

    // A declared (typed) TAC temp - branch-assigned expansions can't use auto&&.
    private string DeclareTemp(ExpressionSyntax node, string type, string? value)
    {
        var name = $"__t{_tempN++}";
        EmitLineDirective(node, force: true);
        int col = node.GetLocation().GetLineSpan().StartLinePosition.Character;
        WriteRaw($"{new string(' ', col)}{type} {name}{(value != null ? $" = {value}" : "")};");
        return name;
    }

    private string EmitTemp(ExpressionSyntax node, string rhs)
    {
        // auto&& binds to the (lifetime-extended) result without copying or decaying it -
        // for a user-defined operator returning a class type, plain `auto` would add a
        // copy the folded form never made. The temp only feeds arithmetic or an
        // assignment, so its becoming a named lvalue can't change overload resolution.
        var name = $"__t{_tempN++}";
        // Re-assert the sub-expression's line (the compiler auto-increments per physical
        // line, so several primitives from one C# line would otherwise drift), then
        // indent so the first token sits at the sub-expression's C# column: GCC records
        // that physical column into the DWARF line table, so a debugger steps to the
        // exact C# line:column. Whitespace + #line are invisible to codegen (-Os unchanged).
        EmitLineDirective(node, force: true);
        int col = node.GetLocation().GetLineSpan().StartLinePosition.Character;
        WriteRaw($"{new string(' ', col)}auto&& {name} = {rhs};");
        return name;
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
