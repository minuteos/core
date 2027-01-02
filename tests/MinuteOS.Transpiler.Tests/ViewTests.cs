using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

/// <summary>docs/byref.md, views: a ref struct a call returns lives no longer than what the call was given.</summary>
public class ViewTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions { LineDirectives = false });

    private string Cpp(string members, string types = "")
        => string.Concat(_transpiler.Transpile(World + types + "public class W {\n" + Statics + members + "\n}", "W.cs").OutputFiles.Select(f => f.Content));

    private string Rejected(string members, string types = "")
        => Assert.Throws<TranspileException>(() => Cpp(members, types)).Message;

    private const string World = """
        using System;
        using System.Runtime.CompilerServices;
        public unsafe struct Bytes
        {
            public fixed byte at[8];
            public Span<byte> All() { return new Span<byte>(Unsafe.AsPointer(ref at[0]), 8); }
            public Span<byte> this[int k] => new Span<byte>(Unsafe.AsPointer(ref at[k]), 1);
            public bool Take(out Span<byte> s) { s = All(); return true; }
            public void Into(ref Cursor c) { c.Set(All()); }
        }
        public struct Pair { public Bytes first; public Bytes second; }
        [ByVal] public class Val
        {
            Bytes bytes;
            public int n;
            public unsafe Span<byte> All() { return new Span<byte>(Unsafe.AsPointer(ref bytes.at[0]), 8); }
            public static Val Fresh() { Val v = new Val(); return v; }
        }
        public class Buf
        {
            Bytes bytes;
            public int count;
            public unsafe Span<byte> All() { return new Span<byte>(Unsafe.AsPointer(ref bytes.at[0]), 8); }
            public Span<byte> Whole => All();
            public Bytes Copy => bytes;
            public bool Take(out Span<byte> s) { s = All(); return true; }
        }
        public class Outer { public readonly Buf inner = new Buf(); }
        public class Reader { Buf buf; public Reader(Buf b) { buf = b; } public Span<byte> All() => buf.All(); }
        public ref struct Cursor
        {
            Span<byte> at;
            public Cursor(Span<byte> s) { at = s; }
            public void Load(Buf b) { at = b.All(); }
            public void Set(Span<byte> s) { at = s; }
            int Keep(Span<byte> s) { at = s; return 0; }
            public int this[Span<byte> s] => Keep(s);
            public readonly byte First => at[0];
        }
        public ref struct Parser { int pos; public int Read(Buf b) { pos += 1; return b.All()[pos]; } }
        public interface ISet { void Set(Span<byte> s); }
        public static class X
        {
            public static Span<byte> Tail2(this Span<byte> s) => s.Slice(1);
            public static void Grab(this ref Cursor c, Span<byte> s) { c.Set(s); }
            public static void Swap(this ref Span<byte> d, Span<byte> s) { d = s; }
            public static unsafe Span<int> AsOne(this scoped ref int x) => new Span<int>(Unsafe.AsPointer(ref x), 1);
        }

        """;

    private const string Statics = """
        static int Sum(ReadOnlySpan<byte> s) { int t = 0; for (int i = 0; i < s.Length; i++) t += s[i]; return t; }
        static int Len(in Span<byte> s) => s.Length;
        static Span<byte> Tail(Span<byte> s) => s.Slice(1);
        static Span<byte> Of(Buf b) => b.All();
        static Span<byte> Rest(Buf b) { Span<byte> s = b.All(); s = s.Slice(1); return s; }
        static Span<byte> Through(scoped ref Bytes v) => v.All();
        static unsafe Span<int> One(ref int x) { return new Span<int>(Unsafe.AsPointer(ref x), 1); }
        static unsafe Span<byte> One(ref byte x) { return new Span<byte>(Unsafe.AsPointer(ref x), 1); }
        static Bytes Zeroed() { Bytes v = default; return v; }
        static Buf Make() { return new Buf(); }
        static void Take([Owned] Buf b) { }

        """;

    [Theory]
    [InlineData("Span<byte> s = b.All(); return s[0] + s.Length;")]
    [InlineData("return Sum(b.All());")]
    [InlineData("Span<byte> t = b.All().Slice(1); return Sum(t) + Len(in t);")]
    [InlineData("return Sum(Tail(b.All())) + Sum(b.All().Tail2());")]
    [InlineData("return Sum(Of(b)) + Sum(Rest(b));")]
    [InlineData("Span<byte> s = b.Whole; ReadOnlySpan<byte> r = s; return Sum(r);")]
    [InlineData("Reader r = new Reader(b); Span<byte> s = r.All(); return s[0];")]
    [InlineData("Cursor c = new Cursor(b.All()); return c.First;")]
    [InlineData("Span<byte> s = b.All(); s = default; return s.Length;")]
    [InlineData("int t = 0; foreach (byte x in b.All()) t += x; return t;")]
    [InlineData("Parser p = default; return p.Read(b);")]
    [InlineData("_ = b.All(); Bytes copy = b.Copy; return Sum(copy.All());")]
    [InlineData("int t = 0; foreach (ref byte x in b.All()) { Span<byte> one = One(ref x); t += one[0]; } return t;")]
    [InlineData("Span<int> n = One(ref b.count); ref byte first = ref b.All()[0]; return n[0] + first;")]
    public void AViewOfALocalObject_LivesInItsScope(string body)
        => Assert.Contains("Buf __own_b = Buf();", Cpp("static int M() { Buf b = new Buf(); " + body + " }"));

    [Theory]
    [InlineData("Span<byte>", "return b.All();", " is a view of `b`, which dies with this body, and is returned (docs/byref.md, views)")]
    [InlineData("Span<byte>", "Span<byte> s = b.All(); return s;", "`s` at")]
    [InlineData("Span<byte>", "return b.All().Slice(1);", "is a view of `b`, which dies with this body, and is returned")]
    [InlineData("Span<byte>", "return Tail(b.All());", "is returned")]
    [InlineData("Span<byte>", "return Of(b);", "is returned")]
    [InlineData("Span<byte>", "return b.Whole;", "is returned")]
    [InlineData("Span<byte>", "return b.All().Tail2();", "is returned")]
    [InlineData("Span<byte>", "Reader r = new Reader(b); return r.All();", "is a view of `r`")]
    [InlineData("Cursor", "return new Cursor(b.All());", "is returned")]
    [InlineData("Span<int>", "return One(ref b.count);", "is a view of `b`")]
    [InlineData("Span<byte>", "return One(ref b.All()[0]);", "is a view of `b`")]
    [InlineData("Span<byte>", "ref byte first = ref b.All()[0]; return One(ref first);", "is a view of `b`")]
    [InlineData("Span<byte>", "Span<byte> s; b.Take(out s); return s;", "may be kept by `s`, which may outlive it")]
    [InlineData("Span<byte>", "foreach (ref byte x in b.All()) return One(ref x); return default;", "is a view of `b`")]
    [InlineData("ref byte", "return ref b.All()[0];", "escapes via `b`")]
    [InlineData("int", "b.Take(out Span<byte> s); return s[0];", "may be kept by `Span<byte> s`")]
    public void AViewOfALocalObject_MayNotLeaveItsScope(string returns, string body, string said)
        => Assert.Contains(said, Rejected("static " + returns + " M() { Buf b = new Buf(); " + body + " }"));

    [Theory]
    [InlineData("Span<byte> outer = default; { Buf b = new Buf(); outer = b.All(); } return outer[0];", "is stored in `outer`, which may outlive it: only a new local may name it")]
    [InlineData("Cursor c = default; { Buf b = new Buf(); c.Set(b.All()); } return c.First;", "may be kept by `c`")]
    [InlineData("Cursor c = default; { Buf b = new Buf(); c.Load(b); } return c.First;", " dies with this body, and may be kept by `c`, which may outlive it (docs/byref.md, views)")]
    [InlineData("Cursor c = default; { Buf b = new Buf(); c.Grab(b.All()); } return c.First;", "may be kept by `c`")]
    [InlineData("Cursor c = default; { Buf b = new Buf(); int x = c[b.All()]; } return c.First;", "may be kept by `c`")]
    [InlineData("Cursor c = default; { Bytes v = default; v.Into(ref c); } return c.First;", "`v` at")]
    [InlineData("Span<byte> o = default; { Buf b = new Buf(); o.Swap(b.All()); } return o[0];", "may be kept by `o`")]
    [InlineData("Span<byte> o = stackalloc byte[4]; { Span<byte> inner = stackalloc byte[8]; o = inner.Slice(o[0]); } return o[0];", "is stored in `o`")]
    public void AVariableThatExists_TakesNoViewOfWhatDiesInTheBody(string body, string said)
        => Assert.Contains(said, Rejected("static int M() { " + body + " }"));

    [Theory]
    [InlineData("Span<byte> s = Of(new Buf()); return s[0];", " is a view of `new Buf()`, which is a temporary: name that in a local first (docs/byref.md, views)")]
    [InlineData("return Sum(new Buf().All());", "is a temporary")]
    [InlineData("int n = Sum(Tail(new Buf().All())); return n;", "is a temporary")]
    [InlineData("return new Buf().All().Slice(1)[0];", "is a temporary")]
    [InlineData("int t = 0; foreach (byte x in new Buf().All()) t += x; return t;", "is a temporary")]
    [InlineData("return Sum(new Bytes().All());", "is a temporary")]
    [InlineData("return Sum(Make().All());", "is a temporary")]
    [InlineData("return Sum(Zeroed().All());", "is a temporary")]
    [InlineData("return Sum(new Val().All());", "is a temporary")]
    [InlineData("return Sum(Val.Fresh().All());", "is a temporary")]
    [InlineData("return Sum(default(Bytes).All());", "is a temporary")]
    [InlineData("return Sum(((Bytes)Zeroed()).All());", "is a temporary")]
    [InlineData("Buf b = new Buf(); return Sum(b.Copy.All());", "is a view of `b.Copy`, which is a temporary")]
    [InlineData("return new Cursor(Of(new Buf())).First;", "is a temporary")]
    [InlineData("return new Reader(new Buf()).All()[0];", "is a temporary")]
    [InlineData("ref byte first = ref new Buf().All()[0]; return first;", "is a temporary")]
    public void AViewOfATemporary_IsRefused(string body, string said)
        => Assert.Contains(said, Rejected("static int M() { " + body + " }"));

    [Theory]
    [InlineData("static Span<byte> M() { Bytes v = default; return v.All(); }")]
    [InlineData("static Span<byte> M(Bytes v) { return v.All().Slice(1); }")]
    [InlineData("static Span<byte> M() { Pair v = default; return v.second.All(); }")]
    [InlineData("static Span<byte> M() { Bytes v = default; return v[1]; }")]
    [InlineData("static Span<byte> M() { Bytes v = default; return Through(ref v); }")]
    [InlineData("static Span<byte> M(bool f) { Bytes v = default; Bytes w = default; return (f ? ref v : ref w).All(); }")]
    [InlineData("static Span<byte> M() { Bytes v = default; Span<byte> s; v.Take(out s); return s; }")]
    [InlineData("static Span<byte> M() { Val v = Val.Fresh(); return v.All(); }")]
    [InlineData("static Span<byte> M(Val? kept) { Val v = kept!; return v.All(); }")]
    [InlineData("static Span<int> M() { Val v = Val.Fresh(); return One(ref v.n); }")]
    [InlineData("static ref byte M() { Bytes v = default; return ref v.All()[0]; }")]
    [InlineData("static ref byte M() { Bytes v = default; ref byte first = ref v.All()[0]; return ref first; }")]
    [InlineData("static Span<int> M() { int v = 0; return v.AsOne(); }")]
    [InlineData("static Span<int> M(int v) { return v.AsOne(); }")]
    public void AViewOfAByValueLocal_MayNotLeaveItsScope(string member)
        => Assert.Contains("`v`", Rejected(member));

    [Fact]
    public void AViewOfAByValueLocal_LivesInItsScope()
        => Cpp("static int M() { Bytes v = default; Span<byte> s = v.All(); return Sum(s) + Sum(v[1]); }");

    [Theory]
    [InlineData("static T M<T>(Func<Span<byte>, T> f) where T : allows ref struct { Buf b = new Buf(); return f(b.All()); }", "is a view this check does not follow")]
    [InlineData("static void M<T>(ref T c) where T : ISet, allows ref struct { Buf b = new Buf(); c.Set(b.All()); }", "may be kept by `c`")]
    public void ATypeParameterThatMayBeAView_IsOne(string member, string said)
        => Assert.Contains(said, Rejected(member));

    [Theory]
    [InlineData("static Span<byte> M(Buf b) { Span<byte> s = b.All(); s = Tail(s); return s.Tail2(); }")]
    [InlineData("static bool M(Buf b, out Span<byte> s) { return b.Take(out s); }")]
    [InlineData("static void M(Buf b, ref Cursor c) { c.Load(b); c.Set(b.All()); c.Grab(b.Whole); }")]
    [InlineData("static Span<byte> M(Outer o) { return o.inner.All(); }")]
    [InlineData("static Span<byte> M(ref Bytes v) { return v.All(); }")]
    [InlineData("static readonly Outer kept = new Outer(); static Span<byte> M() { Span<byte> s = kept.inner.All(); s = s.Slice(1); kept.inner.Take(out s); return s; }")]
    public void AViewOfWhatOutlivesTheBody_IsTheCallersToWatch(string member) => Cpp(member);

    [Theory]
    [InlineData("public ref struct K { Span<byte> at; void Set(Span<byte> s) { at = s; } public void Bad() { Buf b = new Buf(); Set(b.All()); } }",
        "", "may be kept by `this`")]
    [InlineData("public ref struct K { Span<byte> at; public K(Span<byte> s) { at = s; } public K(int n) : this(new Buf().All()) { } }",
        "", "is a temporary")]
    [InlineData("public ref struct K { Span<byte> at; public K(Span<byte> s) { at = s; } public static K operator +(K c, Span<byte> s) => new K(s); public readonly byte First => at[0]; }",
        "static K M(K c) { Buf b = new Buf(); K d = c + b.All(); return d; }", "`d` at")]
    [InlineData("public class Born { Bytes bytes; public Born(out Span<byte> s) { s = bytes.All(); } public Born(ref Cursor c) { c.Set(bytes.All()); } }",
        "static int M() { Span<byte> o = default; { Born b = new Born(out o); } return o[0]; }", "`new Born(out o)` at")]
    [InlineData("public class Born { Bytes bytes; public Born(ref Cursor c) { c.Set(bytes.All()); } }",
        "static int M() { Cursor c = default; { Born b = new Born(ref c); } return c.First; }", "dies with this body, and may be kept by `c`")]
    [InlineData("public class Born { public static Born Make(out Span<byte> s) { s = default; return new Born(); } }",
        "static int M() { Span<byte> o = default; { Born b = Born.Make(out o); } return o[0]; }", "`Born.Make(out o)` at")]
    [InlineData("public ref struct K { Span<byte> at; public K(Span<byte> s) { at = s; } public static K operator +(K c, Span<byte> s) => new K(s); public readonly byte First => at[0]; }",
        "static int M() { K c = default; { Buf b = new Buf(); c += b.All(); } return c.First; }", "is stored in `c`")]
    [InlineData("public class Shelf { Bytes b; public Bytes this[int i] => b; }",
        "static Span<byte> M(Shelf h) { return h[0].All(); }", "is a view of `h[0]`, which is a temporary")]
    [InlineData("public unsafe struct Wide { public fixed byte at[8]; public static unsafe implicit operator Span<byte>(scoped in Wide v) => new Span<byte>(Unsafe.AsPointer(ref Unsafe.AsRef(in v.at[0])), 8); }",
        "static Span<byte> M() { Wide w = default; return w; }", " dies with this body, and is returned")]
    [InlineData("public unsafe struct Seen { public fixed byte at[8]; public readonly Span<byte> All() { return new Span<byte>(Unsafe.AsPointer(ref Unsafe.AsRef(in at[0])), 8); } }", "static Span<byte> ThroughIn(scoped in Seen v) => v.All();", "is a view of `v`, which dies with this body, and is returned")]
    [InlineData("public struct One { public int x; }", "static ref readonly int Pick(in One v) => ref v.x;", "leads into `v`, which dies with this body, and is returned")]
    [InlineData("public static class Y { extension(Bytes v) { public Span<byte> Ext() => v.All(); } }", "", "is a view of `v`, which dies with this body")]
    [InlineData("public ref struct K { Span<byte> at; public K(Span<byte> s) { at = s; } public readonly byte First => at[0]; public static unsafe K operator +(K c, scoped in Bytes v) => new K(new Span<byte>(Unsafe.AsPointer(ref Unsafe.AsRef(in v.at[0])), 8)); }",
        "static int M() { K c = default; { Bytes v = default; c += v; } return c.First; }", "is stored in `c`")]
    [InlineData("", "static unsafe int M(delegate*<ref Cursor, Span<byte>, void> keep) { Cursor c = default; { Buf b = new Buf(); keep(ref c, b.All()); } return c.First; }", "may be kept by `c`")]
    public void AViewLeavesNoOtherWay(string types, string members, string said)
        => Assert.Contains(said, Rejected(members, types + "\n"));

    private const string Runner = "[ByVal] public class Bv { public int v; public async System.Threading.Tasks.Task<int> Go() { await System.Threading.Tasks.Task.Yield(); v += 1; return v; } "
        + "public static System.Threading.Tasks.Task<int> By(ref Bv b) { return b.Go(); } public static System.Threading.Tasks.Task<int> Word(ref uint w) { return System.Threading.Tasks.Task.FromResult(1); } "
        + "public static System.Threading.Tasks.Task<int> Over(Span<uint> s) { return Word(ref s[0]); } public static System.Threading.Tasks.Task<int> In(ref Span<byte> s) { return System.Threading.Tasks.Task.FromResult(1); } "
        + "public static System.Threading.Tasks.Task<int> Mk(out Bv b) { b = new Bv(); return b.Go(); } public static System.Threading.Tasks.Task<int> Copy(in int q) { return System.Threading.Tasks.Task.FromResult(q); } } "
        + "public class It { public int v; public async System.Threading.Tasks.Task<int> Grow(int by) { await System.Threading.Tasks.Task.Yield(); v += by; return v; } } "
        + "public struct Qw { public uint v; } [ByVal] public class Crate { public readonly It it = new It(); public It Get(int k) { return it; } } "
        + "[ByVal] public class Pair2 { public Bv one = new Bv(); }";

    [Theory]
    [InlineData("System.Threading.Tasks.Task<int> M() { var b = new Bv(); return b.Go(); }", "`b.Go()` at W.cs: (61,64)-(61,70) leads into `b`, which dies with this body, and is returned")]
    [InlineData("System.Threading.Tasks.Task<int> M(Bv b) { return b.Go(); }", "leads into `b`, which dies with this body, and is returned")]
    [InlineData("System.Threading.Tasks.Task<int> M() { var p = new Pair2(); return p.one.Go(); }", "leads into `p`, which dies with this body, and is returned")]
    [InlineData("System.Threading.Tasks.Task<int> M() { var b = new Bv(); return Bv.By(ref b); }", "`Bv.By(ref b)` at W.cs: (61,64)-(61,76) leads into `b`, which dies with this body, and is returned")]
    [InlineData("System.Threading.Tasks.Task<int> M() { var p = new Pair2(); return p.one!.Go(); }", "leads into `p`, which dies with this body, and is returned")]
    [InlineData("async System.Threading.Tasks.Task<int> M() { return await new Bv().Go(); }", "leads into `new Bv()`, which is a temporary: name that in a local first")]
    [InlineData("async System.Threading.Tasks.Task<int> M() { return await new It().Grow(3); }", "leads into `new It()`, which is a temporary: name that in a local first")]
    [InlineData("System.Threading.Tasks.Task<int> M() { Bv b; return Bv.Mk(out b); }", "leads into `b`, which dies with this body, and is returned")]
    [InlineData("async System.Threading.Tasks.Task<int> M() { Span<uint> t = stackalloc uint[2]; return await Bv.Word(ref t[1]); }",
        "leads into `stackalloc uint[2]`, which dies with this body, and is in no local the frame can keep across the await (docs/byref.md, views)")]
    [InlineData("async System.Threading.Tasks.Task<int> M() { Span<uint> s = stackalloc uint[2]; return await Bv.Over(s); }", "leads into `stackalloc uint[2]`, which dies with this body, and is in no local the frame")]
    [InlineData("System.Threading.Tasks.Task<int> M() { Bytes v = default; Span<byte> s = v.All(); return Bv.In(ref s); }", "leads into `v`, which dies with this body, and is returned")]
    public void AnActivation_DoesNotOutliveWhatItsCallWasGiven(string member, string said) => Assert.Contains(said, Rejected(member, Runner + "\n"));

    [Theory]
    [InlineData("Span<int> s = stackalloc int[2]; if (c) { await System.Threading.Tasks.Task.Yield(); return 1; } return s[1];", "leads to `stackalloc int[2]`, which ends with its part of the async method")]
    [InlineData("Span<int> s = stackalloc int[2]; var t = s.Slice(1); if (c) { await System.Threading.Tasks.Task.Yield(); return 1; } return t[0];", "leads to `stackalloc int[2]`")]
    [InlineData("Span<int> s = stackalloc int[2]; return Two(s, await System.Threading.Tasks.Task.FromResult(1)); } static int Two(Span<int> s, int k) { return s[0] + k;", "leads to `stackalloc int[2]`")]
    public void AViewOfAStackArray_IsNotKeptInTheFrame(string body, string said)
        => Assert.Contains(said, Rejected("async System.Threading.Tasks.Task<int> M(bool c) { " + body + " }"));

    [Fact]
    public void AnActivation_KeepsWhatItsCallWasGivenInTheFrame()
    {
        var cpp = Cpp("async System.Threading.Tasks.Task<int> M() { var b = new Bv(); return await b.Go(); } "
            + "async System.Threading.Tasks.Task<int> N() { var p = new Pair2(); return await (p.one!).Go(); } "
            + "async System.Threading.Tasks.Task<int> O() { var c = new Bv(); ref Bv r = ref c; return await Bv.By(ref r); } "
            + "async System.Threading.Tasks.Task<int> Q(bool f) { var x = new Bv(); var y = new Bv(); return await (f ? x : y).Go(); } "
            + "async System.Threading.Tasks.Task<int> R() { Bytes v = default; Span<byte> s = v.All(); return await Bv.In(ref s); } "
            + "async System.Threading.Tasks.Task<int> S() { Bv made; return await Bv.Mk(out made); } "
            + "async System.Threading.Tasks.Task<int> T() { Bytes first = default; Span<byte> s = first.All(); Bytes second = default; int k = await Bv.In(ref s); return k + second.All().Length; } "
            + "async System.Threading.Tasks.Task<int> U() { var crate = new Crate(); var q = crate.it; await System.Threading.Tasks.Task.Yield(); return q.v; }", Runner + "\n");
        Assert.Contains("_DrLink __dr; W* __self; Bv b;", cpp);
        Assert.Contains("f.b.Go(", cpp);
        Assert.Contains("_DrLink __dr; W* __self; Pair2 p;", cpp);
        Assert.Contains("_DrLink __dr; W* __self; Bv c;", cpp);
        Assert.Contains("Bv x; Bv y;", cpp);
        Assert.Contains("_DrLink __dr; W* __self; Bytes v;", cpp);
        Assert.Contains("_DrLink __dr; W* __self; Bv made;", cpp);
        Assert.Contains("Bytes first; Bytes second;", cpp);
        Assert.Contains("Crate crate;", cpp);
    }

    [Fact]
    public void APointerIntoALocal_IsNotHeldAheadOfAnAwait() => Assert.Contains(
        "`q` at W.cs: (61,141)-(61,142) leads into `x`, which this body holds by value, and is evaluated ahead of an await: await into a local first",
        Rejected("static int Peek(It t, int k) { return t.v + k; } async System.Threading.Tasks.Task<int> M() { var x = new Crate(); var q = x.it; return Peek(q, await Bv.Copy(1)); }", Runner + "\n"));

    [Fact]
    public void AResultThatLeadsIntoALocal_IsNotHeldAheadOfAnAwait() => Assert.Contains("leads into `x`, which this body holds by value, and is evaluated ahead of an await",
        Rejected("static int Peek(It t, int k) { return t.v + k; } "
            + "async System.Threading.Tasks.Task<int> M() { var x = new Crate(); return Peek(x.Get(await Bv.Copy(1)), await Bv.Copy(2)); }", Runner + "\n"));

    [Theory]
    [InlineData("static Bv kept = new Bv(); System.Threading.Tasks.Task<int> M() { return kept.Go(); }")]
    [InlineData("System.Threading.Tasks.Task<int> M(ref Bv b) { return b.Go(); }")]
    [InlineData("System.Threading.Tasks.Task<int> M(Bv? p) { return p.Go(); }")]
    [InlineData("System.Threading.Tasks.Task<int> M(ref readonly Bv b) { return b.Go(); }")]
    [InlineData("unsafe System.Threading.Tasks.Task<int> M(Qw* p) { return Bv.Word(ref p->v); }")]
    [InlineData("System.Threading.Tasks.Task<int> M(Span<uint> s) { return Bv.Over(s); }")]
    [InlineData("unsafe System.Threading.Tasks.Task<int> M(uint* p) { return Bv.Word(ref *p); }")]
    [InlineData("unsafe System.Threading.Tasks.Task<int> M(Qw* q) { return Bv.Word(ref (*q).v); }")]
    [InlineData("System.Threading.Tasks.Task<int> M(int k) { return Bv.Copy(k + 1); }")]
    public void AnActivation_OfWhatOutlivesTheBody_IsForwarded(string member) => Cpp(member, Runner + "\n");

    [Fact]
    public void AView_IsOneMoreNameOfAnOwner()
    {
        const string owner = "static int M() { Buf b = Make(); Span<byte> s = b.All(); ";
        Cpp(owner + "int first = s[0]; Take(b); return first; }");
        Assert.Contains("with no later use", Rejected(owner + "Take(b); return s[0]; }"));
    }
}
