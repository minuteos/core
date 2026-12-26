using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace MinuteOS.Transpiler;

// SPIKE (not for merge): lowers an expression from Roslyn's bound tree next to the syntax path and compares the two.
partial class CppCodeGenerator
{
    private int _exprDepth;
    private bool _inShadow;
    private List<string>? _delegated;

    private sealed class NotBound(string what) : Exception(what);

    private void Shadow(ExpressionSyntax expr, CppExpr syntaxPath)
    {
        if (expr is ParenthesizedExpressionSyntax) return;
        _inShadow = true;
        _delegated = new();
        // the splitter runs inside the syntax path and leaves steps behind: the shadow must not
        var (split, temps, capture) = (_stmtSplit, _tempN, _tacCapture);
        (_stmtSplit, _tacCapture) = (false, null);
        try
        {
            var op = _model.GetOperation(expr) ?? throw new NotBound("no operation: " + expr.Kind());
            // an implicit conversion shares its operand's syntax: the syntax path meets both at this node
            while (op.Parent is IConversionOperation { IsImplicit: true } up && up.Syntax == expr) op = up;
            var bound = Bound(op).Print();
            BoundShadow.Record(expr, op, syntaxPath.Print(), bound, _delegated);
        }
        catch (NotBound e) { BoundShadow.Unsupported(e.Message); }
        catch (TranspileException e) { BoundShadow.Unsupported("refused in shadow: " + e.Message.Split(" at ")[0]); }
        finally { _inShadow = false; _delegated = null; (_stmtSplit, _tempN, _tacCapture) = (split, temps, capture); }
    }

    // What the bound tree does not yet lower itself goes back to the syntax path, by its own node.
    private CppExpr Delegate(IOperation op)
    {
        if (op.Syntax is not ExpressionSyntax syntax) throw new NotBound("not an expression: " + op.Kind);
        _delegated!.Add(op.Kind == OperationKind.None ? "None:" + syntax.Kind() : op.Kind.ToString());
        while (syntax is ParenthesizedExpressionSyntax p) syntax = p.Expression;
        return _anchored.TryGetValue(syntax, out var temp) ? temp : Node(syntax);
    }

    private CppExpr Bound(IOperation op)
    {
        BoundShadow.Seen(op);
        if (op.Syntax is ExpressionSyntax at && _anchored.TryGetValue(at, out var temp) && !(op is IConversionOperation { IsImplicit: true })) return temp;
        switch (op)
        {
            case IConversionOperation c: return Conversion(c);
            case IBinaryOperation { OperatorMethod: null } b: return Binary(b);
            case IUnaryOperation { OperatorMethod: null } u when Token(u.OperatorKind) is { } token:
                return Arithmetic(u, [u.Operand], v => new CppUnary(token, v[0]));
            case IConditionalOperation { WhenFalse: { } otherwise } c when c.Syntax is ConditionalExpressionSyntax:
                return new CppCond(Bound(c.Condition), Bound(c.WhenTrue), Bound(otherwise));
            case ICoalesceOperation c:
                return new CppCond(Bound(c.Value), null, Bound(c.WhenNull));
            case ILiteralOperation { Syntax: LiteralExpressionSyntax lit }:
                return new CppText(TranslateLiteral(lit), CppPrec.Postfix);
            // THE ENUM RULE, part 3: a compound store or a step of an enum is a store of its arithmetic - nothing new, only a place read twice
            case ICompoundAssignmentOperation { OperatorMethod: null, Target: var place } a when Repeatable(place) && IsProgramEnum(place.Type):
                return new CppAssign(Bound(place), "=", Arithmetic(a, [place, a.Value], v => new CppBinary(v[0], BinaryToken(a.OperatorKind), v[1]), place.Type));
            case IIncrementOrDecrementOperation { OperatorMethod: null, Target: var place } step when Repeatable(place) && IsProgramEnum(place.Type)
                && (!step.IsPostfix || step.Parent is IExpressionStatementOperation or IForLoopOperation):
                return new CppAssign(Bound(place), "=", Arithmetic(step, [place], v => new CppBinary(v[0], step.Kind == OperationKind.Increment ? "+" : "-", Atom("1"))));
            default: return Delegate(op);
        }
    }

    private static bool IsProgramEnum(ITypeSymbol? t) => t is INamedTypeSymbol { TypeKind: TypeKind.Enum } en && !ObjectModel.Native(en);

