using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

// The collector's interrupt fence (docs/gc.md): collections run with interrupts
// enabled, so no code reachable from a [Handler] may store a collected pointer
// or allocate a collected type. Reads stay legal - marking writes header bits
// only.
public class InterruptFenceTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions());

    private string Cpp(string members, string extraTypes = "")
        => string.Concat(_transpiler.Transpile($$"""
            using System.Threading.Tasks;
            using MinuteOS;
            using MinuteOS.Attributes;
            [Collected] public class Node { public Node? next; public int V = 0; }
            {{extraTypes}}
            [ByVal] public class W {
                [Handler(1)] public static void Reset() { for (;;) { } }
                static Node? head;
                static Node? spare;
                {{members}} }
            """, "W.cs").OutputFiles.Select(f => f.Content));

    private string Fails(string members, string extraTypes = "")
        => Assert.Throws<TranspileException>(() => Cpp(members, extraTypes)).Message;

    [Fact]
    public void Handler_RunsTheBaseConstructorAConstructorDoesNotName_OptionalParametersIncluded()
        => Assert.Contains("store to collected pointer `head`", Fails("[Handler(5)] public static void Irq() { Der d = new Der(); } public static void Link() { head = null; }",
            "[ByVal] public class Base { public Base(int x = 0) { W.Link(); } } [ByVal] public class Der : Base { public Der() { } }"));

    [Fact]
    public void Handler_RunsTheBaseConstructorCSharpPicks_WhereOneTakesNoParameters()
        => Assert.Contains("Der", Cpp("[Handler(5)] public static void Irq() { Der d = new Der(); } public static void Link() { head = null; }",
            "[ByVal] public class Base { public Base() { } public Base(int x = 0) { W.Link(); } } [ByVal] public class Der : Base { public Der() { } }"));

    [Fact]
    public void Handler_MayReadCollectedObjects_AndWriteTheirScalars()
    {
        // Walking a list, copying a pointer into a local, writing a non-pointer
        // field: none of it can hide an object from the marker.
        var cpp = Cpp("""
            static int seen;
            [Handler(15)] public static void Tick() {
                int s = 0;
                Node? c = head;
                while (c != null) { s += c.V; c.V = 0; c = c.next; }
                seen = s; }
            """);
        Assert.Contains("W::Tick", cpp);
    }

    [Theory]
    [InlineData("[Handler(15)] public static void Tick() { spare = head; }")]             // static slot
    [InlineData("[Handler(15)] public static void Tick() { head.next = spare; }")]        // collected field
    [InlineData("[Handler(15)] public static void Tick() { head = null; }")]              // even a clear
    [InlineData("[Handler(15)] public static void Tick() { spare ??= head; }")]           // compound form
    public void Handler_StoringACollectedPointer_FailsLoud(string member)
    {
        var msg = Fails(member);
        Assert.Contains("interrupt context", msg);
        Assert.Contains("[Handler] `W.Tick`", msg);
    }

    [Fact]
    public void Store_ReachedThroughCalls_NamesThePath()
    {
        var msg = Fails("""
            static void Push(Node? n) { Link(n); }
            static void Link(Node? n) { n.next = head; }
            [Handler(15)] public static void Tick() { Push(spare); }
            """);
        Assert.Contains("store to collected pointer `n.next`", msg);
        Assert.Contains("[Handler] `W.Tick` -> `W.Push` -> `W.Link`", msg);
    }

    [Fact]
    public void Store_ThroughARefParameter_IsAStore()
    {
        var msg = Fails("""
            static void Set(ref Node? slot) { slot = null; }
            [Handler(15)] public static void Tick() { Set(ref head); }
            """);
        Assert.Contains("store to collected pointer `slot`", msg);
    }

    [Fact]
    public void VirtualCall_FansOutToEveryOverride()
    {
        var msg = Fails("""
            static Sink sink = new Quiet();
            static Sink? target;
            [Handler(15)] public static void Tick() { target.Put(); }
            public static void Park(Node? n) { spare = n; }
            """, """
            [ByVal] public class Sink { public virtual void Put() { } }
            [ByVal] public class Quiet : Sink { public override void Put() { } }
            [ByVal] public class Loud : Sink { public override void Put() { W.Park(null); } }
            """);
        Assert.Contains("-> `Loud.Put` -> `W.Park`", msg);
    }

    [Theory]
    [InlineData("static System.Action? cb; [Handler(15)] public static void Tick() { cb(); }")]
    [InlineData("static unsafe delegate*<void> fp; [Handler(15)] public static unsafe void Tick() { fp(); }")]
    public void CallThatCannotBeFollowed_FailsLoud(string member)
    {
        Assert.Contains("cannot be followed", Fails(member));
    }

    [Fact]
    public void SpawningAnAllocatorFromAHandler_FailsLoud()
    {
        // KernelTask.Run binds the call synchronously, so the spawned method's
        // first segment would run - and allocate - in interrupt context.
        var msg = Fails("""
            public static W inst = new W();
            public async Task Work() { Node? n = new Node(); await Async.DelayTicks(1); n.V = 1; }
            [Handler(15)] public static unsafe void Tick() { W? w = Ptr.Cast<W>(System.Runtime.CompilerServices.Unsafe.AsPointer(ref inst)); KernelTask.Run(w, w.Work); }
            """);
        Assert.Contains("`new Node`", msg);
        Assert.Contains("reachable from interrupt context", msg);
    }

    [Fact]
    public void Reset_IsNotInterruptContext()
    {
        // Slot 1 is the program's own entry: everything is reachable from it.
        var src = """
            using MinuteOS.Attributes;
            [Collected] public class Node { public Node? next; }
            [ByVal] public class W {
                static Node? head; static Node? spare;
                static void Swap() { spare = head; }
                [Handler(1)] public static void Reset() { Swap(); for (;;) { } } }
            """;
        Assert.Contains("W::Swap", string.Concat(_transpiler.Transpile(src, "W.cs").OutputFiles.Select(f => f.Content)));
    }

    [Fact]
    public void ProgramWithoutCollectedTypes_IsNotFenced()
    {
        // The fence exists for the collector; an indirect call in a handler is
        // nobody's business otherwise.
        var src = """
            using MinuteOS.Attributes;
            [ByVal] public class W {
                static unsafe delegate*<void> fp;
                [Handler(1)] public static void Reset() { for (;;) { } }
                [Handler(15)] public static unsafe void Tick() { fp(); } }
            """;
        Assert.Contains("W::Tick", string.Concat(_transpiler.Transpile(src, "W.cs").OutputFiles.Select(f => f.Content)));
    }

    [Fact]
    public void UnsafeSurface_OnACollectedSlot_IsFence3()
    {
        // The address of a collected slot is a way to store through it that no
        // fence - this one included - would see.
        var msg = Fails("""
            static unsafe void F() { void* p = System.Runtime.CompilerServices.Unsafe.AsPointer(ref head); }
            """);
        Assert.Contains("fence 3", msg);
    }
}
