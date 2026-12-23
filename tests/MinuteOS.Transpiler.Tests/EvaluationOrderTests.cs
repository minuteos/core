using System.Text.RegularExpressions;
using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

// C# evaluates operands left to right; C++ leaves most of that open (docs/tac-ir.md, evaluation order).
public class EvaluationOrderTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions { LineDirectives = false });

    private const string World = """
        using MinuteOS.Attributes;
        [ByVal] public class Item
        {
            public int v;
            public Item? next;
            public Item(int v) { this.v = v; }
            public Item(int a, int b) { v = a + b; }
            public int P { get { return v; } set { v = value; } }
            public void Set(int x) { v = x; }
        }
        [ByVal] public class Probe
        {
            int hits;
            public int A { get; set; }
            public int Counted { get { hits++; return hits; } }
            public virtual int Virt() { return 1; }
        }
        public struct Pt { public int v; public int Bump() { v += 1; return v; } }
        public struct Meter { public int v; public static implicit operator int(Meter m) => W.Next(); }
        public struct Gauge { public int v; public static implicit operator int(Gauge g) => W.Mix(W.seen, W.Dbl(g.v)); }
        public static class Ext
        {
            extension(Pt s) { public int Add(int x) { return s.v + x; } }
            extension(Item i)
            {
                public int Sum(int x) { return i.v + x; }
                public int Tick() => W.Mix(i.v, W.Next());
                public int Calm() => W.Mix(W.seen, W.Dbl(i.v));
            }
            public static int Tock(this Item i) => W.Mix(i.v, W.Next());
            public static int Still(this Item i) => W.Mix(W.seen, W.Dbl(i.v));
            public static int Plus(this Pt s, int x) { return s.v + x; }
            public static int Onto(this ref Pt s, int x) { return s.v + x; }
        }
        [ByVal] public class Holder
        {
            public Item kept = new Item(0);
            public Pt at;
            public static Pt[] pts;
            public ref Pt At(int i) { return ref pts[i]; }
        }
        [ByVal] public class Counter { public static int made; public int id; public Counter() { made += 1; id = made; } }
        [CppName("Box")] public class Box { public extern int Size { get; } }
        public static class Native
        {
            [CppName("native_use")] public static int Use(int a, int b) { return 0; }
            [CppName("native_take")] public static int Take(ref int a, int b) { return 0; }
        }
        [ByVal] public class W
        {
            static int n;
            static Item? head;
            static Probe? probe;
            static Holder? holder;
            static Box? box;
            public static int seen;
            public static int Mix(int a, int b) { return a * 100 + b; }
            public static int Dbl(int x) { return x * 2; }
            static Item? Fresh(int x) { n += x; return head; }
            static int[] cells;
            static int Raise(ref int x) { x += 1; return x; }
            static int Lift(ref int x, int by) { x += by; return x; }
            static ref int Cell(int i) { return ref cells[i]; }
            static ref int Hot { get { n += 1; return ref cells[0]; } }
            static int Run(System.Func<int> f) { return f(); }
            static int Apply(System.Func<int> f, int v) { return v; }
            static unsafe int Poke(int* q) { *q = 9; return 1; }
            static int Weigh(Pt s, int b) { return s.v + b; }
            static int Chain(int x) { return Twice(x) + 1; }   // quiet: so is all it calls
            public static int Next() { return ++n; }       // runs code: it changes `n`
            static int Fact(int x) { return x <= 1 ? 1 : x * Fact(x - 1); }   // quiet, though it calls itself
            static int Twice(int x) { return x * 2; }       // quiet: it changes nothing
            static Item Wrap(int x) { return new Item(x); }
            static Item? Find(int x) { return head; }
            static int Use(int a, int b) { return a * 100 + b; }
            static int Borrow(Item? i, int x) { return i.v + x; }
            static int Copy(Item i, int x) { return i.v + x; }
            static int Take([Owned] Item? i, int x) { return i.v + x; }
            static int Count(Counter? c, int b) { return c.id + b; }

        """;

    // the body of M, one line
    private string Body(string statements) => Regex.Replace(Regex.Match(
        Emitted("static unsafe void M(Item? p, int x, bool c) { " + statements + " }", ".cpp"),
        @"void W::M\([^)]*\)\s*\{(.*?)\n\}", RegexOptions.Singleline).Groups[1].Value, @"\s+", " ").Trim();

    private string Emitted(string members, string file)
        => _transpiler.Transpile(World + members + "\n}", "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(file)).Content;

    [Theory]
    [InlineData("int r = Use(n, Next()); n = r;", "auto __t0 = n; auto&& __t1 = Next(); int r = Use(__t0, __t1); n = r;")]
    [InlineData("int r = n + Next(); n = r;", "auto __t0 = n; auto&& __t1 = Next(); auto&& __t2 = __t0 + __t1; int r = __t2; n = r;")]
    [InlineData("int r = Use(p.v, Next()); n = r;", "auto __t0 = p->v; auto&& __t1 = Next(); int r = Use(__t0, __t1); n = r;")]
    // a local is taken only before an operand that assigns it
    [InlineData("int r = Use(x, x = 5); n = r;", "auto __t0 = x; int r = Use(__t0, x = 5); n = r;")]
    // or before code it was handed to: by `ref`, or as the struct a method is called on
    [InlineData("int r = Use(x, Raise(ref x)); n = r;", "auto __t0 = x; auto&& __t1 = Raise(x); int r = Use(__t0, __t1); n = r;")]
    [InlineData("Pt s = default(Pt); int r = Weigh(s, s.Bump()); n = r;",
        "Pt s = {}; auto __t0 = s; auto&& __t1 = s.Bump(); int r = Weigh(__t0, __t1); n = r;")]
    // or reached by a second name: a capture, a `ref`, an address
    [InlineData("System.Func<int> f = () => x; int r = Use(x, Run(f)); n = r;", 
        "Delegate<int> f = [&]() { return x; }; auto __t0 = x; auto&& __t1 = Run(f); int r = Use(__t0, __t1); n = r;")]
    [InlineData("ref int same = ref x; int r = Use(x, same = 5); n = r;", "int& same = x; auto __t0 = x; int r = Use(__t0, same = 5); n = r;")]
    [InlineData("int* q = &x; int r = Use(x, Poke(q)); n = r;", "int* q = &x; auto __t0 = x; auto&& __t1 = Poke(q); int r = Use(__t0, __t1); n = r;")]
    // a `ref` a call hands out is storage: its value is taken
    [InlineData("int r = Use(Cell(x), Next()); n = r;", "auto&& __t0 = Cell(x); auto __t1 = __t0; auto&& __t2 = Next(); int r = Use(__t1, __t2); n = r;")]
    // a pointer stays a pointer under `!`
    [InlineData("int r = Borrow(p.next!, Next()); n = r;", "auto __t0 = p->next; auto&& __t1 = Next(); int r = Borrow(__t0, __t1); n = r;")]
    // an implicit user conversion is a call
    [InlineData("Meter m = default(Meter); int r = Use(n, m); n = r;",
        "Meter m = {}; auto __t0 = n; auto&& __t1 = Meter::op_Implicit__Meter_int(m); int r = Use(__t0, __t1); n = r;")]
    public void Read_IsTakenBeforeWhatCouldChangeIt(string statements, string emitted)
        => Assert.Equal(emitted, Body(statements));

    [Theory]
    [InlineData("int r = holder.at.Plus(Next()); n = r;", "auto __t0 = holder; auto __t1 = __t0->at; auto&& __t2 = Next(); int r = Ext::Plus(__t1, __t2); n = r;")]
    [InlineData("Pt s = default(Pt); int r = s.Plus(s.Bump()); n = r;",
        "Pt s = {}; auto __t0 = s; auto&& __t1 = s.Bump(); int r = Ext::Plus(__t0, __t1); n = r;")]
    [InlineData("int r = holder.at.Add(Next()); n = r;", "auto __t0 = holder; auto __t1 = __t0->at; auto&& __t2 = Next(); int r = Ext::Add(__t1, __t2); n = r;")]
    // as an operand too
    [InlineData("int r = holder.at.Plus(Next()) + 1; n = r;",
        "auto __t0 = holder; auto __t1 = __t0->at; auto&& __t2 = Next(); auto&& __t3 = Ext::Plus(__t1, __t2); auto&& __t4 = __t3 + 1; int r = __t4; n = r;")]
    // a `ref this` names the place
    [InlineData("Pt s = default(Pt); int r = s.Onto(s.Bump()); n = r;", "Pt s = {}; auto&& __t0 = s.Bump(); int r = Ext::Onto(s, __t0); n = r;")]
    // a local nothing else reaches is read where the call is
    [InlineData("Pt s = default(Pt); int r = s.Plus(Next()) + 1; n = r;",
        "Pt s = {}; auto&& __t0 = Next(); auto&& __t1 = Ext::Plus(s, __t0); auto&& __t2 = __t1 + 1; int r = __t2; n = r;")]
    public void Struct_AnExtensionTakesByValue_IsCopiedWhereItStands(string statements, string emitted)
        => Assert.Equal(emitted, Body(statements));

    [Theory]
    [InlineData("int r = Use(x, Next()); n = r;", "auto&& __t0 = Next(); int r = Use(x, __t0); n = r;")]              // no code reaches a local
    [InlineData("int r = Use(n, Twice(x)); n = r;", "auto&& __t0 = Twice(x); int r = Use(n, __t0); n = r;")]          // a quiet callee changes nothing
    [InlineData("int r = Use(n, p.v); n = r;", "int r = Use(n, p->v); n = r;")]                                      // two reads
    [InlineData("int r = Use(Next(), n); n = r;", "auto&& __t0 = Next(); int r = Use(__t0, n); n = r;")]              // the call is a step already
    [InlineData("n += Twice(x);", "n += Twice(x);")]
    [InlineData("x += Next(); n = x;", "x += Next(); n = x;")]
    [InlineData("p.v = Next();", "p->v = Next();")]
    [InlineData("int r = Apply(() => 1, n); n = r;", "int r = Apply([&]() { return 1; }, n); n = r;")]             // a lambda is not called where it is written
    public void Operand_WhoseOrderIsFree_StaysWhereItIs(string statements, string emitted)
        => Assert.Equal(emitted, Body(statements));

    [Theory]
    [InlineData("int r = Use(n, Chain(x)); n = r;", "auto&& __t0 = Chain(x); int r = Use(n, __t0); n = r;")]
    [InlineData("int r = Use(n, probe.A); n = r;", "int r = Use(n, probe->A()); n = r;")]                           // an auto-property's getter
    [InlineData("int r = Use(n, box.Size); n = r;", "int r = Use(n, box->Size()); n = r;")]                          // a native getter only reads
    [InlineData("int r = Use(n, Fact(x)); n = r;", "auto&& __t0 = Fact(x); int r = Use(n, __t0); n = r;")]
    // a body that writes storage, a virtual slot and a native are not quiet
    [InlineData("int r = Use(n, probe.Counted); n = r;", "auto __t0 = n; int r = Use(__t0, probe->Counted()); n = r;")]
    [InlineData("int r = Use(n, probe.Virt()); n = r;", "auto __t0 = n; auto&& __t1 = probe->Virt(); int r = Use(__t0, __t1); n = r;")]
    [InlineData("int r = Use(n, Native.Use(1, 2)); n = r;", "auto __t0 = n; int r = Use(__t0, native_use(1, 2)); n = r;")]
    public void Callee_IsQuiet_OnlyWhenItsBodyChangesNothing(string statements, string emitted)
        => Assert.Equal(emitted, Body(statements));

    [Theory]
    // a call buried in a member access runs in its turn
    [InlineData("int r = Use(Wrap(Next()).v, Next()); n = r;",
        "auto&& __t0 = Next(); auto&& __t1 = Wrap(__t0); auto __t2 = __t1.v; auto&& __t3 = Next(); int r = Use(__t2, __t3); n = r;")]
    [InlineData("int r = Use(Find(Next()).P, Next()); n = r;",
        "auto&& __t0 = Next(); auto&& __t1 = Find(__t0); auto __t2 = __t1->P(); auto&& __t3 = Next(); int r = Use(__t2, __t3); n = r;")]
    // a receiver is reached before the arguments are evaluated
    [InlineData("Find(Next()).Set(Next());", "auto&& __t0 = Next(); auto&& __t1 = Find(__t0); auto&& __t2 = Next(); __t1->Set(__t2);")]
    [InlineData("p.next.Set(Next());", "auto __t0 = p->next; auto&& __t1 = Next(); __t0->Set(__t1);")]
    // so is the path of a `ref` argument
    [InlineData("int r = Lift(ref Find(Next()).v, Next()); n = r;",
        "auto&& __t0 = Next(); auto&& __t1 = Find(__t0); auto&& __t2 = Next(); int r = Lift(__t1->v, __t2); n = r;")]
    // a place a call names is reached by running the call, ahead of what follows
    [InlineData("int r = Lift(ref Cell(Next()), Next()); n = r;", "auto&& __t0 = Next(); auto&& __t1 = Cell(__t0); auto&& __t2 = Next(); int r = Lift(__t1, __t2); n = r;")]
    [InlineData("Cell(Next()) = Next();", "auto&& __t0 = Next(); auto&& __t1 = Cell(__t0); __t1 = Next();")]
    // so is one a property hands out, or a choice of places
    [InlineData("int r = Lift(ref Hot, Next()); n = r;", "auto&& __t0 = Hot(); auto&& __t1 = Next(); int r = Lift(__t0, __t1); n = r;")]
    [InlineData("Hot = Next();", "auto&& __t0 = Hot(); __t0 = Next();")]
    [InlineData("Hot += Next();", "auto&& __t0 = Hot(); auto __t1 = __t0; auto&& __t2 = Next(); __t0 = __t1 + __t2;")]
    [InlineData("int r = Lift(ref (x > 0 ? ref Cell(Next()) : ref x), Next()); n = r;", "auto&& __t0 = x > 0 ? Cell(Next()) : x; auto&& __t1 = Next(); int r = Lift(__t0, __t1); n = r;")]
    // where nothing after it can disturb the place, it stands where it is written
    [InlineData("int r = Lift(ref (x > 0 ? ref x : ref n), Dbl(2)); n = r;", "auto&& __t0 = Dbl(2); int r = Lift(x > 0 ? x : n, __t0); n = r;")]
    // read for its value, it is a value as before
    [InlineData("int r = Use(Hot, Next()); n = r;", "auto __t0 = Hot(); auto&& __t1 = Next(); int r = Use(__t0, __t1); n = r;")]
    // a part that needs an order of its own is split where it stands
    [InlineData("Find(Use(n, Next())).v = x;",
        "auto __t0 = n; auto&& __t1 = Next(); auto&& __t2 = Use(__t0, __t1); auto&& __t3 = Find(__t2); __t3->v = x;")]
    // an extension's receiver prints as its first argument
    [InlineData("int r = Wrap(Next()).Sum(Next()); n = r;",
        "auto&& __t0 = Next(); auto&& __t1 = Wrap(__t0); auto&& __t2 = Next(); int r = Ext::Sum(__t1, __t2); n = r;")]
    // an object held by value is passed on as itself, never as a copy
    [InlineData("int r = Copy(holder.kept, Next()); n = r;",
        "auto __t0 = holder; auto&& __t1 = __t0->kept; auto&& __t2 = Next(); int r = Copy(__t1, __t2); n = r;")]
    public void AccessPath_IsReachedBeforeWhatFollowsIt(string statements, string emitted)
        => Assert.Equal(emitted, Body(statements));


    [Theory]
    [InlineData("int r = Count(new Counter(), Next()); n = r;", "auto __t0 = Counter(); auto&& __t1 = Next(); int r = Count(&__t0, __t1); n = r;")]
    [InlineData("int r = Copy(new Item(Next()), Next()); n = r;",
        "auto&& __t0 = Next(); auto __t1 = Item(__t0); auto&& __t2 = Next(); int r = Copy(__t1, __t2); n = r;")]
    [InlineData("int r = Take(new Item(Next()), Next()); n = r;",
        "auto&& __t0 = Next(); auto __t1 = new (::MemPoolGet<Item>()->Alloc()) Item(__t0); auto&& __t2 = Next(); int r = Take(__t1, __t2); n = r;")]
    [InlineData("int r = Borrow(new(Next()), Next() + 1); n = r;",
        "auto&& __t0 = Next(); auto __t1 = Item(__t0); auto&& __t2 = Next(); auto&& __t3 = __t2 + 1; int r = Borrow(&__t1, __t3); n = r;")]
    [InlineData("Item? it = new Item(n, Next()); n = it.v;",
        "auto __t0 = n; auto&& __t1 = Next(); Item __own_it = Item(__t0, __t1); Item* it = &__own_it; n = it->v;")]
    // with nothing after it, it stays the temporary it was
    [InlineData("int r = Borrow(new Item(Next()), x); n = r;", "auto&& __t0 = Next(); int r = Borrow(_temporary(Item(__t0)), x); n = r;")]
    public void Construction_RunsBeforeWhatFollowsIt(string statements, string emitted)
        => Assert.Equal(emitted, Body(statements));

    [Theory]
    [InlineData("Find(Next()).v = Next();", "auto&& __t0 = Next(); auto&& __t1 = Find(__t0); __t1->v = Next();")]
    [InlineData("p.next.v = Next();", "auto __t0 = p->next; __t0->v = Next();")]
    [InlineData("cells[Next()] = Next();", "auto __t0 = cells; auto&& __t1 = Next(); __t0[__t1] = Next();")]
    [InlineData("head.next ??= Fresh(1);", "auto __t0 = head; __t0->next ? __t0->next : (__t0->next = Fresh(1));")]
    // a place handed out by `ref` is held, not copied
    [InlineData("holder.At(Next()).v = Next();", "auto __t0 = holder; auto&& __t1 = Next(); auto&& __t2 = __t0->At(__t1); __t2.v = Next();")]
    // a compound assignment reads its target first
    [InlineData("n += Next();", "auto __t0 = n; auto&& __t1 = Next(); n = __t0 + __t1;")]
    [InlineData("p.P += Next();", "auto __t0 = p->P(); auto&& __t1 = Next(); p->P(__t0 + __t1);")]
    // and reaches it once
    [InlineData("cells[x++] += Next();", "auto __t0 = cells; auto&& __t1 = __t0[x++]; auto __t2 = __t1; auto&& __t3 = Next(); __t1 = __t2 + __t3;")]
    public void Assignment_ReachesAndReadsItsTargetFirst(string statements, string emitted)
        => Assert.Equal(emitted, Body(statements));

    [Fact]
    public void Choice_WhoseArmNeedsAnOrder_PrintsAsBranches()
    {
        // folded back into `?:`, the two calls would be arguments C++ may evaluate either way round
        Assert.Equal("int __t0; if (c) { auto&& __t1 = Next(); auto&& __t2 = Next(); auto&& __t3 = Use(__t1, __t2); __t0 = __t3; } "
            + "else { __t0 = 0; } int r = __t0; n = r;", Body("int r = c ? Use(Next(), Next()) : 0; n = r;"));
        Assert.Equal("int r = c ? Use(x, Next()) : 0; n = r;", Body("int r = c ? Use(x, Next()) : 0; n = r;"));
        // C++17 sequences a shift's operands
        Assert.Equal("int r = c ? n << Next() : 0; n = r;", Body("int r = c ? n << Next() : 0; n = r;"));
    }

    [Theory]
    // a native callee may be a macro: its arguments cannot be taken into temps
    [InlineData("int r = Native.Use(Next(), Next()); n = r;")]
    [InlineData("int r = Native.Use(n, Next()); n = r;")]
    // an arm is conditional: a creation there keeps its arguments folded
    [InlineData("Item r = c ? new Item(Next(), Next()) : new Item(0); n = r.v;")]
    // what prints as one expression, where no statement can go before it
    [InlineData("for (int i = 0; i < 3; i += Use(n, Next())) { }")]
    [InlineData("switch (Use(n, Next())) { default: break; }")]
    [InlineData("switch (x) { case 1: int r = Use(n, Next()); n = r; break; }")]
    [InlineData("System.Func<int> f = () => Use(n, Next()); n = Run(f);")]
    [InlineData("System.Func<int> f = () => n + Next(); n = Run(f);")]
    [InlineData("System.Func<int> f = () => p.next.v = Next(); n = Run(f);")]
    [InlineData("System.Func<int> f = () => Wrap(Next()).Sum(Next()); n = Run(f);")]
    [InlineData("System.Func<int> f = () => holder.at.Plus(Next()); n = Run(f);")]
    [InlineData("void* q = &x; MinuteOS.Ptr.Construct<Item, int, int>(q, n, Next());")]
    public void Order_ThatNothingCanForce_FailsLoud(string statements)
    {
        var ex = Assert.Throws<TranspileException>(() => Body(statements));
        Assert.Contains("an order C++ does not promise", ex.Message);
    }

    [Fact]
    public void Intrinsic_ThatPrintsItsOwnArguments_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Emitted(
            "async System.Threading.Tasks.Task Spin(int a, int b) { await System.Threading.Tasks.Task.Yield(); n = a + b; } "
            + "void Go() { MinuteOS.KernelTask.Run(this, Spin, n, Next()); }", ".cpp"));
        Assert.Contains("an order C++ does not promise", ex.Message);
    }

    [Theory]
    [InlineData("int made = Use(n, Next());")]
    [InlineData("public int Made => Use(n, Next());")]      // an arrow property has no body to put a statement in
    [InlineData("W(int a, int b) { } W() : this(n, Next()) { }")]
    [InlineData("W(int a, int b) { n = a; n = b; } W() : this(n, Next()) { n = 1; n = 2; }")]   // out of line
    public void Member_ThatPrintsAsOneExpression_FailsLoud(string member)
    {
        var ex = Assert.Throws<TranspileException>(() => Emitted(member, ".h"));
        Assert.Contains("an order C++ does not promise", ex.Message);
    }

    [Theory]
    [InlineData("static int One() => Use(n, Next());", "static int One() { auto __t0 = n; auto&& __t1 = Next(); return Use(__t0, __t1); }")]
    [InlineData("static int One() { return Use(n, Next()); }", "static int One() { auto __t0 = n; auto&& __t1 = Next(); return Use(__t0, __t1); }")]
    // a void body's expression is a statement, not a value to return
    [InlineData("static void One() => Use(n, Next());", "static void One() { auto __t0 = n; auto&& __t1 = Next(); Use(__t0, __t1); return; }")]
    [InlineData("static void One() => n = Use(n, Next());", "static void One() { auto __t0 = n; auto&& __t1 = Next(); n = Use(__t0, __t1); return; }")]
    // a body the header defers below its class
    [InlineData("static Item? One() => new Item(Use(n, Next()));",
        "inline Item* W::One() { auto __t0 = n; auto&& __t1 = Next(); auto&& __t2 = Use(__t0, __t1); return new (::MemPoolGet<Item>()->Alloc()) Item(__t2); }")]
    // an extension's, in a block or with a `this` parameter
    [InlineData("", "static int Tick(Item i) { auto __t0 = i.v; auto&& __t1 = W::Next(); return W::Mix(__t0, __t1); }")]
    [InlineData("", "static int Tock(Item i) { auto __t0 = i.v; auto&& __t1 = W::Next(); return W::Mix(__t0, __t1); }")]
    public void OneLineBody_WhoseOperandsNeedAnOrder_PrintsAsStatements(string method, string emitted)
        => Assert.Contains(emitted, Regex.Replace(Emitted(method, ".h"), @"\s+", " "));

    [Theory]
    [InlineData("static int Calm(Item i) { return W::Mix(W::seen, W::Dbl(i.v)); }")]
    [InlineData("static int Still(Item i) { return W::Mix(W::seen, W::Dbl(i.v)); }")]
    [InlineData("static int op_Implicit__Gauge_int(Gauge g) { return W::Mix(W::seen, W::Dbl(g.v)); }")]
    public void OneLineBody_BesideAQuietCall_StaysFolded(string emitted)
        => Assert.Contains(emitted, Emitted("", ".h"));

    [Fact]
    public void CoalescingStore_ReachesItsTargetLikeAStore()
        => Assert.Contains("i++, p->next ? p->next : (p->next = Fresh(1))", Body("for (int i = 0; i < 1; i++, p.next ??= Fresh(1)) { }"));

    [Fact]
    public void Place_ThroughObjectsHeldByValue_ReadsNothing()
        => Assert.Contains("h.kept.v = Next()", Body("Holder h = new Holder(); for (int i = 0; i < 1; i++, h.kept.v = Next()) { }"));

    private string Async(string members) => _transpiler.Transpile("""
        using System.Threading.Tasks;
        using MinuteOS;
        [ByVal] public class C
        {
            static uint n;
            static uint[] cells;
            uint total;
            C? peer;
            static uint Next() { return ++n; }
            static C? Pick(uint x) { return null; }
            async Task<uint> R() { await Async.DelayTicks(1); return 1; }
            async Task<uint> Add(uint a, uint b) { await Async.DelayTicks(1); return a + b; }

        """ + members + "\n}", "C.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;

    [Fact]
    public void AwaitedCompoundStore_ReadsItsTargetBeforeTheAwait()
    {
        var cpp = Async("public async Task M() { uint mine = 0; total += await R(); mine += await R(); total = mine; }");
        // a field may change while the task waits: its old value is spilled first
        Assert.Matches(@"f\.(__x\d+) = __self->total;[\s\S]*__self->total = f\.\1 \+ f\.__x\d+;", cpp);
        // a local lives in the task's own frame
        Assert.Contains("f.mine += ", cpp);
    }

    [Theory]
    [InlineData("cells[Next()] += await R();", "would run twice")]        // the target prints for the read and again for the store
    [InlineData("peer ??= await Make();", "not supported")]
    public void AwaitedCompoundStore_ThatCannotBeOrdered_FailsLoud(string statement, string why)
    {
        var ex = Assert.Throws<TranspileException>(() => Async("async Task<C?> Make() { await Async.DelayTicks(1); return null; }\n"
            + "public async Task M() { " + statement + " }"));
        Assert.Contains(why, ex.Message);
    }

    [Theory]
    [InlineData("n = await Add(n, Next());", @"auto __t0 = C::n;\s+auto&& __t1 = C::Next\(\);[^;]*Add\(&s1, __base, __t0, __t1\)")]
    // the receiver is reached before the arguments
    [InlineData("n = await Pick(Next()).Add(n, Next());",
        @"auto&& __t1 = C::Pick\(__t0\);\s+auto __t2 = C::n;\s+auto&& __t3 = C::Next\(\);[^;]*__t1->Add\(&s1, __base, __t2, __t3\)")]
    public void AwaitedCall_TakesItsReceiverAndArgumentsInOrder(string statement, string emitted)
        => Assert.Matches(emitted, Async("public async Task M() { " + statement + " }"));

    [Theory]
    [InlineData("n = (n + await R()) * 2;", @"C::n = \(f\.__x0 \+ f\.__x1\) \* 2;")]
    [InlineData("n = n - (total - await R());", @"C::n = f\.__x0 - \(f\.__x1 - f\.__x2\);")]
    // the grouping is the tree's, not the source's parentheses
    [InlineData("n = n + total * await R();", @"C::n = f\.__x0 \+ f\.__x1 \* f\.__x2;")]
    [InlineData("total -= n - await R();", @"__self->total = f\.__x0 - \(f\.__x1 - f\.__x2\);")]
    [InlineData("n = ~await R() & (n | await R());", @"C::n = ~f\.__x0 & \(f\.__x1 \| f\.__x2\);")]
    [InlineData("n = (byte)await R();", @"C::n = \(uint8_t\)f\.__x0;")]
    [InlineData("n = (byte)(n + await R());", @"C::n = \(uint8_t\)\(f\.__x0 \+ f\.__x1\);")]
    // the compiler warns about a shift inside `|` without them
    [InlineData("n = n << (int)await R() | 1;", @"C::n = \(f\.__x0 << \(int\)f\.__x1\) \| 1;")]
    [InlineData("peer = Pick(n + await R());", @"__self->peer = C::Pick\(f\.__x0 \+ f\.__x1\);")]
    [InlineData("while (n + await R() < 5) n++;", @"if \(f\.__x0 \+ f\.__x1 < 5\) \{")]
    // an operand the splitter folded is grouped by what holds it
    [InlineData("n = await R() + (n > 1 ? 2u : 3u);", @"C::n = f\.__x0 \+ \(C::n > 1 \? 2u : 3u\);")]
    [InlineData("n = await R() > 0 ? (n > 1 ? 2u : 3u) : 4u;", @"f\.\w+ = C::n > 1 \? 2u : 3u;")]
    public void AwaitedOperand_KeepsItsGrouping(string statement, string emitted)
        => Assert.Matches(emitted, Async("public async Task M() { " + statement + " }"));

    [Fact]
    public void AwaitedStore_GroupsItsTarget()
        => Assert.Contains("(f.c ? f.a : f.b) = (unsigned)__r.u.value;",
            Async("public async Task M() { uint a = 0, b = 0; bool c = n > 0; (c ? ref a : ref b) = await R(); n = a + b; }"));

    [Theory]
    [InlineData("n = n >>> (int)await R();", "C++ has no such operator")]
    [InlineData("total >>>= (int)await R();", "C++ has no such operator")]
    [InlineData("uint mine = 1; mine >>>= await I(); n = mine;", "C++ has no such operator")]
    [InlineData("System.Index i = ^(int)await R();", "C++ has no such operator")]
    [InlineData("n = await Make() is C ? 1u : 0u;", "minuteOS has no RTTI")]
    [InlineData("peer = await Make() as C;", "minuteOS has no RTTI")]
    [InlineData("peer = peer ?? await Make();", "await inside a CoalesceExpression is not supported")]
    public void AwaitedOperand_UnderAnOperatorWithNoTranslation_FailsLoud(string statement, string reason)
        => Assert.Contains(reason, Assert.Throws<TranspileException>(() => Async(
            "async Task<int> I() { await Async.DelayTicks(1); return 1; } async Task<C?> Make() { await Async.DelayTicks(1); return null; } "
            + "public async Task M() { " + statement + " }")).Message);

    [Fact]
    public void Temporary_BuiltAheadInAnArm_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Body("int r = c ? Borrow(new Item(1), Next()) : 0; n = r;"));
        Assert.Contains("a temporary built in a conditional arm", ex.Message);
    }

    [Theory]
    [InlineData("int r = Native.Use(x, Next()); n = r;", "int r = native_use(x, Next()); n = r;")]
    [InlineData("int r = Native.Use(n << Next(), 1); n = r;", "int r = native_use(n << Next(), 1); n = r;")]   // C++17 sequences a shift's operands
    [InlineData("int r = Native.Take(ref n, Next()); n = r;", "int r = native_take(n, Next()); n = r;")]       // a `ref` names a place, it reads nothing
    public void NativeCall_WhoseArgumentsNeedNoOrder_StaysFolded(string statements, string emitted)
        => Assert.Equal(emitted, Body(statements));
}
