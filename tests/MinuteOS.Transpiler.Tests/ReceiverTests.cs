using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

/// <summary>docs/dialect.md, Core contracts: a struct's member that may change it is called only on what C# and C++ take for the same thing.</summary>
public class ReceiverTests
{
    private const string World = """
        using MinuteOS.Attributes;
        public struct Pt
        {
            public int v;
            public int Bump() { v += 1; return v; }
            public readonly int Peek() { return v; }
            /*PT*/
            public int Auto { get; set; }
        }
        public interface IStep { int Step(); }
        public static class Ext { extension(Pt p) { public int Ev() { return p.Bump(); } } public static int Twice(this ref Pt p) { return p.Bump() * 2; } }
        public struct Line { public Pt a; public readonly Pt b; public Line(int k) { a = default; b = default; b.Bump(); } }
        /*TYPE*/
        [ByVal] public class W
        {
            static readonly Pt origin;
            static Pt free;
            static readonly Line line;
            static Pt[] pts;
            readonly Pt mine;
            static Pt Make() { return default; }
            static ref Pt At(int i) { return ref pts[i]; }
            static ref readonly Pt Seen(int i) { return ref pts[i]; }
            /*MEMBER*/
        }
        """;

    private static void Transpile(string member, string inPt = "", string type = "") => new TranspilerDriver(new TranspilerOptions { LineDirectives = false })
        .Transpile(World.Replace("/*MEMBER*/", member).Replace("/*PT*/", inPt).Replace("/*TYPE*/", type), "W.cs");

    [Theory]
    [InlineData("static int M() { return origin.Bump(); }", "`origin`")]
    [InlineData("int M() { return mine.Bump(); }", "`mine`")]
    [InlineData("W(int k) { free.Bump(); line.b.Bump(); }", "`line.b`")]
    [InlineData("static int M(W other) { return other.mine.Bump(); }", "`other.mine`")]
    [InlineData("static int M() { return line.a.Bump(); }", "`line.a`")]
    [InlineData("static int M(in Pt p) { return p.Bump(); }", "`p`")]
    [InlineData("static int M(System.ReadOnlySpan<Pt> s) { return s[0].Bump(); }", "`s[0]`")]
    [InlineData("W(int k) { origin.Bump(); }", "`origin`")]
    [InlineData("W(W other) { other.mine.Bump(); }", "`other.mine`")]
    [InlineData("static int M(ref readonly Pt p) { return p.Bump(); }", "`p`")]
    [InlineData("static int M(ref readonly Line l) { return l.a.Bump(); }", "`l.a`")]
    [InlineData("static int M<T>(in T t) where T : IStep { return t.Step(); }", "`t`")]
    [InlineData("static int M() { ref readonly Pt r = ref pts[0]; return r.Bump(); }", "`r`")]
    [InlineData("static int M() { return Seen(0).Bump(); }", "`Seen(0)`")]
    [InlineData("static int M(Pt a, Pt b, bool c) { return (c ? a : b).Bump(); }", "`c ? a : b`")]
    [InlineData("static int M(Pt a, Pt b) { return (a = b).Bump(); }", "`a = b`")]
    [InlineData("static int M(Pt a) { return ((Pt)a).Bump(); }", "`(Pt)a`")]
    public void AChangingMember_OnWhatCSharpCopies_IsRefused(string member, string on)
    {
        var said = Assert.Throws<TranspileException>(() => Transpile(member)).Message;
        Assert.Contains("which may change what it is called on, and C# may call it on a copy of " + on, said);
    }

    [Fact]
    public void AReadonlyMember_MayNotCallAChangingOne() => Assert.Contains("calls `Bump`, which may change what it is called on, and C# may call it on a copy of `this`",
        Assert.Throws<TranspileException>(() => Transpile("", "public readonly int Twice() { return Bump() * 2; }")).Message);

    [Theory]
    [InlineData("static int M(out Pt o, System.Span<Pt> s) { o = default; return o.Bump() + s[0].Bump() + At(1).Bump(); }")]
    [InlineData("static int M() { return Make().Bump() + new Pt().Bump() + ((Pt)Make()).Bump(); }")]
    [InlineData("static int M(in Pt p) { return origin.Peek() + p.Peek() + p.Auto + line.b.Peek(); }")]
    [InlineData("static int M(in Pt p, Pt a, bool c) { return origin.Ev() + p.Ev() + (c ? a : p).Ev() + a.Twice(); }")]
    [InlineData("int Q { init { mine.Bump(); } }")]
    [InlineData("static int M<T>() where T : struct, IStep { return new T().Step(); }")]
    [InlineData("static readonly int first = origin.Bump();")]
    [InlineData("W() { mine.Bump(); }")]
    public void AChangingMember_OnAVariableOrAFreshValue_IsTaken(string member) => Transpile(member);

    [Fact]
    public void AReadonlyField_IsItsOwnTypesToConstruct() => Assert.Contains("C# may call it on a copy of `kept`",
        Assert.Throws<TranspileException>(() => Transpile("", type: "public class Near { protected readonly Pt kept; } public class Far : Near { public Far() { kept.Bump(); } }")).Message);

    private const string Rect = "public struct Rect { public int w, h; public int Area => w * h; public int this[int i] => i == 0 ? w : h; public int this[uint i] => h; "
        + "[Const] public int Sum() { return w + h; } /*RECT*/ }";

    [Fact]
    public void AConstFunction_ChangesNothing() => Transpile("static int M(in Rect r) { return r.Area + r[0] + r[0u] + r.Sum(); }", type: Rect);

    [Theory]
    [InlineData("public int Step => (w > 0 ? ref w : ref h) += 1;", "r.Step")]
    [InlineData("[System.Diagnostics.CodeAnalysis.UnscopedRef] public ref int W => ref w;", "r.Area")]
    public void AConstFunction_ChangesWhatAGetterHandsOutByRef(string inRect, string read) => Assert.Contains("C# may call it on a copy of `r`",
        Assert.Throws<TranspileException>(() => Transpile($"static int M(in Rect r) {{ return {read}; }}", type: Rect.Replace("/*RECT*/", inRect))).Message);

    [Fact]
    public void AConstFunction_ChangesWhatAStructItHoldsHandsOut() => Assert.Contains("C# may call it on a copy of `o`", Assert.Throws<TranspileException>(() => Transpile(
        "static int M(in Outer o) { return o.Read; }",
        type: Rect.Replace("/*RECT*/", "public int Step => (w > 0 ? ref w : ref h) += 1;") + " public struct Outer { public Rect inner; public int Read => inner.Step; }")).Message);

    [Fact]
    public void AnExtensionBlock_IsNotGivenAReference() => Assert.Contains("an extension block is given a copy: write them as `this ref` extension methods",
        Assert.Throws<TranspileException>(() => Transpile("", type: "public static class More { extension(ref Pt p) { public int Ez() { return p.Bump(); } } }")).Message);

    [Fact]
    public void ANativeExtensionBlock_IsWhatItsCppSays()
        => Transpile("", type: "[CppName(\"NatE\"), Include(\"natives.h\")] public static class NatE { extension(ref Pt p) { public extern int Zap(); } }");
}
