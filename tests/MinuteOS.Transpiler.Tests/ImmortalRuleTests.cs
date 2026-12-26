using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

public class ImmortalRuleTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions { LineDirectives = false });

    private string Cpp(string members)
        => string.Concat(_transpiler.Transpile(World + "public class W {\n" + Statics + members + "\n}", "W.cs").OutputFiles.Select(f => f.Content));

    private string Rejected(string members)
        => Assert.Throws<TranspileException>(() => Cpp(members)).Message;

    private const string World = """
        public class Engine { public int rpm = 0; public Engine next; public void Start() { rpm = 1; } }
        public class Rig { public readonly Engine part = new Engine(); public Engine spare; public Rig() { } public Rig(Engine e) { spare = e; } }
        public class Lens { Engine seen; public Lens(Engine e) { seen = e; } public int Look() { return seen.rpm; } }
        public class Node { public static Node head; public int v; public void Link() { head = this; } public async System.Threading.Tasks.Task Spin() { await System.Threading.Tasks.Task.Yield(); v = 1; } }
        public interface IPut { void Put(Engine e); }
        public class Wrap { public Engine Kept { get; } public Wrap(Engine e) { Kept = e; } }
        public class Bag { Engine[] items; public Engine this[int i] { get => items[i]; set { items[i] = value; } } }
        public abstract class Sink { public abstract void Put(Engine e); }
        public class Keeper : Sink { static Engine last; public override void Put(Engine e) { last = e; } }
        public class Reader : Sink { int seen; public override void Put(Engine e) { seen = e.rpm; } }
        public static class Hw { [CppName("hw_take")] public static extern void Take(Engine e); [CppName("hw_slot")] public static extern Engine Slot { get; set; } }

        """;

    private const string Statics = """
        static readonly Engine main = new Engine();
        static readonly Rig rig = new Rig();
        static readonly Node node = new Node();
        static Engine cur; static Engine other; static Engine[] all;
        static Engine Auto { get; set; }
        static void Keep(Engine e) { cur = e; }
        static void Pass(Engine e) { Keep(e); }
        static void Read(Engine e) { e.Start(); }
        static void Set(ref Engine slot, Engine e) { slot = e; }
        static Engine Find() { return cur; }
        static object anything;
        static ref Engine Slot() { return ref cur; }
        static void Many(params Engine[] xs) { cur = xs[0]; }
        static async System.Threading.Tasks.Task Later(Engine e) { await System.Threading.Tasks.Task.Yield(); e.Start(); }

        """;

    [Theory]
    [InlineData("static void F() { cur = main; }")]
    [InlineData("static void F() { cur = other; cur = rig.spare; cur = main.next; }")]
    [InlineData("static void F() { cur = null; cur = default; }")]
    [InlineData("static void F(bool c) { cur = c ? main : other; cur = other ?? main; cur = (Engine)main!; }")]
    [InlineData("static void F() { all[0] = main; Auto = main; }")]
    [InlineData("static void F() { Engine g = main; g = other; cur = g; }")]
    [InlineData("static void F() { cur = Find(); Keep(Find()); }")]
    [InlineData("static Engine found = Find();")]
    [InlineData("static void F() { Engine best = cur; for (Engine n = cur; n != null; n = n.next) if (n.rpm > best.rpm) best = n; other = best; }")]
    [InlineData("static void F() { Keep(main); Pass(other); Set(ref cur, main); }")]
    [InlineData("static void F() { Hw.Take(main); }")]
    [InlineData("static void F() { node.Link(); }")]
    [InlineData("static void F(Sink s) { s.Put(main); }")]
    [InlineData("static void F() { Engine e = new Engine(); Read(e); }")]
    [InlineData("static int F() { Engine e = new Engine(); Lens holder = new Lens(e); return holder.Look(); }")]
    [InlineData("static int F(Engine mine) { Lens holder = new Lens(mine); return holder.Look(); }")]
    [InlineData("static void F(Engine mine) { Keep(mine); cur = mine; }")]
    [InlineData("static async System.Threading.Tasks.Task F() { Engine e = new Engine(); await Later(e); }")]
    public void WhatIsImmortal_OrOwedByTheCaller_MayBeKept(string members) => Cpp(members);

    [Theory]
    [InlineData("cur = e;", "")]
    [InlineData("all[0] = e;", "")]
    [InlineData("Auto = e;", "")]
    [InlineData("anything = e;", "")]
    [InlineData("all = new Engine[] { e };", "")]
    [InlineData("Slot() = e;", "")]
    [InlineData("Keep(e);", ", which `W` keeps in `cur` at W.cs: (")]
    [InlineData("Pass(e);", "")]
    [InlineData("Set(ref cur, e);", ", which `W` keeps in `slot` at W.cs: (")]
    [InlineData("Many(main, e);", "")]
    [InlineData("Hw.Take(e);", "")]
    [InlineData("Hw.Slot = e;", "")]
    [InlineData("sink.Put(e);", "")]
    [InlineData("put.Put(e);", "")]
    [InlineData("Reader r = new Reader(); r.Put(e);", "")]
    [InlineData("Rig keeper = new Rig(e);", ", which `Rig` keeps in `spare` at W.cs: (")]
    [InlineData("Wrap w = new Wrap(e); cur = w.Kept;", "")]
    [InlineData("bag[0] = e;", "")]
    [InlineData("Rig r = new Rig(); r.spare = e;", "")]
    public void LocalObject_MayNotBeKept_HoweverItIsStored(string statements, string names)
    {
        var message = Rejected("static void F(Sink sink, IPut put, Bag bag) { Engine e = new Engine(); " + statements + " }");
        Assert.Contains("heap `new Engine` at W.cs: (", message);
        Assert.Contains("escapes via `e`", message);
        Assert.Contains(names, message);
    }

    [Theory]
    [InlineData("static void F() { Node n = new Node(); n.Link(); }", "escapes via `n`")]
    [InlineData("static System.Threading.Tasks.Task F() { Node n = new Node(); return n.Spin(); }", "escapes via `n`")]
    [InlineData("static void F() { Rig r = new Rig(); cur = r.part; }", "inline member `part` escapes via its use")]
    public void LocalObject_MayNotKeepItself_NorHandOutItsParts(string members, string said)
        => Assert.Contains(said, Rejected(members));

    [Fact]
    public void LocalObject_MayNotRideATaskItsMethodForwards()
    {
        var message = Rejected("static System.Threading.Tasks.Task F() { Engine e = new Engine(); return Later(e); }");
        Assert.Contains("heap `new Engine` at W.cs: (", message);
        Assert.Contains("escapes via `e`", message);
    }

    [Fact]
    public void ByValPointer_StaysTheProgramsOwnBusiness()
        => _transpiler.Transpile("""
            [ByVal] public class Raw { public Raw? next; }
            public class W { static Raw? head; static Raw?[] all; static void Push(Raw? r) { r.next = head; head = r; all[0] = r; } }
            """, "W.cs");

    [Fact]
    public void Collected_IsKeptAliveByTheCollector()
        => _transpiler.Transpile("""
            using System.Threading.Tasks;
            [Collected] public class Leaf { public Leaf? next; }
            public class W { static Leaf? head; static async Task Push() { Leaf? l = new Leaf(); l.next = head; head = l; await Task.Yield(); } }
            """, "W.cs");
}