    // A place whose every read is the same and runs no code: a local, a parameter, a field of such a place.
    private static bool Repeatable(IOperation place) => place switch
    {
        ILocalReferenceOperation or IParameterReferenceOperation or IInstanceReferenceOperation => true,
        IFieldReferenceOperation f => f.Instance == null || Repeatable(f.Instance),
        _ => false,
    };

    private CppExpr Conversion(IConversionOperation c)
    {
        BoundShadow.Conversion(c);
        if (c.OperatorMethod != null) return Delegate(c);
        if (!c.IsImplicit)
            return c.Syntax is CastExpressionSyntax cast ? new CppCast(MapType(cast.Type), Bound(c.Operand)) : Delegate(c);
        var value = Bound(c.Operand);
        // THE ENUM RULE, part 1: only a constant 0 becomes an enum by itself, and C++ wants to be told
        return c.GetConversion().IsEnumeration && c.Type is INamedTypeSymbol en && !ObjectModel.Native(en) && !MeetsRegisterField(c)
            ? new CppCast(_typeMapper.MapType(en), value) : value;
    }

    private static bool MeetsRegisterField(IOperation zero)
    {
        static IOperation Bare(IOperation o) => o is IConversionOperation { IsImplicit: true } c ? Bare(c.Operand) : o;
        var other = zero.Parent switch
        {
            ISimpleAssignmentOperation a when a.Value == zero => a.Target,
            IBinaryOperation b => Bare(b.LeftOperand == zero ? b.RightOperand : b.LeftOperand),
            _ => null,
        };
        return other is IMemberReferenceOperation m && MemberMarkers.RegisterFieldsPrefix(m.Member.ContainingType) != null;
    }

    private static string BinaryToken(BinaryOperatorKind kind) => kind switch
    {
        BinaryOperatorKind.Add => "+", BinaryOperatorKind.Subtract => "-", BinaryOperatorKind.Multiply => "*",
        BinaryOperatorKind.Divide => "/", BinaryOperatorKind.Remainder => "%",
        BinaryOperatorKind.LeftShift => "<<", BinaryOperatorKind.RightShift => ">>",
        BinaryOperatorKind.And => "&", BinaryOperatorKind.Or => "|", BinaryOperatorKind.ExclusiveOr => "^",
        BinaryOperatorKind.ConditionalAnd => "&&", BinaryOperatorKind.ConditionalOr => "||",
        BinaryOperatorKind.Equals => "==", BinaryOperatorKind.NotEquals => "!=",
        BinaryOperatorKind.LessThan => "<", BinaryOperatorKind.LessThanOrEqual => "<=",
        BinaryOperatorKind.GreaterThan => ">", BinaryOperatorKind.GreaterThanOrEqual => ">=",
        _ => throw new NotBound("binary " + kind),
    };

    private CppExpr Binary(IBinaryOperation b)
    {
        if (b.Syntax is BinaryExpressionSyntax written) RequireOperator(written);
        var op = BinaryToken(b.OperatorKind);
        return b.OperatorKind is >= BinaryOperatorKind.Equals and <= BinaryOperatorKind.GreaterThan
            ? new CppBinary(Bound(b.LeftOperand), op, Bound(b.RightOperand))
            : Arithmetic(b, [b.LeftOperand, b.RightOperand], v => new CppBinary(v[0], op, v[1]));
    }

    private static string? Token(UnaryOperatorKind kind) => kind switch
    {
        UnaryOperatorKind.Minus => "-", UnaryOperatorKind.Plus => "+", UnaryOperatorKind.BitwiseNegation => "~", UnaryOperatorKind.Not => "!",
        _ => null,
    };

    // THE ENUM RULE, part 2: an enum's arithmetic runs on its underlying type and comes back as the type C# gives the result.
    private CppExpr Arithmetic(IOperation op, IOperation[] operands, Func<CppExpr[], CppExpr> build, ITypeSymbol? to = null)
    {
        static INamedTypeSymbol? Enum(ITypeSymbol? t) => t is INamedTypeSymbol { TypeKind: TypeKind.Enum } en && !ObjectModel.Native(en) ? en : null;
        // the operand as the operator takes it: C# may have converted an enum to its underlying type on the way in
        static ITypeSymbol? Taken(IOperation o) => o is IConversionOperation { IsImplicit: true, Operand.Type: { TypeKind: TypeKind.Enum } inner } ? inner : o.Type;
        var values = operands.Select(Bound).ToArray();
        if (!operands.Any(o => Enum(Taken(o)) != null)) return build(values);
        for (var i = 0; i < operands.Length; i++)
            if (Enum(Taken(operands[i])) is { } en) values[i] = new CppCast(_typeMapper.MapType(en.EnumUnderlyingType!), values[i]);
        return new CppCast(_typeMapper.MapType(to ?? op.Type!), build(values));
    }
}

