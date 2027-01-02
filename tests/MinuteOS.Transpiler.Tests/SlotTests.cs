using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

public class SlotTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions { LineDirectives = false });

    private string Cpp(string members, string ring = "", string types = "")
        => string.Concat(_transpiler.Transpile(World.Replace("/*ring*/", ring) + types + "public class W {\n" + Statics + members + "\n}", "W.cs")
            .OutputFiles.Select(f => f.Content));

    private string Rejected(string members, string ring = "", string types = "")
        => Assert.Throws<TranspileException>(() => Cpp(members, ring, types)).Message;

    private const string World = """
        using System;
        using System.Runtime.CompilerServices;
        using System.Threading.Tasks;
        using MinuteOS;
        using MinuteOS.Attributes;
        public unsafe struct Bytes { public fixed byte at[8]; }
        public struct Stat { public uint hits; public void Bump(uint by) { hits += by; } }
        public class Seg
        {
            public uint n;
            public Bytes bytes;
            public Stat stat;
            public Seg(uint n) { this.n = n; }
            public unsafe Span<byte> All() { return new Span<byte>(Unsafe.AsPointer(ref bytes.at[0]), 8); }
            public void Reset() { n = 0; }
        }
        public ref struct Cursor
        {
            Span<byte> at;
            public void Load(Ring r) { at = r.View(); }
            public void Via(Ring r) { Set(r.View()); }
            public void Pull(Ring r) { r.Out(out at); }
            public Ring Src { set { at = value.View(); } }
            public void Set(Span<byte> s) { at = s; }
            public byte First => at[0];
        }
        public static class Extensions { public static async Task Later(this Seg s) { await Task.Yield(); s.n = 1; } public static uint Twice(this Seg s) { return s.n * 2; } }
        public class Box { [Owned] Seg seg; public Box(uint n) { seg = new Seg(n); } public uint Read() { return seg.n; } }
        public class Holder { Seg? kept; public void Set(Seg? s) { kept = s; } public uint Get() { return kept.n; } }
        [Collected] public class GcNode { public uint v; public GcNode(uint v) { this.v = v; } }
        public abstract class Maker { [Owned] public abstract Seg? Make(); }
        public class Taker : Maker { [Owned] Seg? held; [Owned] public override Seg? Make() { return Own.Take(ref held); } }
        public ref struct Open { public Span<byte> at; }
        public ref struct Deep { Open inner; public void Load(Ring r) { inner.at = r.View(); } public byte First => inner.at[0]; }
        public interface IPeek { void Peek(out Span<byte> v); void Pull(); }
        public partial class Half { [Owned] Seg? s; partial void Hook(); public Span<byte> V() { return s.All(); } public byte F() { Span<byte> v = V(); Hook(); return 0; } }
        public partial class Half { partial void Hook() { s = null; } }
        public abstract class Source { public abstract Span<byte> Get(); public abstract void Step(); }
        public class SlotSource : Source
        {
            [Owned] Seg? held;
            public SlotSource() { held = null; }
            public override Span<byte> Get() { return held.All(); }
            public override void Step() { held = null; }
        }
        public interface IFeed { Span<byte> Peek(); void Pull(); }
        public class Feed : IFeed
        {
            [Owned] Seg? held;
            public Feed() { held = null; }
            public Span<byte> Peek() { return held.All(); }
            public void Pull() { held = new Seg(1); }
        }
        public class Ring
        {
            [Owned] Seg? cur;
            [Owned] Seg keep;
            public uint count;
            public Ring() { keep = new Seg(0); }
            public void Fill(uint n) { cur = new Seg(n); }
            public void Clear() { cur = null; }
            [Owned] public Seg? Take() { return Own.Take(ref cur); }
            public Seg? Cur() { return cur; }
            public Seg? Head => cur;
            public Seg Keep() { return keep; }
            public Span<byte> View() { return cur.All(); }
            public uint Count() { return cur == null ? 0 : cur.n; }
            public void Touch() { count += 1; }
            [Owned] public static Seg Make(uint n) { return new Seg(n); }
            public bool Out(out Span<byte> v) { v = cur.All(); return true; }
            public uint Level { get { return count; } set { cur = null; } }
            /*ring*/
        }

        """;

    private const string Statics = """
        static readonly Ring ring = new Ring();
        static uint Eat() { ring.Clear(); return 1; }
        public static uint Eaten() { return Eat(); }
        static void Drop(Seg? s) { ring.Clear(); }
        static void Look(Seg? s) { }
        static void Bump(uint n) { ring.Clear(); }
        static uint Sink([Owned] Seg s) { return s.n; }
        static async Task Work(Seg? s) { await Task.Yield(); s.n = 1; }
        static Seg? stashed;
        static void Stash(Seg? s) { stashed = s; }
        static void Poke(ref uint n) { ring.Clear(); n = 1; }
        static uint Peer(in uint n) { ring.Clear(); return n; }
        static object? any;
        static void Late(out uint n) { ring.Clear(); n = 1; }
        static async Task<uint> Num() { await Task.Yield(); return 1; }
        public static Span<byte> Wide() { return ring.View(); }
        public static Seg? Peek() { return ring.Cur(); }
        static uint Two(uint a, uint b) { return a + b; }

        """;

    [Fact]
    public void A_slot_is_filled_emptied_taken_and_torn_down()
    {
        var cpp = Cpp("static uint M() { Seg? s = ring.Take(); return s == null ? 0u : s.n; }",
            ring: "public uint Drain() { Seg? s = Own.Take(ref cur); return s == null ? 0u : s.n; } public void Refill() { cur = Make(7); }");
        Assert.Contains("    Seg* cur = NULL;\n", cpp);
        Assert.Contains("::_own_put(cur, new (::MemPoolGet<Seg>()->Alloc()) Seg(n));", cpp);
        Assert.Contains("::_own_drop(cur);", cpp);
        Assert.Contains("::_own_put(cur, Make(7));", cpp);
        Assert.Contains("Seg* Take() { return ::_own_take(cur); }", cpp);
        Assert.Contains("    Seg* s = ::_own_take(cur);", cpp);
        Assert.Contains("    Seg* s = ((Ring*)ring)->Take();", cpp);
        Assert.Contains("if (auto* __held = s) ::MemPoolGet<Seg>()->Free(__held);", cpp);
        Assert.Contains("inline void Ring::__drop(Ring* p) { if (p->cur) ::MemPoolGet<Seg>()->Free(p->cur); ::MemPoolGet<Seg>()->Free(p->keep); }", cpp);
    }

    [Theory]
    [InlineData("static uint M() { Seg? s = ring.Cur(); uint a = s == null ? 0 : s.n; ring.Clear(); return a; }")]
    [InlineData("static byte M() { Span<byte> v = ring.View(); byte b = v[0]; ring.Clear(); return b; }")]
    [InlineData("static async Task<uint> M() { await Task.Yield(); Seg? s = ring.Cur(); return s.n; }")]
    [InlineData("static uint M() { uint t = 0; for (uint i = 0; i < 3; i++) { Seg? s = ring.Cur(); t += s.n; ring.Clear(); } return t; }")]
    [InlineData("static void M() { Bump(ring.Cur().n); }")]
    [InlineData("static uint M() { Seg k = ring.Keep(); ring.Clear(); return k.n; }")]
    [InlineData("static uint M() { Seg? s = ring.Take(); ring.Clear(); return s == null ? 0 : s.n; }")]
    [InlineData("static uint M() { return ring.Cur().n + Eat(); }")]
    [InlineData("static uint M() { ring.Clear(); Seg? s = ring.Cur(); return s.n; }")]
    [InlineData("static void M() { Look(ring.Cur()); ring.Clear(); }")]
    [InlineData("static uint M() { ring.Touch(); Seg? s = ring.Cur(); ring.Touch(); return s.n + ring.Count(); }")]
    [InlineData("static uint M() { Seg? s = ring.Cur(); uint n = s.n; { ring.Clear(); } Seg? t = ring.Cur(); return n + (t == null ? 0 : t.n); }")]
    [InlineData("static uint M(bool c) { Seg? s = ring.Cur(); if (c) { return s.n; } else { ring.Clear(); return 0; } }")]
    [InlineData("static async Task<uint> M() { uint t = 0; for (uint i = 0; i < 3; i++) { await Task.Yield(); Seg? s = ring.Cur(); t += s.n; } return t; }")]
    [InlineData("static uint M() { uint t = 0; foreach (byte b in ring.View()) { t += b; } ring.Clear(); return t; }")]
    [InlineData("static byte M() { Cursor c = default; c.Load(ring); byte b = c.First; ring.Clear(); return b; }")]
    [InlineData("static uint M() { Stat st = ring.Cur().stat; ring.Clear(); return st.hits; }")]
    [InlineData("static uint M() { uint t = 0; for (Seg? s = ring.Cur(); t < 3; t++) { t += s.n; } ring.Clear(); return t; }")]
    [InlineData("static byte M() { Span<byte> v = default; ring.Clear(); v = ring.View(); return v[0]; }")]
    [InlineData("static uint M() { Seg? s = null; s = ring.Cur(); return s == null ? 0 : s.n; }")]
    [InlineData("static uint M() { return ring.Cur().Twice(); }")]
    [InlineData("static byte M() { Span<byte> v = ring.View(); return v.Slice(1)[0]; }")]
    [InlineData("static byte M() { Span<byte> v = ring.View(); ref byte b = ref v[0]; return b; }")]
    [InlineData("static readonly uint[] tbl = { 1, 2 }; static uint M() { Seg? s = ring.Cur(); uint t = 0; foreach (uint x in tbl) { t += x; } return t + s.n; }")]
    [InlineData("static uint M() { Seg? s = ring.Cur(); uint l = ring.Level; return s.n + l; }")]
    public void A_borrow_that_ends_before_the_slot_empties_is_accepted(string member) => Cpp(member);

    [Theory]
    [InlineData("static uint M() { Seg? s = ring.Cur(); ring.Clear(); return s.n; }", "`s` at", "is used after `ring.Clear()`")]
    [InlineData("static uint M() { Seg? s = ring.Head; ring.Fill(1); return s.n; }", "`s` at", "is used after `ring.Fill(1)`")]
    [InlineData("static byte M() { Span<byte> v = ring.View(); ring.Clear(); return v[0]; }", "`v` at", "is used after `ring.Clear()`")]
    [InlineData("static uint M() { Seg? s = ring.Cur(); Seg? t = s; ring.Clear(); return t.n; }", "`t` at", "is used after")]
    [InlineData("static async Task<uint> M() { Seg? s = ring.Cur(); await Task.Yield(); return s.n; }", "`s` at", "suspends, so that another task may empty the slot")]
    [InlineData("static uint M() { Seg? s = ring.Cur(); uint t = 0; for (uint i = 0; i < 3; i++) { t += s.n; ring.Clear(); } return t; }", "`s` at", "is used after")]
    [InlineData("static void M() { Drop(ring.Cur()); }", "`ring.Cur()` at", "is still in use when `Drop(ring.Cur())`")]
    [InlineData("static void M() { ring.Cur().n = Eat(); }", "`ring.Cur()` at", "is still in use when `Eat()`")]
    [InlineData("static void M() { ring.Cur().stat.Bump(Eat()); }", "`ring.Cur()` at", "is still in use when `Eat()`")]
    [InlineData("static uint M(Action a) { Seg? s = ring.Cur(); a(); return s.n; }", "`s` at", "is used after `a()`")]
    [InlineData("static uint M() { Seg? s = ring.Cur(); Seg? o = ring.Take(); return s.n; }", "`s` at", "is used after `ring.Take()`")]
    [InlineData("static void M() { ref uint r = ref ring.Cur().n; ring.Clear(); r = 1; }", "`r` at", "is used after")]
    [InlineData("static byte M(Source src) { Span<byte> v = src.Get(); src.Step(); return v[0]; }", "`v` at", "is used after `src.Step()`")]
    [InlineData("static byte M(IFeed? f) { Span<byte> v = f.Peek(); f.Pull(); return v[0]; }", "`v` at", "is used after `f.Pull()`")]
    [InlineData("static bool M() { Seg? s = ring.Cur(); return s != null && Eat() > 0 && s.n > 0; }", "`s` at", "is used after `Eat()`")]
    [InlineData("static uint M() { void L() { ring.Clear(); } Seg? s = ring.Cur(); L(); return s.n; }", "`s` at", "is used after `L()`")]
    [InlineData("static uint M() { Seg? s = ring.Cur(); ring.Level = 0; return s.n; }", "`s` at", "is used after `ring.Level = 0`")]
    [InlineData("static byte M() { Cursor c = default; c.Load(ring); ring.Clear(); return c.First; }", "`c` at", "is used after")]
    [InlineData("static byte M() { Cursor c = default; c.Set(ring.View()); ring.Clear(); return c.First; }", "`c` at", "is used after")]
    [InlineData("static byte M() { ring.Out(out Span<byte> v); ring.Clear(); return v[0]; }", "`v` at", "is used after")]
    [InlineData("static uint M() { Seg? s = ring.Cur(); uint t = 0; again: t += s.n; if (t < 3) { ring.Clear(); goto again; } return t; }", "`s` at", "is used after")]
    [InlineData("static uint M() { Seg? s = ring.Cur(); uint t = 0; while (t < 3) { t += s.n; ring.Clear(); } return t; }", "`s` at", "is used after")]
    [InlineData("static uint M() { uint t = 0; foreach (byte b in ring.View()) { t += b; ring.Clear(); } return t; }", "`ring.View()` at", "is still walked after")]
    [InlineData("static uint M(bool c) { Seg? s = c ? ring.Cur() : ring.Keep(); ring.Clear(); return s.n; }", "`s` at", "is used after")]
    [InlineData("static async Task<uint> M() { uint t = 0; for (uint i = 0; i < 3; i++) { Seg? s = ring.Cur(); t += s.n; await Task.Yield(); t += s.n; } return t; }", "`s` at", "suspends")]
    [InlineData("static async Task M() { await Work(ring.Cur()); }", "`ring.Cur()` at", "is given to a call whose task outlives it")]
    [InlineData("static uint M(Func<Seg?> f) { Seg? s = f(); ring.Clear(); return s.n; }", "`s` at", "is used after")]
    [InlineData("static uint M() { Seg? s = ring.Cur(); uint L() { return s.n; } return L(); }", "`s` at", "is captured by a closure")]
    [InlineData("static unsafe uint M(delegate*<uint> f) { Seg? s = ring.Cur(); uint x = f(); return s.n + x; }", "`s` at", "is used after `f()`")]
    [InlineData("static async Task<uint> M() { Seg? s = ring.Cur(); GcNode? g = new GcNode(1); return s.n + g.v; }", "`s` at", "suspends")]
    [InlineData("static uint M(int c) { Seg? s = ring.Cur(); switch (c) { case 0: return s.n; case 1: ring.Clear(); goto case 0; } return 0; }", "`s` at", "is used after")]
    [InlineData("static uint M() { Seg? s = ring.Cur(); uint t = 0; do { t += s.n; ring.Clear(); } while (t < 3); return t; }", "`s` at", "is used after")]
    [InlineData("static uint M() { for (Seg? s = ring.Cur(); s != null; ring.Clear()) { if (s.n > 3) return s.n; } return 0; }", "`s` at", "is used after")]
    [InlineData("static uint M() { if (ring.Cur() is Seg s) { ring.Clear(); return s.n; } return 0; }", "`ring.Cur()` at", "is used where it cannot be followed")]
    [InlineData("static uint M() { Func<uint> f = () => { Seg? s = ring.Cur(); ring.Clear(); return s.n; }; return f(); }", "`s` at", "is used after")]
    [InlineData("static Func<uint> late = () => { Seg? s = ring.Cur(); ring.Clear(); return s.n; };", "`s` at", "is used after")]
    [InlineData("static byte M() { Cursor c = default; c.Via(ring); ring.Clear(); return c.First; }", "`c` at", "is used after")]
    [InlineData("static void M() { ref uint r = ref (ring.Cur().n); ring.Clear(); r = 1; }", "`r` at", "is used after")]
    [InlineData("static void M() { ref uint r = ref ring.Cur().stat.hits; ring.Clear(); r = 1; }", "`r` at", "is used after")]
    [InlineData("static void M() { (ring.Cur().n) = Eat(); }", "`ring.Cur()` at", "is still in use when `Eat()`")]
    [InlineData("static void M() { ring.Cur().stat.hits = Eat(); }", "`ring.Cur()` at", "is still in use when `Eat()`")]
    [InlineData("static void M() { ring.Cur().n += Eat(); }", "`ring.Cur()` at", "is still in use when `Eat()`")]
    [InlineData("static void M() { Poke(ref ring.Cur().n); }", "`ring.Cur()` at", "is still in use when `Poke(ref ring.Cur().n)`")]
    [InlineData("static unsafe void M() { ring.Cur().bytes.at[0] = (byte)Eat(); }", "`ring.Cur()` at", "is still in use when `Eat()`")]
    [InlineData("static uint M() { return Peer(ring.Cur().n); }", "`ring.Cur()` at", "is still in use when `Peer(ring.Cur().n)`")]
    [InlineData("static void M() { Seg? s = ring.Cur(); Late(out s.n); }", "`s` at", "is still in use when `Late(out s.n)`")]
    [InlineData("static void M() { Span<byte> v = ring.View(); Late2(out v[0]); } static void Late2(out byte n) { ring.Clear(); n = 1; }", "`v` at", "is still in use when")]
    [InlineData("static byte M() { Open o = default; o.at = ring.View(); ring.Clear(); return o.at[0]; }", "`o` at", "is used after")]
    [InlineData("static uint M() { Seg? s = ring.Cur() ?? ring.Keep(); ring.Clear(); return s.n; }", "`s` at", "is used after")]
    [InlineData("static async Task<uint> M() { Seg? s = ring.Cur(); GcNode? g = new GcNode(s.n); return g.v; }", "`s` at", "suspends")]
    [InlineData("static async Task<uint> M() { Seg? s = ring.Cur(); s.n = await Num(); return 0; }", "`s` at", "suspends")]
    [InlineData("static byte M(IPeek? f) { Span<byte> v; f.Peek(out v); f.Pull(); return v[0]; }", "`v` at", "is used after `f.Pull()`")]
    [InlineData("static unsafe byte M(delegate*<out Span<byte>, void> g) { Span<byte> v; g(out v); ring.Clear(); return v[0]; }", "`v` at", "is used after")]
    [InlineData("static byte M() { Open o = default; (o).at = ring.View(); ring.Clear(); return o.at[0]; }", "`o` at", "is used after")]
    [InlineData("static byte M() { Open o = default; ref Open ro = ref o; ro.at = ring.View(); ring.Clear(); return o.at[0]; }", "`o` at", "is used after")]
    [InlineData("static byte M() { Deep d = default; d.Load(ring); ring.Clear(); return d.First; }", "`d` at", "is used after")]
    [InlineData("static byte M() { Cursor c = default; c.Src = ring; ring.Clear(); return c.First; }", "`c` at", "is used after")]
    [InlineData("static byte M() { Cursor c = default; c.Pull(ring); ring.Clear(); return c.First; }", "`c` at", "is used after")]
    public void A_borrow_used_once_the_slot_may_be_empty_is_refused(string member, string what, string why)
    {
        var message = Rejected(member);
        Assert.Contains(what, message);
        Assert.Contains(why, message);
        Assert.Contains("docs/handoff.md", message);
    }

    [Theory]
    [InlineData("static void M() { stashed = ring.Cur(); }", "", "may be kept by its use")]
    [InlineData("static void M() { Seg? s = ring.Cur(); stashed = s; }", "", "may be kept by its use")]
    [InlineData("static void M() { Stash(ring.Cur()); }", "", "may be kept by its use")]
    [InlineData("static uint M() { Holder h = new Holder(); h.Set(ring.Cur()); ring.Clear(); return h.Get(); }", "", "may be kept by its use")]
    [InlineData("void M() { KernelTask.Run(this, Later, ring.Cur()); } async Task Later(Seg? s) { await Task.Yield(); s.n = 1; }", "", "may be kept by its use")]
    [InlineData("static Task M() { return Work(ring.Cur()); }", "", "may be kept by its use")]
    [InlineData("static Task M() { return ring.Cur().Later(); }", "", "may be kept by its use")]
    [InlineData("static async Task<Seg?> M() { await Task.Yield(); return ring.Cur(); }", "", "is the result of an async member")]
    [InlineData("", "Seg? alias; public uint Bad() { alias = Cur(); cur = null; return alias.n; }", "may be kept by its use")]
    [InlineData("static Seg? early = ring.Cur();", "", "nothing may keep that")]
    [InlineData("", "Seg? last; public void Bad() { Seg? t; last = t = Cur(); }", "may be kept by its use")]
    [InlineData("static async Task<uint> M() { await Task.Yield(); Seg? t; return (t = ring.Cur()).n; }", "", "may be kept by its use")]
    [InlineData("", "public bool Bad(out Seg? s) { s = Cur(); return s != null; }", "may be kept by its use")]
    [InlineData("", "public void Bad(ref Seg? s) { Seg? t = Cur(); s = t; }", "may be kept by its use")]
    [InlineData("static void M() { Seg? s = ring.Cur(); if (s == null) return; object o = s; any = o; }", "", "may be kept by its use")]
    [InlineData("static void M(bool c) { Span<byte> a = default, b = default; (c ? ref a : ref b) = ring.View(); }", "", "is written where it cannot be followed")]
    public void Nothing_keeps_a_pointer_to_what_a_slot_holds(string member, string ring, string why)
        => Assert.Contains(why, Rejected(member, ring));

    [Theory]
    [InlineData("static uint M() { Seg? s = ring.Peek(); ring.Clear(); return s.n; }", "public Seg? Peek() { return Mid(); } Seg? Mid() { return First(); } Seg? First() { return cur; }", "is used after")]
    [InlineData("static byte M() { Span<byte> v = ring.Wide(); ring.Clear(); return v[0]; }", "public Span<byte> Wide() { return Mid(); } Span<byte> Mid() { return View(); }", "is used after")]
    [InlineData("static byte M() { ring.Bad(out Span<byte> v); return v[0]; }", "public void Bad(out Span<byte> v) { v = cur.All(); cur = null; }", "is handed back after `cur = null`")]
    [InlineData("static uint M() { Seg? s = ring.Cur(); Named d = new Named(); return s.n + d.n; }", "", "is used after `new Named()`")]
    [InlineData("static uint M() { Seg? s = ring.Cur(); Silent d = new Silent(); return s.n + d.n; }", "", "is used after `new Silent()`")]
    [InlineData("static uint M() { Seg? s = ring.Cur(); Flush f = new Flush(); return s.n; }", "", "is used after `new Flush()`")]
    public void A_borrow_is_followed_through_what_a_call_runs(string member, string ring, string why)
        => Assert.Contains(why, Rejected(member, ring, "public class Flush { uint done = W.Eaten(); } public class Loud { public uint n; public Loud() { n = W.Eaten(); } public Loud(uint x) { n = W.Eaten() + x; } } "
            + "public class Named : Loud { public Named() : base(1) { } } public class Silent : Loud { }"));

    [Theory]
    [InlineData("public uint Bad() { Seg? s = cur; cur = null; return s.n; }", "is used after `cur = null`")]
    [InlineData("public uint Bad() { Seg? s = cur; cur = new Seg(1); return s.n; }", "is used after `cur = new Seg(1)`")]
    [InlineData("public uint Bad() { Seg? s = cur; Seg? o = Own.Take(ref cur); return s.n; }", "is used after `Own.Take(ref cur)`")]
    [InlineData("public void Bad() { cur.Reset(); cur.n = Lose(); } uint Lose() { cur = null; return 1; }", "is still in use when `Lose()`")]
    [InlineData("ref uint N() { return ref cur.n; } public void Bad() { N() = Lose(); } uint Lose() { cur = null; return 1; }", "is still in use when `Lose()`")]
    [InlineData("uint Lose() { cur = null; return 1; } public void Bad() { ref uint r = ref cur.n; r = Lose(); }", "is still in use when `Lose()`")]
    [InlineData("void Lose(out uint x) { cur = null; x = 1; } public void Bad() { ref uint r = ref cur.n; Lose(out r); }", "is still in use when `Lose(out r)`")]
    public void A_slot_ends_the_borrows_of_its_own_container(string member, string why)
        => Assert.Contains(why, Rejected("", ring: member));

    [Theory]
    [InlineData("public uint Next() { uint n = cur.n; cur = new Seg(n + 1); return cur.n; }")]
    [InlineData("public void Again() { cur = new Seg(cur.n); }")]
    [InlineData("public void Step() { cur.n += 1; cur = null; }")]
    [InlineData("public void Move(Ring o) { cur = Own.Take(ref o.cur); }")]
    [InlineData("public Ring(Ring o) { keep = new Seg(0); cur = Own.Take(ref o.cur); }")]
    [InlineData("public Ring(uint n) { Fill(n); cur = null; keep = new Seg(n); }")]
    [InlineData("public void Fresh(out Span<byte> v) { cur = new Seg(1); v = cur.All(); }")]
    public void A_slot_read_again_after_it_changed_is_accepted(string member) => Cpp("", ring: member);

    [Theory]
    [InlineData("public void Bad() { Seg? got = Own.Take(ref keep); }", "`Own.Take` takes what a slot holds")]
    [InlineData("public void Bad() { Seg? l = null; Seg? got = Own.Take(ref l); }", "`Own.Take` takes what a slot holds")]
    [InlineData("public void Bad(Ring o) { o.cur = new Seg(1); }", "a slot is filled or emptied on the object that owns it")]
    [InlineData("public void Bad(Seg s) { cur = s; }", "the source must be a fresh `new Seg`, an [Owned] call of the exact field type, `null`, or an owner of that type handed over")]
    [InlineData("public Seg? Bad() { return cur = new Seg(1); }", "a slot is filled or emptied on the object that owns it")]
    [InlineData("public async Task Bad() { cur = Wrap(await Num()); } [Owned] static Seg Wrap(uint n) { return new Seg(n); } static async Task<uint> Num() { await Task.Yield(); return 1; }", "filled by a statement that suspends")]
    [InlineData("public void Bad() { keep = new Seg(2); }", "outside its one top-level constructor assignment")]
    [InlineData("public Ring(Ring o, Seg s) { keep = new Seg(0); o.cur = s; }", "a slot is filled or emptied on the object that owns it")]
    [InlineData("public Ring(Ring o, Seg s) { keep = new Seg(0); o.keep = s; }", "outside its one top-level constructor assignment")]
    [InlineData("[Owned] Seg? ready = new Seg(1);", "a slot starts empty")]
    [InlineData("[Owned] static Seg Of(GcNode? g) { return new Seg(g.v); } public async Task Bad() { cur = Of(new GcNode(1)); await Task.Yield(); }", "filled by a statement that suspends")]
    [InlineData("static async Task<uint> Num() { await Task.Yield(); return 1; } Seg Find(uint k) { return keep; } public async Task Bad() { Seg? s = cur; Find(s.n).n = await Num(); }", "suspends")]
    public void A_slot_is_written_only_in_its_own_shapes(string member, string why)
        => Assert.Contains(why, Rejected("", ring: member));

    [Fact]
    public void A_slot_of_a_type_with_members_releases_through_its_class()
    {
        var cpp = Cpp("static uint M(Maker m) { Seg? s = m.Make(); return s == null ? 0u : s.n; }",
            types: "public class Crate { [Owned] Box? box; public void Load(uint n) { box = new Box(n); } public uint Out() { Box? b = Own.Take(ref box); return b == null ? 0u : b.Read(); } "
                + "public async Task<uint> Later(uint n) { await Task.Yield(); box = new Box(n); return n; } }");
        Assert.Contains("    Box* box = NULL;\n", cpp);
        Assert.Contains("inline void Crate::__drop(Crate* p) { if (p->box) Box::__release(p->box); }", cpp);
        Assert.Contains("if (auto* __held = b) Box::__release(__held);", cpp);
        Assert.Contains("::_own_put(__self->box, new (::MemPoolGet<Box>()->Alloc()) Box(f.n));", cpp);
        // behind dispatch any override may be the one that hands back nothing
        Assert.Contains("    Seg* s = m->Make();\n", cpp);
        Assert.Contains("if (auto* __held = s) ::MemPoolGet<Seg>()->Free(__held);", cpp);
    }

    [Fact]
    public void A_plain_struct_takes_no_pointer_to_what_a_slot_holds()
        => Assert.Contains("may be kept by its use", Rejected("", types: "public struct Pair { public Seg? s; public void Load(Ring r) { s = r.Cur(); } }"));

    [Fact]
    public void A_struct_field_does_not_start_with_what_a_slot_holds()
        => Assert.Contains("is kept in a field", Rejected("", types: "public ref struct Pre { Span<byte> at = W.Wide(); public Pre() { } }"));

    [Theory]
    [InlineData("public struct SB { public uint q; public SB() { q = 0; W.Eaten(); } }", "`SB` at")]
    [InlineData("public struct SB { public uint q; public SB(uint n = 0) { q = n; W.Eaten(); } }", "`SB` at")]
    [InlineData("[ByVal] public class BV { public uint q = W.Eaten(); }", "`BV` at")]
    [InlineData("[ByVal] public class BV { [Owned] Seg? own; public BV() { own = new Seg(1); } }", "`BV` at")]
    [InlineData("public ref struct Cu { public Span<byte> at; public Cu() { at = W.Wide(); } }", "`Cu` at")]
    public void A_value_made_with_no_arguments_touches_no_slot(string type, string what)
    {
        var message = Rejected("", types: type);
        Assert.Contains(what, message);
        Assert.Contains("is held by value, and making one with no arguments may empty a slot", message);
    }

    // a point runs when its operands are there, so what they bound is bound before it
    [Theory]
    [InlineData("static byte M() { Span<byte> v; ring.Fill(ring.Out(out v) ? 7u : 0u); return v[0]; }", "is used after `ring.Fill(ring.Out(out v) ? 7u : 0u)`")]
    [InlineData("static uint Ld(ref Open o) { o.at = ring.View(); return 1; } static byte M() { Open o = default; ring.Level = Ld(ref o); return o.at[0]; }",
        "is used after `ring.Level = Ld(ref o)`")]
    [InlineData("static uint Len(Span<byte> s) { return 1; } static byte M() { Span<byte> v; Bump(Len(v = ring.View())); return v[0]; }", "is used after `Bump(Len(v = ring.View()))`")]
    public void What_the_operands_of_a_point_bound_is_bound_before_it(string members, string why) => Assert.Contains(why, Rejected(members));

    [Fact]
    public void What_a_point_itself_hands_out_is_bound_after_it()
        => Assert.Contains("Refill()", Cpp("static Span<byte> Refill() { ring.Fill(1); return ring.View(); } static byte M() { Span<byte> v = Refill(); return v[0]; }"));

    [Fact]
    public void A_place_a_call_names_is_reached_before_what_may_empty_a_slot()
        => Assert.Contains("auto&& __t0 = ((Thing*)thing)->At(s->n);", Cpp(
            "static readonly Thing thing = new Thing(); static void RefTo(ref uint a, uint b) { a = b; } static void M() { Seg? s = ring.Cur(); RefTo(ref thing.At(s.n), Eat()); }",
            types: "public class Thing { public uint a; public ref uint At(uint i) { return ref a; } }"));

    [Fact]
    public void An_extension_blocks_receiver_is_not_kept()
        => Assert.Contains("may be kept by its use", Rejected("public static Seg? pub; static void M() { ring.Cur().StashX(); }",
            types: "public static class Ex { extension(Seg? s) { public void StashX() { W.pub = s; } } }"));

    [Fact]
    public void An_inline_member_fills_its_own_slot_as_it_is_made()
        => Assert.Contains("new (inner) Tr(k);", Cpp("", types: "public class Tr { [Owned] Seg? a; public Tr(uint n) { a = new Seg(n); } } "
            + "public class Outer3 { uint pad; readonly Tr inner; public Outer3(uint k) { pad = k; inner = new Tr(k); } }"));

    [Fact]
    public void An_accessor_hands_over_no_owner()
        => Assert.Contains("has an [Owned] accessor", Rejected("", types: "public class Hub { public static readonly Ring r2 = new Ring(); public static Seg? Peek { [Owned] get { return r2.Cur(); } } }"));

    // a property that hands out a place has no setter: a store through it runs the getter
    [Theory]
    [InlineData("static uint M(Evil e) { Seg? s = ring.Cur(); e.P = 5; return s.n; }", "is used after `e.P`")]
    [InlineData("[Handler(5)] static void Irq() { evil.P = 5; }", "may empty a slot")]
    public void A_store_through_a_property_that_returns_a_place_runs_its_getter(string members, string why)
        => Assert.Contains(why, Rejected("static readonly Evil evil = new Evil(); " + members, types: "public class Evil { public uint x; public ref uint P { get { W.Eaten(); return ref x; } } }"));

    [Fact]
    public void An_extension_blocks_member_called_by_its_holder_keeps_no_receiver()
        => Assert.Contains("may be kept by its use", Rejected("public static Seg? pub; static void M() { Ex.Stash3(ring.Cur(), null); }",
            types: "public static class Ex { extension(Seg? s) { public void Stash3(Seg? other) { W.pub = s; } } }"));

    [Fact]
    public void An_extension_blocks_member_called_by_its_holder_hands_out_what_the_member_does()
        => Assert.Contains("is used after `ring.Clear()`", Rejected("static byte M() { Span<byte> v = default; Ex.GetV(ring, ref v); ring.Clear(); return v[0]; }",
            types: "public static class Ex { extension(Ring r) { public void GetV(ref Span<byte> v) { v = r.View(); } } }"));

    [Fact]
    public void Nothing_that_reaches_a_slot_stands_in_the_expression_of_a_suspension()
        => Assert.Contains("is used in the same expression as", Rejected(
            "static async Task<uint> M() { Span<byte> v; uint k = await Num() + ring.OutN(out v) + v[0] + Eat(); return k; }",
            ring: "public uint OutN(out Span<byte> v) { v = cur.All(); return 0; }"));

    [Theory]
    [InlineData("[Operator(\"==\")] public static bool Same(Tm a, Tm b) { W.Eaten(); return a.v == b.v; }", "`[Operator]` method `Same` at")]
    [InlineData("[Operator(\"==\")] public static bool Same(Tm a, Tm b) { return a.v == b.v; } [Operator(\"~\")] public static System.Span<byte> All(Tm a) { return W.Wide(); }", "`[Operator]` method `All` at")]
    public void An_Operator_method_touches_no_slot(string op, string what)
        => Assert.Contains(what, Rejected("", types: "[ByVal] public class Tm { public uint v; " + op + " }"));

    [Fact]
    public void An_auto_property_is_no_slot()
        => Assert.Contains("slot behind property `P` at", Rejected("", types: "public class FA { [field: Owned] public Seg? P { get; set; } }"));

    [Fact]
    public void A_member_named_like_the_floor_takes_none_of_a_slots_calls()
        => Assert.Contains("return ::_own_take(cur);", Cpp("", ring: "public uint Drain() { Seg? x = Own.Take(ref cur); return x == null ? 0u : x.n; } Seg? _own_take(Seg? s) { return s; }"));

    [Theory]
    [InlineData("public class Tray { uint a; [Owned] Seg? it; [Constexpr] public Tray(uint k) { a = k > 0 ? Prep(k) : 0u; } uint Prep(uint k) { it = new Seg(k); return k; } }")]
    [InlineData("public class Tray { uint a; [Owned] Seg? it; [Constexpr] public Tray(uint k) { it = new Seg(k); a = it.n; } }")]
    [InlineData("public ref struct Cur5 { public Span<byte> at; public uint n; [Constexpr] public Cur5(Ring r) { n = r.Refill(); at = r.View(); } }")]
    // nor reads one of its own, or of a member, that is not there yet
    [InlineData("public class Tray { uint a; [Owned] Seg? it; [Constexpr] public Tray(uint k) { a = it == null ? 0u : it.n; } }")]
    [InlineData("public class Host { uint a; readonly Ring ring = new Ring(); [Constexpr] public Host(uint k) { a = ring.Refill(); } }")]
    public void A_Constexpr_constructor_writes_no_slot(string type)
        => Assert.Contains("`[Constexpr]` constructor of", Rejected("", ring: "public uint Refill() { cur = new Seg(9); return 1; }", types: type));

    [Fact]
    public void A_member_that_holds_a_slot_is_not_made_ahead_of_a_base_constructor()
    {
        const string host = "public class Base { protected uint a; public Base() { a = 1; } } public class Host : Base { readonly Ring ring";
        Assert.Contains("makes `ring`, which holds a slot, by its initializer and derives from `Base`",
            Rejected("", types: host + " = new Ring(); public Host() { } }"));
        Assert.Contains("new (ring) Ring();", Cpp("", types: host + "; public Host() { ring = new Ring(); } }"));
    }

    [Fact]
    public void A_Constexpr_constructor_that_writes_no_slot_is_built_as_before()
        => Assert.Contains("constexpr explicit Cur6(Ring* r) : at({}), n(r->Size())", Cpp("static uint M() { Cur6 c = new Cur6(ring); return c.n; }",
            ring: "[Constexpr] public uint Size() { return 1; }",
            types: "public ref struct Cur6 { public Span<byte> at; public uint n; [Constexpr] public Cur6(Ring r) { at = default; n = r.Size(); } }"));

    [Fact]
    public void A_slot_takes_an_owner_handed_over()
    {
        var cpp = Cpp("static uint M() { ring.Put(Ring.Make(4)); ring.Stock(); Seg? old = ring.Swap(); return old == null ? 0u : old.n; }",
            ring: "public void Put([Owned] Seg s) { s.n += 1; cur = s; } public void Stock() { Seg? s = Make(1); s.n = 2; cur = s; } "
                + "[Owned] public Seg? Swap() { Seg? s = Own.Take(ref cur); cur = new Seg(3); return s; }");
        // the slot takes the owner: no exit after the handoff releases it
        Assert.Matches(@"void Ring::Put\(Seg\* s\)\s*\{\s*s->n \+= 1;\s*::_own_put\(cur, s\);\s*\}", Flat(cpp));
        Assert.Matches(@"Seg\* s = Make\(1\);\s*s->n = 2;\s*::_own_put\(cur, s\);\s*\}", Flat(cpp));
        // what a producer hands back by name is the caller's, and may be nothing if it was taken
        Assert.Matches(@"Seg\* s = ::_own_take\(cur\);\s*::_own_put\(cur, new \(::MemPoolGet<Seg>\(\)->Alloc\(\)\) Seg\(3\)\);\s*return s;", Flat(cpp));
        Assert.Contains("if (auto* __held = old) ::MemPoolGet<Seg>()->Free(__held);", cpp);
    }

    private static string Flat(string cpp) => System.Text.RegularExpressions.Regex.Replace(
        System.Text.RegularExpressions.Regex.Replace(cpp, @"#line[^\n]*\n", ""), @"\s+", " ");

    [Theory]
    [InlineData("public void Bad([Owned] Seg s) { cur = s; s.n = 1; }", "the source must be a fresh")]                    // used after
    [InlineData("public void Bad([Owned] Seg s, bool c) { if (c) cur = s; }", "the source must be a fresh")]             // not every path
    [InlineData("public void Bad([Owned] Seg s) { Seg? t = s; cur = s; t.n = 1; }", "the source must be a fresh")]       // under another name
    [InlineData("public void Bad() { Seg? s = Cur(); cur = s; }", "the source must be a fresh")]                         // a borrow owns nothing
    [InlineData("public void Bad([Owned] Seg s) { cur = s; cur2 = s; } [Owned] Seg? cur2;", "the source must be a fresh")]
    public void An_owner_is_handed_to_a_slot_once_for_good(string member, string why)
        => Assert.Contains(why, Rejected("", ring: member));

    [Fact]
    public void An_owner_is_handed_over_by_no_statement_that_suspends()
        => Assert.Contains("carries no ownership to hand over", Rejected(
            "static uint Use(GcNode? g) { return g.v; } static uint Eat2([Owned] Seg a, uint k) { return a.n + k; } "
            + "static async Task<uint> Bad() { Seg? x = Ring.Make(5); Eat2(x, Use(new GcNode(3))); await Task.Yield(); return 1; }"));

    [Fact]
    public void An_owner_that_may_be_nothing_is_handed_to_no_field_that_is_full_for_life()
        => Assert.Contains("which may hand back nothing", Rejected("",
            types: "public class Vault { [Owned] Seg keep; public Vault(Maker m) { Seg? s = m.Make(); keep = s; } }"));

    [Fact]
    public void A_task_made_with_what_a_slot_holds_is_refused()
        => Assert.Contains("is given to a call whose task outlives it", Rejected("", ring: "public Task<bool> Park() { return Async.WaitMask(ref cur.n, 1u, 1u); }"));

    [Fact]
    public void A_program_with_no_slot_takes_no_floor_for_a_name_like_the_floors()
        => Assert.DoesNotContain("abi.h", string.Concat(_transpiler.Transpile(
            "public class W { static uint _own_put(uint x) { return x + 1; } public static uint F() { return _own_put(3); } }", "W.cs").OutputFiles.Select(f => f.Content)));

    [Fact]
    public void No_base_constructor_runs_before_a_slot_is_empty()
        => Assert.Contains("`CD` at W.cs: (73,64)-(73,66) declares a slot and derives from `CB`, which has a constructor - that runs before the slot is empty", Rejected("", types:
            "public class CB { public CB() { CH.Init(this); } } public class CD : CB { [Owned] Seg? cur; public CD() { } public void Fill() { cur = new Seg(1); } } "
            + "public static class CH { public static void Init(CB b) { ((CD)b).Fill(); } }"));

    [Fact]
    public void A_base_constructor_is_refused_whichever_part_of_the_class_declares_the_slot()
        => Assert.Contains("declares a slot and derives from `CB`", Rejected("", types: "public class CB { public CB() { CH.Init(this); } } public partial class CD : CB { } "
            + "public partial class CD { [Owned] Seg? cur; public void Fill() { cur = new Seg(1); } } public static class CH { public static void Init(CB b) { ((CD)b).Fill(); } }"));

    [Fact]
    public void A_compound_write_runs_its_getter_ahead_of_the_value()
        => Assert.Contains("is used after `ring.Lv += s.n`", Rejected("static uint M() { Seg? s = ring.Cur(); ring.Lv += s.n; return ring.count; }",
            ring: "public uint Lv { get { return W.Eaten(); } set { count = value; } }"));

    [Fact]
    public void An_operation_the_check_has_no_rule_for_hands_out_nothing_unseen()
        => Assert.Contains("is used where it cannot be followed", Rejected(
            "static byte M() { Span<byte> v = default; uint n = 0; (v, n) = ring; ring.Clear(); return v[0]; }",
            ring: "public void Deconstruct(out Span<byte> v, out uint n) { v = cur.All(); n = 1; }"));

    [Fact]
    public void What_a_foreach_walks_is_what_its_variable_names()
        => Assert.Contains("`last` at", Rejected("static unsafe Span<byte> One(ref byte b) { return new Span<byte>(Unsafe.AsPointer(ref b), 1); } "
            + "static byte M() { Span<byte> last = default; foreach (ref byte c in ring.View()) { last = One(ref c); } ring.Clear(); return last[0]; }"));

    [Fact]
    public void A_local_function_that_hands_out_what_a_slot_holds_is_followed()
        => Assert.Contains("is used after `ring.Clear()`", Rejected("static uint M() { Seg? L() { return ring.Cur(); } Seg? s = L(); ring.Clear(); return s.n; }"));

    [Fact]
    public void A_constructor_runs_the_base_constructor_it_does_not_name()
        => Assert.Contains("is used after `Der.Make()`", Rejected("static uint M() { Seg? s = ring.Cur(); Der? d = Der.Make(); return s.n; }",
            types: "public class Base { public uint z; public Base(uint x = 0) { z = x; W.Eaten(); } } public class Der : Base { [Owned] public static Der Make() { return new Der(); } }"));

    [Theory]
    [InlineData("static Bits M() { Seg? s = ring.Cur(); return new Bits { Lo = s.n, Hi = Eaten() }; }")]
    [InlineData("static Bits M() { return new Bits { Lo = ring.Cur().n, Hi = Eaten() }; }")]
    [InlineData("static Bits M(Bits b) { Seg? s = ring.Cur(); return b with { Lo = s.n, Hi = Eaten() }; }")]
    [InlineData("static Bits reg; static void M() { Seg? s = ring.Cur(); reg.Lo = s.n + Eaten(); }")]
    public void Nothing_stands_beside_a_point_in_a_register_view(string member)
        => Assert.Contains("is used in the same expression as `Eaten()`", Rejected(member,
            types: "[CppName(\"uint32_t\")] [RegisterFields(\"REG\")] public struct Bits { public uint Lo { get; set; } public uint Hi { get; set; } }"));

    private const string Tri = "public struct Tri { public uint v; public static bool operator true(Tri t) { W.Eaten(); return t.v != 0; } "
        + "public static bool operator false(Tri t) { return t.v == 0; } public static Tri operator &(Tri a, Tri b) { return a; } }";

    [Theory]
    [InlineData("static uint Z<T>(T t) { return 1; } static uint M<T>() where T : struct { Seg? s = ring.Cur(); return s.n + Z(new T()); }", "`new T()`")]
    [InlineData("static unsafe uint M(delegate*<uint> g) { Seg? s = ring.Cur(); return s.n + g(); }", "`g()`")]
    public void Nothing_stands_beside_a_point_the_emitter_does_not_order(string member, string point)
        => Assert.Contains("is used in the same expression as " + point, Rejected(member, types: Tri));

    // `operator true` is a call by name (BoundNames), which the emitter orders as any other
    [Fact]
    public void What_is_read_before_an_operator_that_may_empty_a_slot_is_taken_first()
        => Assert.Contains("auto __t0 = s->n;", Cpp("static uint M(Tri a) { Seg? s = ring.Cur(); return Two(s.n, a ? 1u : 0u); }", types: Tri));

    [Fact]
    public void What_is_read_before_a_call_that_may_empty_a_slot_is_taken_first()
        => Assert.Contains("auto __t0 = s->n;", Cpp("static uint G<T>() where T : struct { T t = new T(); return 1; } "
            + "static uint M() { Seg? s = ring.Cur(); return Two(s.n, G<Stat>()); }"));

    [Theory]
    [InlineData("static byte M(Th t) { Span<byte> v = t; ring.Clear(); return v[0]; }",
        "[ByVal] public class Th { public uint v; public static implicit operator Span<byte>(Th t) => W.Wide(); }", "is used after `ring.Clear()`")]
    [InlineData("static readonly Mid[] tbl = { default, default }; static uint M() { uint t = 0; foreach (Seg? s in tbl) { ring.Clear(); t += s.n; } return t; }",
        "public struct Mid { public uint q; public static implicit operator Seg?(Mid m) => W.Peek(); }", "`tbl` at")]
    [InlineData("static uint M(Tri a, Tri b) { Seg? s = ring.Cur(); if (a & b) { } return s.n; }", Tri, "is used after `")]
    public void A_conversion_or_operator_nobody_wrote_out_is_followed(string member, string types, string why)
        => Assert.Contains(why, Rejected(member, types: types));

    [Fact]
    public void A_partial_method_is_followed_into_its_other_part()
        => Assert.Contains("is used after `Hook()`", Rejected("", types: "public partial class Half { public byte G() { Span<byte> v = V(); Hook(); return v[0]; } }"));

    [Fact]
    public void A_program_without_a_slot_is_not_asked()
    {
        var cpp = string.Concat(_transpiler.Transpile("using MinuteOS.Attributes; public class Seg { public uint n; } public interface IMake { [Owned] Seg Make(); } "
            + "public class W { static uint M(IMake? m) { Seg s = m.Make(); return s.n; } }", "W.cs").OutputFiles.Select(f => f.Content));
        Assert.Contains("::MemPoolGet<Seg>()->Free(s);", cpp);
        Assert.DoesNotContain("__held", cpp);

        var named = new TranspilerDriver(new TranspilerOptions { LineDirectives = false, AsyncAbiInclude = "minuteos/abi.h" }).Transpile(
            "public class W { static uint my_own_put(uint a) { return a; } static uint M() { return my_own_put(1); } }", "W.cs");
        Assert.DoesNotContain("abi.h", string.Concat(named.OutputFiles.Select(f => f.Content)));

        const string program = "using System; public class Seg { public uint n; } public class W { static uint M(Func<Seg?> f, Action a) { Seg? s = f(); a(); return s.n; } }";
        _transpiler.Transpile(program, "W.cs");
        Assert.Contains("is used after `a()`", Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            program + " public class Slotted { [MinuteOS.Attributes.Owned] Seg? held; }", "W.cs")).Message);
    }

    [Fact]
    public void An_interrupt_handler_does_not_empty_a_slot()
        => Assert.Contains("interrupt handler `Tick` at", Rejected("[Handler(15)] public static void Tick() { Eat(); }"));

    [Theory]
    [InlineData("static uint M() { return Sink(ring.Take()); }", "")]
    [InlineData("static uint M() { Seg? s = ring.Take(); return Sink(s); }", "")]
    [InlineData("", "public class Full { [Owned] Seg full; public Full(Ring r) { full = r.Take(); } }")]
    public void An_owner_that_may_be_nothing_goes_only_where_nothing_is_checked_for(string member, string types)
        => Assert.Contains("which may hand back nothing", Rejected(member, types: types));
}
