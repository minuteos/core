using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

// Stored borrows (docs/byref.md, mechanism B).
public class StoredBorrowTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions
    {
        AsyncRuntimeInclude = "minuteos/async.h",
        AsyncAbiInclude = "minuteos/abi.h",
    });

    private string Cpp(string src)
        => string.Concat(_transpiler.Transpile("using System.Threading.Tasks;\nusing MinuteOS;\nusing MinuteOS.Attributes;\n" + src, "W.cs")
            .OutputFiles.Select(f => f.Content));

    private string Rejected(string src)
        => Assert.Throws<TranspileException>(() => Cpp(src)).Message;

    private const string Bus = "[ByVal] public class Bus { public int n = 0; public void Send(int v) { n += v; } }\n";

    private const string Driver = Bus
        + "[ByVal] public class Driver { Bus? bus; public Driver(Bus? b) { bus = b; } public void Tx() { bus.Send(1); } }\n";

    private const string Hold = "[ByVal] public class W { static int F() { Bus? b = new Bus(); Driver? d = new Driver(b); d.Tx(); return b.n; } }";

    [Fact]
    public void Holder_KeepsALocalForItsOwnScope()
    {
        var cpp = Cpp(Driver + Hold);
        Assert.Contains("Bus __own_b = Bus();", cpp);
        Assert.Contains("Driver __own_d = Driver(b);", cpp);
    }

    [Theory]
    [InlineData("Bus? bus; public Driver(Bus? b) { this.bus = b; } public void Tx() { bus.Send(1); }")]
    [InlineData("Bus? bus; int seen; public Driver(Bus? b) { seen = b.n; bus = b; } public void Tx() { this.bus.Send(seen); }")]
    [InlineData("Bus? bus; public Driver(Bus? b) { bus = b; } public void Tx() { Bus? g = bus; if (g != null) g.Send(1); }")]
    [InlineData("Bus? bus; public Driver(Bus? b) { bus = b; } public void Tx() { Peek(bus); } static int Peek(Bus? x) { return x.n; }")]
    [InlineData("int seen; public Driver(Bus? b) { seen = b.n; } public void Tx() { }")]
    [InlineData("readonly Bus? bus; public Driver(Bus? b) { bus = b; } public void Tx() { bus.Send(1); }")]
    // a holder its own type builds: the question about `bus` comes back to itself
    [InlineData("Bus? bus; public Driver(Bus? b) { bus = b; } public void Tx() { Bus? g = bus; Driver? inner = new Driver(g); inner.Tx(); }")]
    public void Holder_IsAccepted_WhenItsTypeOnlyBorrowsWhatItKeeps(string members)
        => Assert.Contains("Driver __own_d = Driver(b);", Cpp(Bus + "[ByVal] public class Driver { " + members + " }\n" + Hold));

    [Theory]
    [InlineData("public Bus? bus; public Driver(Bus? b) { bus = b; } public void Tx() { }", "keeps in `bus`")]
    [InlineData("protected Bus? bus; public Driver(Bus? b) { bus = b; } public void Tx() { }", "keeps in `bus`")]
    [InlineData("Bus? bus; public Driver(Bus? b) { bus = b; } public void Tx() { } public Bus? Kept => bus;", "keeps in `bus`")]
    [InlineData("Bus? bus; public Driver(Bus? b) { bus = b; } public void Tx() { } public Bus? Kept() { return this.bus; }", "keeps in `bus`")]
    [InlineData("Bus? bus; static Bus? last; public Driver(Bus? b) { bus = b; } public void Tx() { last = bus; }", "keeps in `bus`")]
    [InlineData("Bus? bus; public Driver(Bus? b) { bus = b; } public void Tx() { System.Func<int> f = () => bus.n; }", "keeps in `bus`")]
    [InlineData("Bus? bus; public Driver(Bus? b) { bus = b; } public void Tx() { Keep(bus); } static Bus? last; static void Keep(Bus? x) { last = x; }", "keeps in `bus`")]
    [InlineData("static Bus? last; public Driver(Bus? b) { last = b; } public void Tx() { }", "keeps in `last`")]
    [InlineData("Bus? bus; Driver? peer; public Driver(Bus? b) { peer.bus = b; } public void Tx() { }", "keeps in `peer.bus`")]
    [InlineData("Bus? bus; public Driver(Bus? b) { Bus? g = b; bus = g; } public void Tx() { }", "escapes via `b`")]
    [InlineData("Bus? bus; static Bus? last; public Driver(Bus? b) { last = bus = b; } public void Tx() { }", "escapes via `b`")]
    [InlineData("Bus? bus; public Driver(Bus? b) { bus = b; System.Func<int> f = () => b.n; } public void Tx() { }", "keeps in `bus`")]
    [InlineData("Bus? bus; public Driver(Bus? b) { bus = b; ref Bus? r = ref b; Hub.last = r; } public void Tx() { }", "keeps in `bus`")]
    [InlineData("Bus? bus; public Driver(Bus? b) { bus = b; } public void Tx() { } public ref int N() { return ref bus.n; }", "keeps in `bus`")]
    [InlineData("Bus bus; public Driver(Bus? b) { bus = b; } public void Tx() { }", "keeps in `bus`")]
    [InlineData("[Owned] Bus? bus; public Driver(Bus? b) { bus = b; } public void Tx() { }", "[Owned] field `bus` is assigned `b`")]
    [InlineData("readonly Bus? bus = new Bus(); public Driver(Bus? b) { bus = b; } public void Tx() { }", "`bus`")]
    public void Holder_IsRefused_WhenWhatItKeepsCouldLeave(string members, string said)
    {
        var message = Rejected(Bus + "public static class Hub { public static Bus? last; }\n[ByVal] public class Driver { " + members + " }\n" + Hold);
        Assert.Contains(said, message);
    }

    [Theory]
    [InlineData("Bus? b = new Bus(); Driver? d = new Driver(b); return d;", "static Driver? F()", "escapes via `b`")]
    [InlineData("Bus? b = new Bus(); Driver? d = new Driver(b); kept = d; return 1;", "static Driver? kept; static int F()", "escapes via `b`")]
    [InlineData("Bus? b = new Bus(); return Use(new Driver(b));", "static int Use(Driver? d) { return 1; } static int F()", "escapes via `b`")]
    [InlineData("Bus? b = new Bus(); Driver d = new Driver(b); return b.n;", "static int F()", "escapes via `b`")]
    [InlineData("Bus? b = new Bus(); var d = new Driver(b); return b.n;", "static int F()", "escapes via `b`")]
    [InlineData("Bus? b = new Bus(); Driver? d = new Driver(null); d = new Driver(b); return b.n;", "static int F()", "escapes via `b`")]
    [InlineData("Bus? b = new Bus(); Driver? d = new Driver(null); d.Attach(b); return b.n;", "static int F()", "keeps in `bus`")]
    [InlineData("Bus? b = new Bus(); for (Driver? d = new Driver(b); b.n < 1; ) d.Tx(); return b.n;", "static int F()", "")]
    public void Holder_IsRefused_OutsideADeclarationThatDoesNotEscape(string body, string signature, string said)
    {
        var message = Rejected(Bus + """
            [ByVal] public class Driver { Bus? bus; public Driver(Bus? b) { bus = b; } public void Attach(Bus? b) { bus = b; } public void Tx() { bus.Send(1); } }
            [ByVal] public class W {
            """ + signature + " { " + body + " } }");
        Assert.Contains(said, message);
    }

    [Theory]
    [InlineData("[ByVal] public class Driver : Base { Bus? bus; public Driver(Bus? b) : base(b) { bus = b; } public void Tx() { } }")]
    [InlineData("[ByVal] public class Driver { Bus? bus; public Driver(Bus? b) : this(b, 1) { } Driver(Bus? b, int x) { bus = b; } public void Tx() { } }")]
    public void Holder_IsRefused_WhenTheArgumentGoesToAnotherConstructor(string driver)
        => Assert.Contains("escapes via `b`", Rejected(Bus
            + "[ByVal] public class Base { public static Bus? last; public Base(Bus? b) { last = b; } }\n" + driver + "\n" + Hold));

    [Fact]
    public void Holder_IsRefused_WhenItIsAStruct()
        => Assert.Contains("escapes via `b`", Rejected(Bus + """
            public struct Driver { Bus? bus; public Driver(Bus? b) { bus = b; } public void Tx() { bus.Send(1); } }
            [ByVal] public class W { static int F() { Bus? b = new Bus(); Driver? d = new Driver(b); return b.n; } }
            """));

    [Theory]
    [InlineData("public static void Leak(Driver<int>? o) { Hub.last = o.bus; }")]
    [InlineData("public static Bus? Of(Driver<int>? o) { return o.bus; }")]
    [InlineData("public static void Leak<U>(Driver<U>? o) { Hub.last = o.bus; }")]
    [InlineData("public static void Leak(Driver<T>? o) { Hub.last = o.bus; }")]
    public void Holder_IsRefused_WhenAGenericTypeReadsItsFieldThroughAnotherConstruction(string leak)
        => Assert.Contains("keeps in `bus`", Rejected(Bus + """
            public static class Hub { public static Bus? last; }
            [ByVal] public class Driver<T> { Bus? bus; public Driver(Bus? b) { bus = b; }
            """ + leak + """
            }
            [ByVal] public class W { static int F() { Bus? b = new Bus(); Driver<int>? d = new Driver<int>(b); return b.n; } }
            """));

    [Fact]
    public void Holder_IsRefused_WhenItsTypeIsNative()
        => Assert.Contains("escapes via `b`", Rejected(Bus + """
            [CppName("Drv")] public class Driver { Bus? bus; public Driver(Bus? b) { bus = b; } }
            [ByVal] public class W { static int F() { Bus? b = new Bus(); Driver? d = new Driver(b); return b.n; } }
            """));

    [Theory]
    [InlineData("Bus? b = new Bus(); Driver? d = new Driver(b); d.Tx(); Bus? c = new Bus(); return Use(new Driver(c));")]
    [InlineData("Bus? c = new Bus(); if (c.n > 0) return Use(new Driver(c)); Bus? b = new Bus(); Driver? d = new Driver(b); d.Tx(); return 1;")]
    public void Holder_DoesNotExcuseTheSameConstructorElsewhere(string body)
        => Assert.Contains("escapes via `c`", Rejected(Driver + """
            [ByVal] public class W { static int Use(Driver? d) { return 1; } static int F() {
            """ + body + " } }"));

    [Fact]
    public void Holder_OfAHolder_IsAccepted()
    {
        var cpp = Cpp(Driver + """
            [ByVal] public class Fleet { Driver? lead; public Fleet(Driver? d) { lead = d; } public void Go() { lead.Tx(); } }
            [ByVal] public class W { static int F() { Bus? b = new Bus(); Driver? d = new Driver(b); Fleet? f = new Fleet(d); f.Go(); return b.n; } }
            """);
        Assert.Contains("Fleet __own_f = Fleet(d);", cpp);
    }

    [Fact]
    public void Holder_AcrossAnAwait_FramesWhatItKeeps()
    {
        var cpp = Cpp(Driver + """
            [ByVal] public class W { static async Task<int> F() { Bus? b = new Bus(); Driver? d = new Driver(b); await Async.DelayTicks(1); d.Tx(); return 1; } }
            """);
        Assert.Contains("Bus __own_b;", cpp);
        Assert.Contains("Driver __own_d;", cpp);
    }

    [Fact]
    public void Holder_OfAnOwnedObject_IsAccepted()
    {
        var cpp = Cpp(Driver + """
            public static class Buses { public static Bus? Make() { return new Bus(); } }
            [ByVal] public class W { static int F() { Bus? b = Buses.Make(); Driver? d = new Driver(b); d.Tx(); return b.n; } }
            """);
        Assert.Contains("Driver __own_d = Driver(b);", cpp);
    }

    [Fact]
    public void Holder_ForbidsRebuildingWhatItKeepsInALoop()
        => Assert.Contains("loop", Rejected(Driver + """
            [ByVal] public class W { static int F() { Bus? b = new Bus(); Driver? d = new Driver(b); for (int i = 0; i < 2; i++) { b = new Bus(); } d.Tx(); return b.n; } }
            """));

    [Fact]
    public void Immortal_MayBeKeptByAnything()
    {
        var cpp = Cpp(Bus + """
            [ByVal] public class Keeper { public Bus? bus; public static Bus? last; public Keeper(Bus? b) { bus = b; } public static void Keep(Bus? b) { last = b; } }
            [ByVal] public class W
            {
                static readonly Bus? shared = new Bus();
                static readonly Keeper? keeper = new Keeper(shared);
                static int F() { Keeper.Keep(shared); Keeper? k = new Keeper(shared); return k.bus.n + keeper.bus.n; }
            }
            """);
        Assert.Contains("Keeper __own_k = Keeper(", cpp);
    }
}
