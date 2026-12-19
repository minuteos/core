using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

// The C++ expression form decides parentheses by precedence (docs/transpiler-architecture.md).
public class CppExprTests
{
    private static CppExpr N(string name) => new CppText(name, CppPrec.Postfix);
    private static CppExpr Bin(CppExpr l, string op, CppExpr r) => new CppBinary(l, op, r);

    [Fact]
    public void Binary_GroupsOnlyWhatThePrecedenceWouldRegroup()
    {
        Assert.Equal("a + b * c", Bin(N("a"), "+", Bin(N("b"), "*", N("c"))).Print());
        Assert.Equal("(a + b) * c", Bin(Bin(N("a"), "+", N("b")), "*", N("c")).Print());
        Assert.Equal("a < b && c < d", Bin(Bin(N("a"), "<", N("b")), "&&", Bin(N("c"), "<", N("d"))).Print());
        Assert.Equal("a | b | c", Bin(Bin(N("a"), "|", N("b")), "|", N("c")).Print());
    }

    [Fact]
    public void Binary_IsLeftAssociative()
    {
        Assert.Equal("a - b - c", Bin(Bin(N("a"), "-", N("b")), "-", N("c")).Print());
        Assert.Equal("a - (b - c)", Bin(N("a"), "-", Bin(N("b"), "-", N("c"))).Print());
    }

    [Theory]
    [InlineData("|", "<<", "a | (b << c)")]
    [InlineData("<<", "+", "a << (b + c)")]
    [InlineData("||", "&&", "a || (b && c)")]
    [InlineData("!=", "==", "a != (b == c)")]
    [InlineData("&&", "==", "a && b == c")]
    public void Binary_GroupsTheMixesACompilerWarnsAbout(string outer, string inner, string printed)
        => Assert.Equal(printed, Bin(N("a"), outer, Bin(N("b"), inner, N("c"))).Print());

    [Fact]
    public void ComparisonInAComparison_IsGroupedOnEitherSide()
        => Assert.Equal("(a == b) != c", Bin(Bin(N("a"), "==", N("b")), "!=", N("c")).Print());

    [Fact]
    public void Unary_AndCast_WrapWhatBindsLooser()
    {
        Assert.Equal("-a", new CppUnary("-", N("a")).Print());
        Assert.Equal("-(a + b)", new CppUnary("-", Bin(N("a"), "+", N("b"))).Print());
        Assert.Equal("(int)a", new CppCast("int", N("a")).Print());
        Assert.Equal("(int)(a + b)", new CppCast("int", Bin(N("a"), "+", N("b"))).Print());
        Assert.Equal("(int)-a", new CppCast("int", new CppUnary("-", N("a"))).Print());
        Assert.Equal("-a * b", Bin(new CppUnary("-", N("a")), "*", N("b")).Print());
    }

    [Fact]
    public void Unary_OverTheSameSign_DoesNotBecomeAStep()
    {
        Assert.Equal("-(-a)", new CppUnary("-", new CppUnary("-", N("a"))).Print());
        Assert.Equal("-(--a)", new CppUnary("-", new CppUnary("--", N("a"))).Print());
        Assert.Equal("+(+a)", new CppUnary("+", new CppUnary("+", N("a"))).Print());
        Assert.Equal("!!a", new CppUnary("!", new CppUnary("!", N("a"))).Print());
    }

    [Fact]
    public void Postfix_BindsTighterThanUnary()
    {
        Assert.Equal("a++", new CppPostfix(N("a"), "++").Print());
        Assert.Equal("(-a)++", new CppPostfix(new CppUnary("-", N("a")), "++").Print());
    }

    [Fact]
    public void Choice_GroupsItsConditionAndAChoiceInItsMiddle()
    {
        var pick = new CppCond(N("a"), N("b"), N("c"));
        Assert.Equal("a ? b : c", pick.Print());
        Assert.Equal("(a ? b : c) + d", Bin(pick, "+", N("d")).Print());
        Assert.Equal("(a ? b : c) ? d : e", new CppCond(pick, N("d"), N("e")).Print());
        Assert.Equal("d ? (a ? b : c) : e", new CppCond(N("d"), pick, N("e")).Print());
        Assert.Equal("d ? e : a ? b : c", new CppCond(N("d"), N("e"), pick).Print());
        Assert.Equal("a ?: b", new CppCond(N("a"), null, N("b")).Print());
        Assert.Equal("(a ? b : c) ?: d", new CppCond(pick, null, N("d")).Print());
        Assert.Equal("a ?: b ?: c", new CppCond(N("a"), null, new CppCond(N("b"), null, N("c"))).Print());
    }