static class BoundShadow
{
    public static readonly bool On = Environment.GetEnvironmentVariable("MINUTE_SHADOW") != null;
    private static readonly object s_lock = new();
    private static int s_same, s_differ, s_rootDelegated, s_split;
    private static readonly Dictionary<string, int> s_unsupported = new(), s_delegated = new(), s_ops = new(), s_conversions = new(), s_owned = new();
    private static readonly List<string> s_diffs = new();

    static BoundShadow()
    {
        if (!On) return;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Write();
    }

    private static void Bump(Dictionary<string, int> d, string k) { lock (s_lock) d[k] = d.GetValueOrDefault(k) + 1; }

    public static void Seen(IOperation op) => Bump(s_ops, op.Kind.ToString());
    public static void Unsupported(string what) => Bump(s_unsupported, what);

    public static void Conversion(IConversionOperation c)
    {
        var k = c.GetConversion();
        var kind = c.OperatorMethod != null ? "user-defined"
            : k.IsIdentity ? "identity" : k.IsEnumeration ? "enumeration" : k.IsNumeric ? "numeric" : k.IsNullLiteral ? "null literal"
            : k.IsDefaultLiteral ? "default literal" : k.IsNullable ? "nullable" : k.IsBoxing ? "boxing" : k.IsUnboxing ? "unboxing"
            : k.IsReference ? "reference" : k.IsPointer ? "pointer" : k.IsMethodGroup ? "method group" : k.IsAnonymousFunction ? "lambda"
            : k.IsConstantExpression ? "constant" : k.IsInterpolatedString ? "interpolated string" : k.IsCollectionExpression ? "collection"
            : k.IsSwitchExpression || k.IsConditionalExpression ? "target-typed" : k.IsStackAlloc ? "stackalloc" : k.IsInlineArray ? "inline array" : "other";
        Bump(s_conversions, (c.IsImplicit ? "implicit " : "explicit ") + kind);
    }

    public static void Record(ExpressionSyntax expr, IOperation root, string syntaxPath, string bound, List<string> delegated)
    {
        lock (s_lock)
        {
            foreach (var d in delegated) s_delegated[d] = s_delegated.GetValueOrDefault(d) + 1;
            if (syntaxPath != bound && (syntaxPath.Contains("__t") || bound.Contains("__t"))) { s_split++; return; }
            if (syntaxPath == bound)
            {
                s_same++;
                if (delegated.Count == 1 && delegated[0] == (root.Kind == OperationKind.None ? "None:" + expr.Kind() : root.Kind.ToString())) s_rootDelegated++;
                else s_owned[delegated.Count == 0 ? "fully bound" : "bound over delegated leaves"] = s_owned.GetValueOrDefault(delegated.Count == 0 ? "fully bound" : "bound over delegated leaves") + 1;
            }
            else
            {
                s_differ++;
                if (s_diffs.Count < 400) s_diffs.Add($"C#:     {expr}\n  syntax: {syntaxPath}\n  bound:  {bound}");
            }
        }
    }

    private static void Write()
    {
        var path = Environment.GetEnvironmentVariable("MINUTE_SHADOW")! + "." + Environment.ProcessId;
        string Table(Dictionary<string, int> d) => string.Join("\n", d.OrderByDescending(p => p.Value).Select(p => $"  {p.Value,7}  {p.Key}"));
        lock (s_lock)
            File.WriteAllText(path,
                $"outermost expressions compared: {s_same + s_differ}\n  identical: {s_same} (of which the root itself was delegated: {s_rootDelegated})\n  differ: {s_differ}\n  not comparable, the statement splitter ran inside the lowering (temps differ): {s_split}\n"
                + $"\nidentical, by ownership:\n{Table(s_owned)}\n\nnot lowered:\n{Table(s_unsupported)}\n\ndelegated to the syntax path, by operation kind:\n{Table(s_delegated)}\n"
                + $"\noperations met:\n{Table(s_ops)}\n\nconversions met:\n{Table(s_conversions)}\n\ndifferences (first {s_diffs.Count}):\n{string.Join("\n", s_diffs)}\n");
    }
}
