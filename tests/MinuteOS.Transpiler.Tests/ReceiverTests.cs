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
            public int Next { get { v += 1; return v; } }
            public readonly int Peek() { return v; }
            /*PT*/
            public int Auto { get; set; }
        }
        public interface IStep { int Step(); }
        public struct Line { public Pt a; public readonly Pt b; public Line(int k) { a = default; b = default; b.Bump(); } }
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

    private static void Transpile(string member, string inPt = "")
        => new TranspilerDriver(new TranspilerOptions { LineDirectives = false }).Transpile(World.Replace("/*MEMBER*/", member).Replace("/*PT*/", inPt), "W.cs");

    [Theory]
    [InlineData("static int M() { return origin.Bump(); }", "`origin`")]
    [InlineData("int M() { return mine.Bump(); }", "`mine`")]
    [InlineData("W(int k) { free.Bump(); line.b.Bump(); }", "`line.b`")]
    [InlineData("static int M(W other) { return other.mine.Bump(); }", "`other.mine`")]
    [InlineData("static int M() { return line.a.Bump(); }", "`line.a`")]
    [InlineData("static int M(in Pt p) { return p.Bump(); }", "`p`")]
    [InlineData("static int M(in Pt p) { return p.Next; }", "`p`")]
    [InlineData("static int M() { ref readonly Pt r = ref pts[0]; return r.Bump(); }", "`r`")]
    [InlineData("static int M() { return Seen(0).Bump(); }", "`Seen(0)`")]
    [InlineData("static int M(Pt a, Pt b, bool c) { return (c ? a : b).Bump(); }", "`c ? a : b`")]
    [InlineData("static int M(Pt a, Pt b) { return (a = b).Bump(); }", "`a = b`")]
    [InlineData("static int M(Pt a) { return ((Pt)a).Bump(); }", "`(Pt)a`")]
    public void AChangingMember_OnWhatCSharpCopies_IsRefused(string member, string on)
    {
        var said = Assert.Throws<TranspileException>(() => Transpile(member)).Message;
        Assert.Contains("which may change what it is called on, and C# calls it on a copy of " + on, said);
    }

    [Fact]
    public void AReadonlyMember_MayNotCallAChangingOne() => Assert.Contains("calls `Bump`, which may change what it is called on",
        Assert.Throws<TranspileException>(() => Transpile("", "public readonly int Twice() { return Bump() * 2; }")).Message);

    [Theory]
    [InlineData("static int M(Pt a, ref Pt b) { return a.Bump() + b.Bump() + free.Bump() + pts[0].Bump() + At(1).Bump(); }")]
    [InlineData("static unsafe int M(Pt* p) { return p->Bump() + (*p).Bump() + p[1].Bump(); }")]
    [InlineData("static int M() { return Make().Bump() + new Pt().Bump() + ((Pt)Make()).Bump(); }")]
    [InlineData("static int M(in Pt p) { return origin.Peek() + p.Peek() + p.Auto + line.b.Peek() + origin.GetHashCode(); }")]
    [InlineData("static int M<T>() where T : struct, IStep { return new T().Step(); }")]
    [InlineData("static readonly int first = origin.Bump();")]
    [InlineData("W() { mine.Bump(); }")]
    [InlineData("static int M() { foreach (var p in pts) p.Bump(); return 0; }")]
    public void AChangingMember_OnAVariableOrAFreshValue_IsTaken(string member) => Transpile(member);
}
