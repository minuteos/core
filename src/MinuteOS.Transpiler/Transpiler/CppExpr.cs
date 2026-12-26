namespace MinuteOS.Transpiler;

// The C++ expression form (docs/transpiler-architecture.md).

/// <summary>C++ operator precedence, tightest first: the order is compared.</summary>
enum CppPrec { Postfix, Unary, Multiplicative, Additive, Shift, Relational, Equality, BitAnd, BitXor, BitOr, And, Or, Assignment }

abstract record CppExpr
{
    public CppPrec Prec => this switch
    {
        CppText t => t.Level,
        CppUnary or CppCast or CppNew => CppPrec.Unary,
        CppBinary b => b.Op switch
        {
            "*" or "/" or "%" => CppPrec.Multiplicative,
            "+" or "-" => CppPrec.Additive,
            "<<" or ">>" => CppPrec.Shift,
            "<" or ">" or "<=" or ">=" => CppPrec.Relational,
            "==" or "!=" => CppPrec.Equality,
            "&" => CppPrec.BitAnd,
            "^" => CppPrec.BitXor,
            "|" => CppPrec.BitOr,
            "&&" => CppPrec.And,
            "||" => CppPrec.Or,
            _ => throw new InvalidOperationException($"no C++ binary operator `{b.Op}`"),
        },
        CppCond or CppAssign => CppPrec.Assignment,
        _ => CppPrec.Postfix,
    };

    public string Print() => this switch
    {
        CppText t => t.Text,
        CppBraces => "{}",
        // `- -x` must not print as a decrement
        CppUnary u => u.Op + (u.Operand is CppUnary inner && u.Op[^1] is '+' or '-' && inner.Op[0] == u.Op[^1]
            ? $"({inner.Print()})" : u.Operand.Under(CppPrec.Unary)),
        CppPostfix p => p.Operand.Under(CppPrec.Postfix) + p.Op,
        CppCast c => $"({c.Type}){c.Operand.Under(CppPrec.Unary)}",
        // left-associative: the right operand must bind tighter
        CppBinary b => $"{Operand(b, b.L, b.Prec)} {b.Op} {Operand(b, b.R, b.Prec - 1)}",
        CppCond { Then: null } c => $"{If(c.If)} ?: {Else(c.Else)}",
        // the grammar takes anything in the middle of a choice; a reader does not
        CppCond c => $"{If(c.If)} ? {c.Then.Under(CppPrec.Or)} : {Else(c.Else)}",
        CppAssign a => $"{a.Target.Under(CppPrec.Or)} {a.Op} {a.Value.Print()}",
        CppCall c => $"{c.Callee.Under(CppPrec.Postfix)}({string.Join(", ", c.Args.Select(a => a.Print()))})",
        CppNew n => $"new ({n.Place.Print()}) {n.Value.Print()}",
        CppMember m => m.Object.Under(CppPrec.Postfix) + m.Op + m.Name,
        CppIndex i => $"{i.Object.Under(CppPrec.Postfix)}[{string.Join(", ", i.Args.Select(a => a.Print()))}]",
        _ => throw new InvalidOperationException(),
    };

    // `a & b ? c : d`: compilers ask whether `b ? c : d` was meant
    private static string If(CppExpr e)
        => e is CppBinary { Prec: CppPrec.BitAnd or CppPrec.BitXor or CppPrec.BitOr } ? $"({e.Print()})" : e.Under(CppPrec.Or);

    // `a ? b : c = d` assigns in the last arm only; a reader takes it for an assignment to the choice
    private static string Else(CppExpr e) => e is CppAssign ? $"({e.Print()})" : e.Print();

    /// <summary>Printed as an operand of an operator that binds at `level`.</summary>
    public string Under(CppPrec level) => Prec <= level ? Print() : $"({Print()})";

    // -Wparentheses asks for more than the grammar: another operator inside a shift or a bitwise
    // one, `&&` inside `||`, a comparison inside a comparison, `!a` on the left of `&` or `|`.
    private static string Operand(CppBinary outer, CppExpr e, CppPrec level)
        => e is CppBinary inner
            && (inner.Prec != outer.Prec && outer.Prec is CppPrec.Shift or CppPrec.BitAnd or CppPrec.BitXor or CppPrec.BitOr
                || outer.Prec == CppPrec.Or && inner.Prec == CppPrec.And
                || outer.Prec is CppPrec.Relational or CppPrec.Equality && inner.Prec is CppPrec.Relational or CppPrec.Equality)
            || e is CppUnary { Op: "!" } && ReferenceEquals(e, outer.L) && outer.Prec is CppPrec.BitAnd or CppPrec.BitOr
            ? $"({e.Print()})" : e.Under(level);
}

/// <summary>Text a translator renders whole, labelled with the level its outermost operator binds at.</summary>
sealed record CppText(string Text, CppPrec Level) : CppExpr;

/// <summary>`{}`: value-initialization. Parenthesized, it would be a GNU statement expression.</summary>
sealed record CppBraces : CppExpr;

sealed record CppUnary(string Op, CppExpr Operand) : CppExpr;

sealed record CppPostfix(CppExpr Operand, string Op) : CppExpr;

sealed record CppCast(string Type, CppExpr Operand) : CppExpr;

sealed record CppBinary(CppExpr L, string Op, CppExpr R) : CppExpr;

/// <summary>`a ? b : c`, or GNU `a ?: c` (Then null), which reads `a` once.</summary>
sealed record CppCond(CppExpr If, CppExpr? Then, CppExpr Else) : CppExpr;

sealed record CppAssign(CppExpr Target, string Op, CppExpr Value) : CppExpr;

sealed record CppCall(CppExpr Callee, IReadOnlyList<CppExpr> Args) : CppExpr;

sealed record CppNew(CppExpr Place, CppCall Value) : CppExpr;

sealed record CppMember(CppExpr Object, string Op, string Name) : CppExpr;

sealed record CppIndex(CppExpr Object, IReadOnlyList<CppExpr> Args) : CppExpr;

/// <summary>The types an operator's operands are taken through and its result brought back to: an enum's arithmetic runs on its underlying type.</summary>
readonly record struct CppCasts(string? L, string? R, string? To)
{
    public CppExpr Binary(CppExpr l, string op, CppExpr r) => Back(new CppBinary(Through(L, l), op, Through(R, r)));
    public CppExpr Unary(string op, CppExpr v) => Back(new CppUnary(op, Through(L, v)));
    private static CppExpr Through(string? type, CppExpr e) => type == null ? e : new CppCast(type, e);
    private CppExpr Back(CppExpr e) => To == null ? e : new CppCast(To, e);
}