    [Fact]
    public void WhatCompilersQuestion_IsGrouped()
    {
        var not = new CppUnary("!", N("a"));
        Assert.Equal("(!a) | b", Bin(not, "|", N("b")).Print());
        Assert.Equal("b & !a", Bin(N("b"), "&", not).Print());
        Assert.Equal("!a && b", Bin(not, "&&", N("b")).Print());
        Assert.Equal("(a & b) ? c : d", new CppCond(Bin(N("a"), "&", N("b")), N("c"), N("d")).Print());
        Assert.Equal("a == b ? c : d", new CppCond(Bin(N("a"), "==", N("b")), N("c"), N("d")).Print());
    }

    [Fact]
    public void Call_TakesItsArgumentsBare()
        => Assert.Equal("f(a = b, c ? d : e)", new CppCall(N("f"),
            [new CppText("a = b", CppPrec.Assignment), new CppCond(N("c"), N("d"), N("e"))]).Print());

    [Fact]
    public void Member_AndIndex_GroupWhatTheyReachThrough()
    {
        Assert.Equal("a.b->c", new CppMember(new CppMember(N("a"), ".", "b"), "->", "c").Print());
        Assert.Equal("(&a)->b", new CppMember(new CppUnary("&", N("a")), "->", "b").Print());
        Assert.Equal("((T*)a)->b", new CppMember(new CppCast("T*", N("a")), "->", "b").Print());
        Assert.Equal("(*a)[i + 1, j]", new CppIndex(new CppUnary("*", N("a")), [Bin(N("i"), "+", N("1")), N("j")]).Print());
        Assert.Equal("-a.b[i]", new CppUnary("-", new CppIndex(new CppMember(N("a"), ".", "b"), [N("i")])).Print());
    }

    [Fact]
    public void Call_GroupsItsCallee()
        => Assert.Equal("((F*)p)()", new CppCall(new CppCast("F*", N("p")), []).Print());

    [Fact]
    public void PlacementNew_IsAUnaryExpression()
    {
        var made = new CppNew(new CppUnary("&", N("s")), new CppCall(N("T"), [N("a")]));
        Assert.Equal("new (&s) T(a)", made.Print());
        Assert.Equal("(new (&s) T(a))->x", new CppMember(made, "->", "x").Print());
        Assert.Equal("(U*)new (&s) T(a)", new CppCast("U*", made).Print());
    }

    [Fact]
    public void Assignment_GroupsItsTargetAndStandsAloneInAChoice()
    {
        var store = new CppAssign(N("a"), "=", N("b"));
        Assert.Equal("a = b = c", new CppAssign(N("a"), "=", new CppAssign(N("b"), "=", N("c"))).Print());
        Assert.Equal("(c ? a : b) += d", new CppAssign(new CppCond(N("c"), N("a"), N("b")), "+=", N("d")).Print());
        Assert.Equal("*(T*)p = c ? a : b", new CppAssign(new CppUnary("*", new CppCast("T*", N("p"))), "=", new CppCond(N("c"), N("a"), N("b"))).Print());
        Assert.Equal("(a = b) + c", Bin(store, "+", N("c")).Print());
        Assert.Equal("a ? a : (a = b)", new CppCond(N("a"), N("a"), store).Print());
        Assert.Equal("a ?: (a = b)", new CppCond(N("a"), null, store).Print());
        Assert.Equal("f(a = b)", new CppCall(N("f"), [store]).Print());
    }

    [Fact]
    public void Text_IsWrappedByTheLevelItClaims()
    {
        Assert.Equal("(a = b) + c", Bin(new CppText("a = b", CppPrec.Assignment), "+", N("c")).Print());
        Assert.Equal("(a = b)", new CppText("a = b", CppPrec.Assignment).Under(CppPrec.Postfix));
        Assert.Equal("a", N("a").Under(CppPrec.Postfix));
    }

    [Fact]
    public void Braces_TakeNoCastAndNoParentheses()
    {
        Assert.Equal("{}", TacIr.Pinned("size_t", new CppBraces()).Print());
        Assert.Equal("(size_t)n", TacIr.Pinned("size_t", N("n")).Print());
        Assert.Equal("{}", new CppBraces().Under(CppPrec.Postfix));
    }
}
