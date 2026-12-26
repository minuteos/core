using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

// Everyday borrow flow (docs/byref.md, mechanism C).
public class BorrowFlowTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions());

    private string Cpp(string src)
        => string.Concat(_transpiler.Transpile(src, "W.cs").OutputFiles.Select(f => f.Content));

    private string Rejected(string src)
        => Assert.Throws<TranspileException>(() => Cpp(src)).Message;

    private const string Shapes = """
        [ByVal] public class Shape { public int id; public virtual int Area() { return id; } }
        [ByVal] public class Circle : Shape { public override int Area() { return 3; } }

        """;

    [Fact]
    public void VirtualCall_Borrows_WhenNoImplementationKeepsTheReceiver()
    {
        var cpp = Cpp(Shapes + "[ByVal] public class W { static int F() { Shape? s = new Circle(); return s.Area(); } }");
        Assert.Contains("Circle __own_s = Circle();", cpp);
        Assert.Contains("s->Area()", cpp);
    }

    [Fact]
    public void VirtualCall_Escapes_WhenAnyOverrideKeepsTheReceiver()
    {
        // the static type is Shape and the object a Circle, but the summary is
        // the slot's: Square's override may run for some other caller's object
        var msg = Rejected(Shapes + """
            [ByVal] public class Square : Shape { public static Shape? last; public override int Area() { last = this; return 4; } }
            [ByVal] public class W { static int F() { Shape? s = new Circle(); return s.Area(); } }
            """);
        Assert.Contains("escapes via `s`", msg);
    }

    [Fact]
    public void VirtualCall_ThroughAnOverride_JoinsTheWholeSlot()
    {
        var msg = Rejected(Shapes + """
            [ByVal] public class Square : Shape { public static Shape? last; public override int Area() { last = this; return 4; } }
            [ByVal] public class W { static int F() { Circle? s = new Circle(); return s.Area(); } }
            """);
        Assert.Contains("escapes via `s`", msg);
    }

    [Fact]
    public void AbstractSlot_Borrows_ThroughItsImplementations()
    {
        var cpp = Cpp("""
            [ByVal] public abstract class Shape { public abstract int Area(); }
            [ByVal] public class Circle : Shape { public override int Area() { return 3; } }
            [ByVal] public class W { static int F() { Shape? s = new Circle(); return s.Area(); } }
            """);
        Assert.Contains("Circle __own_s = Circle();", cpp);
    }

    [Fact]
    public void VirtualCall_PassingAnArgument_JoinsTheParameterSummary()
    {
        var msg = Rejected("""
            [ByVal] public class Item { public int v; }
            [ByVal] public class Sink { public virtual void Take(Item? i) { } }
            [ByVal] public class Keeper : Sink { Item? kept; public override void Take(Item? i) { kept = i; } }
            [ByVal] public class W { static void F(Sink? s) { Item? i = new Item(); s.Take(i); } }
            """);
        Assert.Contains("escapes via `i`", msg);
    }

    [Fact]
    public void InterfaceCall_StillEscapes()
    {
        var msg = Rejected("""
            public interface IShape { int Area(); }
            [ByVal] public class Circle : IShape { public int Area() { return 3; } }
            [ByVal] public class W { static int F(IShape? k) { Circle? c = new Circle(); return Use(c); } static int Use(IShape? s) { return s.Area(); } }
            """);
        Assert.Contains("escapes via `c`", msg);
    }

    private const string Cars = """
        using MinuteOS.Attributes;
        [ByVal] public class Engine { public int rpm; public Engine(int r) { rpm = r; } public int Rpm() { return rpm; } }
        [ByVal] public class Car
        {
            [Owned] Engine? owned;
            readonly Engine? fitted = new Engine(2);
            public Car() { owned = new Engine(1); }
            public Engine? Owned => owned;
            public Engine? Fitted() { return fitted; }
        }
        public static class Cars { public static Car? Make() { return new Car(); } }

        """;

    [Fact]
    public void BorrowedReturn_OfAHeldField_IsUsableWhereTheReceiverIs()
    {
        var cpp = Cpp(Cars + "[ByVal] public class W { static int F() { Car? c = Cars.Make(); return c.Owned.Rpm() + c.Fitted().Rpm(); } }");
        Assert.Contains("Engine* Owned() const { return owned; }", cpp);
        Assert.Contains("Engine* Fitted() { return &fitted; }", cpp);
        // the value is read before the owner is released
        Assert.Matches(@"int __ret = [^;]*;\s+Car::__release\(c\);\s+return __ret;", cpp);
    }

    [Fact]
    public void BorrowedReturn_MayNotOutliveTheReceiver()
    {
        var msg = Rejected(Cars + "[ByVal] public class W { static Engine? F() { Car? c = Cars.Make(); return c.Owned; } }");
        Assert.Contains("owned local `c`", msg);
        Assert.Contains("escapes via `c`", msg);
    }

    [Fact]
    public void BorrowedReturn_ThroughABorrowedParameter_MakesTheParameterEscape()
    {
        // Peek hands the caller part of its argument, so the argument is not caged
        var msg = Rejected(Cars + """
            [ByVal] public class W
            {
                static Engine? kept;
                static Engine? Peek(Car? c) { return c.Fitted(); }
                static void F() { Car? c = Cars.Make(); kept = Peek(c); }
            }
            """);
        Assert.Contains("escapes via `c`", msg);
    }

    // a container that may live by value: its member is embedded and holds no pool block
    private const string Vans = """
        [ByVal] public class Engine { public int rpm = 0; public int Rpm() { return rpm; } }
        [ByVal] public class Van { readonly Engine? fitted = new Engine(); public Engine? Fitted() { return fitted; } public Engine? Motor => fitted; }

        """;

    [Theory]
    [InlineData("static Engine? F() { Van v = new Van(); return v.Fitted(); }")]          // a by-value local
    [InlineData("static Engine? kept; static void F(Van v) { kept = v.Motor; }")]         // a by-value parameter
    [InlineData("static Engine? F() { return new Van().Fitted(); }")]                     // a temporary
    [InlineData("static Engine? F() { var v = new Van(); return v.Fitted(); }")]          // `var` of a value
    public void BorrowedReturn_OfAByValueReceiver_MayNotOutliveIt(string body)
    {
        // nothing tracks a by-value object's name, so its borrow is checked where it is taken
        var msg = Rejected(Vans + "[ByVal] public class W { " + body + " }");
        Assert.Contains("hands out part of the by-value", msg);
    }

    [Fact]
    public void BorrowedReturn_OfAByValueReceiver_UsedInPlace_Borrows()
    {
        var cpp = Cpp(Vans + "[ByVal] public class W { static int F() { Van v = new Van(); return v.Fitted().Rpm() + v.Motor.Rpm(); } }");
        Assert.Contains("v.Fitted()->Rpm()", cpp);
    }

    [Fact]
    public void BorrowedReturn_Discarded_IsABorrow()
    {
        var cpp = Cpp(Cars + "[ByVal] public class W { static void F() { Car? c = Cars.Make(); c.Fitted(); } }");
        Assert.Contains("c->Fitted();", cpp);
    }

    [Theory]
    [InlineData("public virtual Engine? Get() { return e; }")]                 // dispatch could run another body
    [InlineData("public Engine? Get() { System.Func<Engine?> f = () => e; return f(); }")]   // a closure outlives the call
    [InlineData("public static Engine? Of(Box? b) { return b.e; }")]            // not the receiver's own field
    public void HeldField_ReturnedAnyOtherWay_StillEscapes(string member)
    {
        var msg = Rejected($$"""
            using MinuteOS.Attributes;
            [ByVal] public class Engine { public int rpm = 0; }
            [ByVal] public class Box { readonly Engine? e = new Engine(); {{member}} }
            """);
        Assert.Contains("inline member `e` escapes", msg);
    }

    private const string Engines = """
        using System.Threading.Tasks;
        using MinuteOS;
        using MinuteOS.Attributes;
        [ByVal] public class Engine { public int rpm = 0; public void Start() { rpm = 1; } public int Rpm() { return rpm; } }
        public static class Util
        {
            public static Engine? Make() { return new Engine(); }
            public static int Sink([Owned] Engine? e) { return e.rpm; }
            public static int Peek(Engine? e) { Engine? again = e; return again.Rpm(); }
        }

        """;

    [Fact]
    public void BorrowLocal_IsASecondNameForTheSameObject()
    {
        var cpp = Cpp(Engines + "[ByVal] public class W { static int F() { Engine? e = new Engine(); Engine? g = e; g.Start(); return e.Rpm(); } }");
        Assert.Contains("Engine __own_e = Engine();", cpp);
        Assert.Contains("Engine* g = e;", cpp);
    }

    [Fact]
    public void BorrowLocal_ThatInitializesAField_IsNotAnUninitializedRead()
    {
        // the read-before-write rider follows one name; with two it stands down
        var cpp = Cpp("""
            [ByVal] public class Item { public int v; }
            [ByVal] public class W { static int F() { Item? x = new Item(); Item? g = x; g.v = 4; return x.v; } }
            """);
        Assert.Contains("Item __own_x = Item();", cpp);
    }

    [Fact]
    public void BorrowLocal_InACallee_KeepsItsParameterCaged()
    {
        var cpp = Cpp(Engines + "[ByVal] public class W { static int F() { Engine? e = new Engine(); return Util.Peek(e); } }");
        Assert.Contains("Engine __own_e = Engine();", cpp);
    }

    [Theory]
    [InlineData("kept = g;")]                  // the second name is stored
    [InlineData("g = e;")]                     // an assignment is a store, not a declaration
    [InlineData("Engine? h = g; kept = h;")]   // through a third name
    public void BorrowLocal_ThatEscapes_EscapesTheObject(string use)
    {
        var msg = Rejected(Engines + $$"""
            [ByVal] public class W { static Engine? kept; static void F() { Engine? e = new Engine(); Engine? g = e; {{use}} } }
            """);
        Assert.Contains("escapes via `e`", msg);
    }

    [Fact]
    public void BorrowLocal_DeclaredByValue_IsNotABorrow()
    {
        var msg = Rejected(Engines + "[ByVal] public class W { static int F() { Engine? e = new Engine(); Engine g = e; return g.Rpm(); } }");
        Assert.Contains("escapes via `e`", msg);
    }

    [Fact]
    public void BorrowLocal_OfAnOwner_IsReadBeforeTheRelease()
    {
        // the return names only the borrow, and the free overwrites the block
        var cpp = Cpp(Engines + "[ByVal] public class W { static int F() { Engine? e = Util.Make(); Engine? g = e; return g.Rpm(); } }");
        Assert.Matches(@"int __ret = [^;]*;\s+::MemPoolGet<Engine>\(\)->Free\(e\);\s+return __ret;", cpp);
    }

    [Fact]
    public void BorrowLocal_UsedAfterItsOwnerIsHandedOff_IsRejected()
    {
        var msg = Rejected(Engines + """
            [ByVal] public class W { static int F() { Engine? e = Util.Make(); Engine? g = e; Util.Sink(e); return g.Rpm(); } }
            """);
        Assert.Contains("carries no ownership to hand over", msg);
    }

    [Fact]
    public void RefLocal_IntoAnOwner_IsReadBeforeTheRelease()
    {
        var cpp = Cpp(Engines + "[ByVal] public class W { static int F() { Engine? e = Util.Make(); ref int r = ref e.rpm; return r; } }");
        Assert.Matches(@"int __ret = r;\s+::MemPoolGet<Engine>\(\)->Free\(e\);\s+return __ret;", cpp);
    }

    [Fact]
    public void RefLocal_UsedAfterItsOwnerIsHandedOff_IsRejected()
    {
        var msg = Rejected(Engines + """
            [ByVal] public class W { static int F() { Engine? e = Util.Make(); ref int r = ref e.rpm; Util.Sink(e); return r; } }
            """);
        Assert.Contains("carries no ownership to hand over", msg);
    }

    [Theory]
    [InlineData("static ref int F() { Engine? e = new Engine(); return ref e.rpm; }")]
    [InlineData("static ref int F() { Engine? e = new Engine(); ref int r = ref e.rpm; return ref r; }")]
    [InlineData("static ref int F() { Engine? e = new Engine(); ref int r = ref e.rpm; ref int q = ref r; return ref q; }")]
    // a callee that hands out a ref into its parameter's object lets the parameter escape
    [InlineData("static ref int Rpm(Engine? e) { return ref e.rpm; } static int F() { Engine? e = new Engine(); return Rpm(e); }")]
    [InlineData("static ref int F() { Engine? e = Util.Make(); return ref e.rpm; }")]
    [InlineData("static int F(ref int o) { ref int r = ref o; if (o > 0) { Engine? e = Util.Make(); r = ref e.rpm; } return r; }")]
    [InlineData("static ref int F([Owned] Engine? e) { return ref e.rpm; }")]
    public void Ref_IntoAnObjectTheBodyReclaims_ThatLeavesIt_IsRejected(string members)
    {
        var msg = Rejected(Engines + "[ByVal] public class W { " + members + " }");
        Assert.Contains("escapes via `e`", msg);
    }

    [Fact]
    public void Ref_IntoATemporary_IsRejected()
    {
        var msg = Rejected(Engines + """
            [ByVal] public class W
            {
                static ref int Rpm(Engine? e) { return ref e.rpm; }
                static int F() { ref int r = ref Rpm(new Engine()); return r; }
            }
            """);
        Assert.Contains("carries no ownership", msg);
    }

    [Fact]
    public void BorrowLocal_AcrossAnAwait_KeepsTheObjectInTheFrame()
    {
        // only the borrow is live across the suspension; the storage it names
        // must survive it all the same
        var cpp = Cpp(Engines + """
            [ByVal] public class W { static async Task<int> F() { Engine? e = new Engine(); Engine? g = e; await Async.DelayTicks(1); return g.Rpm(); } }
            """);
        Assert.Contains("f.__own_e = Engine();", cpp);
        Assert.Contains("&f.__own_e", cpp);
    }

    [Fact]
    public void Object_LentToAnAwaitedCallee_LivesInTheFrame()
    {
        // no local names it after the await, but the callee holds it across its own suspension
        var cpp = Cpp(Engines + """
            [ByVal] public class W
            {
                static async Task<int> Later(Engine? e) { await Async.DelayTicks(1); return e.Rpm(); }
                static async Task<int> F() { Engine? e = new Engine(); return await Later(e); }
            }
            """);
        Assert.Contains("f.__own_e = Engine();", cpp);
        Assert.Contains("Engine* e = &f.__own_e;", cpp);
    }

    [Fact]
    public void Borrow_SpilledAcrossAnAwait_KeepsItsObjectInTheFrame()
    {
        // the splitter holds `b.It()` in a frame temp while the second argument suspends
        var cpp = Cpp(Engines + """
            [ByVal] public class Box { readonly Engine? it = new Engine(); public Engine? It() { return it; } }
            [ByVal] public class W
            {
                static int Use(Engine? e, int x) { return e.Rpm() + x; }
                static async Task<int> G() { await Async.DelayTicks(1); return 2; }
                static async Task<int> F() { Box? b = new Box(); return Use(b.It(), await G()); }
            }
            """);
        Assert.Contains("f.__own_b = Box();", cpp);
    }

    [Fact]
    public void BorrowLocal_OfAHeldField_Borrows()
    {
        var cpp = Cpp(Engines + """
            [ByVal] public class Car { readonly Engine? e = new Engine(); public int Go() { Engine? g = e; g.Start(); return g.Rpm(); } }
            """);
        Assert.Contains("Engine* g = &e;", cpp);
    }

    [Fact]
    public void Temporary_PassedToABorrowingParameter_LivesForTheCall()
    {
        // no pool code in this unit: the helper alone must bring its header
        // (the default ABI include) in
        var cpp = Cpp("""
            [ByVal] public class Engine { public int rpm = 0; }
            [ByVal] public class W { static int Peek(Engine? e) { return e.rpm; } static int F() { return Peek(new Engine()); } }
            """);
        Assert.Contains("Peek(_temporary(Engine()))", cpp);
        Assert.Contains("#include <kernel/async.h>", cpp);
        Assert.DoesNotContain("MemPoolGet", cpp);
    }

    [Fact]
    public void Temporary_InAStatementBody_RendersThroughTheImplementation()
    {
        // not a one-line body: this render is the .cpp generator's, with its own oracle
        var cpp = Cpp(Engines + "[ByVal] public class W { static int F(int n) { int s = n; s += Util.Peek(new Engine()); return s; } }");
        Assert.Contains("s += Util::Peek(_temporary(Engine()));", cpp);
    }

    [Fact]
    public void Temporary_InAFieldInitializer_HasNoStatementToAwaitIn()
    {
        var cpp = Cpp(Engines + "[ByVal] public class W { int seen = Util.Peek(new Engine()); }");
        Assert.Contains("int seen = Util::Peek(_temporary(Engine()));", cpp);
    }

    [Fact]
    public void Temporary_TargetTyped_TakesTheParameterType()
    {
        var cpp = Cpp(Engines + "[ByVal] public class W { static int F() { return Util.Peek(new()); } }");
        Assert.Contains("Util::Peek(_temporary(Engine()))", cpp);
    }

    [Fact]
    public void Temporary_OfADerivedType_IsBuiltAsCreated()
    {
        var cpp = Cpp(Shapes + """
            [ByVal] public class W { static int Area(Shape? s) { return s.Area(); } static int F() { return Area(new Circle()); } }
            """);
        Assert.Contains("Area(_temporary(Circle()))", cpp);
    }

    [Fact]
    public void Temporary_ForAnOwnedParameter_IsStillAPoolBlock()
    {
        var cpp = Cpp(Engines + "[ByVal] public class W { static int F() { return Util.Sink(new Engine()); } }");
        Assert.Contains("Util::Sink(new (::MemPoolGet<Engine>()->Alloc()) Engine())", cpp);
    }

    [Theory]
    [InlineData("static Engine? kept; static int Keep(Engine? e) { kept = e; return 0; } static void F() { Keep(new Engine()); }")]   // the callee keeps it
    [InlineData("static async Task<int> Keep(Engine? e) { await Async.DelayTicks(1); return e.Rpm(); } static Task<int> F() { return Keep(new Engine()); }")]   // its activation outlives the call
    public void Temporary_TheCalleeMayOutlive_IsRejected(string members)
    {
        var msg = Rejected(Engines + $$"""
            [ByVal] public class W { {{members}} }
            """);
        Assert.Contains("carries no ownership", msg);
    }

    [Fact]
    public void Temporary_InAStatementThatAwaits_IsRejected()
    {
        // the splitter spills the earlier argument into the frame across the await
        var msg = Rejected(Engines + """
            [ByVal] public class W
            {
                static int Use(Engine? e, int x) { return e.Rpm() + x; }
                static async Task<int> G() { await Async.DelayTicks(1); return 2; }
                static async Task<int> F() { return Use(new Engine(), await G()); }
            }
            """);
        Assert.Contains("carries no ownership", msg);
    }

    private static int Count(string text, string needle)
        => System.Text.RegularExpressions.Regex.Matches(text, System.Text.RegularExpressions.Regex.Escape(needle)).Count;

    [Fact]
    public void BlockOwner_IsReleasedAtTheEndOfItsBlock()
    {
        var cpp = Cpp(Engines + """
            [ByVal] public class W { static int F(bool c) { int s = 0; if (c) { Engine? x = Util.Make(); s = x.Rpm(); } return s; } }
            """);
        Assert.Matches(@"s = x->Rpm\(\);\s+::MemPoolGet<Engine>\(\)->Free\(x\);\s+\}\s+(#line[^\n]*\s+)?return s;", cpp);
        Assert.Equal(1, Count(cpp, "Free(x)"));
    }

    [Fact]
    public void BlockOwner_InALoop_IsReleasedAtContinueBreakAndTheBodysEnd()
    {
        var cpp = Cpp(Engines + """
            [ByVal] public class W
            {
                static int F(int n)
                {
                    int s = 0;
                    for (int i = 0; i < n; i++)
                    {
                        Engine? x = Util.Make();
                        if (i == 3) continue;
                        if (i == 7) break;
                        s += x.Rpm();
                    }
                    return s;
                }
            }
            """);
        Assert.Matches(@"::MemPoolGet<Engine>\(\)->Free\(x\);\s+(#line[^\n]*\s+)?continue;", cpp);
        Assert.Matches(@"::MemPoolGet<Engine>\(\)->Free\(x\);\s+(#line[^\n]*\s+)?break;", cpp);
        Assert.Equal(3, Count(cpp, "Free(x)"));
    }

    [Fact]
    public void Return_FromInsideABlock_ReleasesEveryOwnerInScope_InnermostFirst()
    {
        var cpp = Cpp(Engines + """
            [ByVal] public class W
            {
                static int F(int n)
                {
                    Engine? o = Util.Make();
                    while (n > 0) { Engine? e = Util.Make(); if (e.Rpm() > n) return o.Rpm() + e.Rpm(); n--; }
                    return o.Rpm();
                }
            }
            """);
        Assert.Matches(@"::MemPoolGet<Engine>\(\)->Free\(e\);\s+::MemPoolGet<Engine>\(\)->Free\(o\);\s+return __ret;", cpp);
        // after the loop only the outer owner is left
        Assert.Matches(@"int __ret_2 = o->Rpm\(\);\s+::MemPoolGet<Engine>\(\)->Free\(o\);\s+return __ret_2;", cpp);
    }

    [Fact]
    public void BlockOwner_AcrossAnAwait_IsReleasedOnThatBlocksPathsOnly()
    {
        var cpp = Cpp(Engines + """
            [Exception] [ByVal] public class Fault : System.Exception { public Fault(int code) { } }
            [ByVal] public class W
            {
                static async Task<int> Child(int x) { await Async.DelayTicks(1); if (x > 3) throw new Fault(1); return x; }
                static async Task<int> F(bool c)
                {
                    int s = 0;
                    if (c) { Engine? e = Util.Make(); s = await Child(2); s += e.Rpm(); }
                    s += await Child(1);
                    return s;
                }
            }
            """);
        // the block's end, and the inline and resumed exception paths of the
        // await inside it; the await after the block owes nothing
        Assert.Equal(3, Count(cpp, "::MemPoolGet<Engine>()->Free(f.e)"));
        Assert.Contains("if (__r.u.IsException()) return _drPropagate(", cpp);
    }

    [Fact]
    public void BlockOwner_InASwitchSection_IsReleasedOnceBeforeItsBreak()
    {
        // the break releases; the block's end, right behind it, must not release again
        var cpp = Cpp(Engines + """
            [ByVal] public class W
            {
                static int F(int k)
                {
                    int s = 0;
                    switch (k) { case 1: { Engine? x = Util.Make(); s = x.Rpm(); break; } default: break; }
                    return s;
                }
            }
            """);
        Assert.Matches(@"s = x->Rpm\(\);\s+(#line[^\n]*\s+)?::MemPoolGet<Engine>\(\)->Free\(x\);\s+(#line[^\n]*\s+)?break;", cpp);
        Assert.Equal(1, Count(cpp, "Free(x)"));
    }

    [Fact]
    public void Continue_ThroughASwitch_ReleasesTheLoopBodysOwners()
    {
        var cpp = Cpp(Engines + """
            [ByVal] public class W
            {
                static int F(int n)
                {
                    int s = 0;
                    for (int i = 0; i < n; i++)
                    {
                        Engine? x = Util.Make();
                        switch (i) { case 1: continue; default: break; }
                        s += x.Rpm();
                    }
                    return s;
                }
            }
            """);
        // the continue leaves the loop body; the switch's own break leaves nothing of x's
        Assert.Matches(@"::MemPoolGet<Engine>\(\)->Free\(x\);\s+(#line[^\n]*\s+)?continue;", cpp);
        Assert.Equal(2, Count(cpp, "Free(x)"));
    }

    [Fact]
    public void BlockOwner_InASwitchThatJumpsBetweenSections_IsRejected()
    {
        // `goto case` leaves the block without passing its end
        var msg = Rejected(Engines + """
            [ByVal] public class W
            {
                static int F(int k)
                {
                    int s = 0;
                    switch (k)
                    {
                        case 1: { Engine? x = Util.Make(); s = x.Rpm(); if (s > 0) goto case 2; break; }
                        case 2: s += 1; break;
                    }
                    return s;
                }
            }
            """);
        Assert.Contains("a switch that jumps between its sections", msg);
    }

    [Fact]
    public void BlockOwner_CannotBeHandedOff()
    {
        // the sanctioned handoff reasons about a top-level statement only
        var msg = Rejected(Engines + """
            [ByVal] public class W { static void F(bool c) { if (c) { Engine? e = Util.Make(); Util.Sink(e); } } }
            """);
        Assert.Contains("carries no ownership to hand over", msg);
    }

    private const string Ctors = """
        using System.Threading.Tasks;
        using MinuteOS;
        using MinuteOS.Attributes;
        [ByVal] public class Engine { public int rpm; public Engine(int r) { rpm = r; } public int Rpm() { return rpm; } }
        public static class Factory
        {
            public static Engine? Make() { return new Engine(0); }
        }

        """;

    [Fact]
    public void Rebirth_GivesTheSiteStorageOfItsOwn_InTheLocalsScope()
    {
        // no pool code in the unit: the placement new alone brings the header in
        var cpp = Cpp("""
            [ByVal] public class Engine { public int rpm; public Engine(int r) { rpm = r; } public int Rpm() { return rpm; } }
            [ByVal] public class W { static int F() { Engine? e = new Engine(1); int a = e.Rpm(); e = new Engine(5); return a + e.Rpm(); } }
            """);
        Assert.Matches(@"alignas\(Engine\) char __own_e__1\[sizeof\(Engine\)\];\s+(#line[^\n]*\s+)?Engine __own_e = Engine\(1\);", cpp);
        Assert.Contains("e = new (__own_e__1) Engine(5);", cpp);
        Assert.Contains("#include <kernel/async.h>", cpp);
        Assert.DoesNotContain("MemPoolGet", cpp);
    }

    [Fact]
    public void Choice_BetweenSiblings_ConstructsEachArmInItsOwnStorage_AsTheDeclaredType()
    {
        var cpp = Cpp(Shapes + """
            [ByVal] public class Square : Shape { public override int Area() { return 4; } }
            [ByVal] public class W { static int F(bool c) { Shape? s = c ? new Circle() : new Square(); return s.Area(); } }
            """);
        Assert.Contains("alignas(Circle) char __own_s__1[sizeof(Circle)];", cpp);
        Assert.Contains("alignas(Square) char __own_s__2[sizeof(Square)];", cpp);
        Assert.Contains("c ? static_cast<Shape*>(new (__own_s__1) Circle()) : static_cast<Shape*>(new (__own_s__2) Square())", cpp);
    }

    [Fact]
    public void Choice_WithNull_AndALaterRebirth()
    {
        var cpp = Cpp(Ctors + """
            [ByVal] public class W { static int F(bool c) { Engine? e = c ? new Engine(1) : null; if (e == null) e = new(2); return e.Rpm(); } }
            """);
        Assert.Contains("Engine* e = c ? new (__own_e__1) Engine(1) : NULL;", cpp);
        Assert.Contains("e = new (__own_e__2) Engine(2);", cpp);
    }

    [Fact]
    public void Rebirth_InAFramedBody_ConstructsInTheFrame()
    {
        var cpp = Cpp(Ctors + """
            [ByVal] public class W
            {
                static async Task<int> F(bool c)
                {
                    Engine? e = new Engine(1);
                    await Async.DelayTicks(1);
                    if (c) e = new Engine(5);
                    await Async.DelayTicks(1);
                    return e.Rpm();
                }
            }
            """);
        Assert.Contains("Engine __own_e__1; Engine __own_e;", cpp);   // both carried in the frame struct
        Assert.Contains("f.e = new (&f.__own_e__1) Engine(5);", cpp);
        Assert.DoesNotContain("alignas", cpp);
    }

    [Fact]
    public void Rebirth_InALoop_ReusesItsStorage()
    {
        var cpp = Cpp(Ctors + """
            [ByVal] public class W { static int F(int n) { Engine? e = new Engine(0); for (int i = 0; i < n; i++) { e = new Engine(e.Rpm() + i); } return e.Rpm(); } }
            """);
        Assert.Matches(@"auto&& __t0 = e->Rpm\(\);\s+(#[^\n]*\n)?\s*auto&& __t1 = __t0 \+ i;\s+(#[^\n]*\n)?\s*e = new \(__own_e__1\) Engine\(__t1\);", cpp);
    }

    [Fact]
    public void Rebirth_InALoop_WithABorrowLocal_IsRejected()
    {
        // the borrow would name the rebuilt object, where C# keeps the old one
        var msg = Rejected(Ctors + """
            [ByVal] public class W
            {
                static int F(int n)
                {
                    Engine? e = new Engine(0);
                    int s = 0;
                    for (int i = 0; i < n; i++) { Engine? old = e; e = new Engine(i); s += old.Rpm(); }
                    return s;
                }
            }
            """);
        Assert.Contains("inside a loop while a borrow local may still name", msg);
    }

    [Fact]
    public void Rebirth_OfABorrowLocal_GivesItAnObjectOfItsOwn()
    {
        var cpp = Cpp(Ctors + """
            [ByVal] public class W { static int F() { Engine? e = new Engine(1); Engine? g = e; g = new Engine(2); return e.Rpm() + g.Rpm(); } }
            """);
        Assert.Contains("g = new (__own_g__1) Engine(2);", cpp);
    }

    [Fact]
    public void Rebirth_TakesTheLocalOutOfTheUninitializedReadCheck()
    {
        // the check knows one object per local: `rpm` here is read from the second, which sets it
        var cpp = Cpp("""
            [ByVal] public class Blank { public int rpm; public Blank() { } public Blank(int r) { rpm = r; } }
            [ByVal] public class W { static int F() { Blank? e = new Blank(); e = new Blank(5); return e.rpm; } }
            """);
        Assert.Contains("e = new (__own_e__1) Blank(5);", cpp);
    }

    [Theory]
    [InlineData("static async Task<int> G() { await Async.DelayTicks(1); return 2; } static async Task<int> F() { Engine? e = null; e = new Engine(await G()); return e.Rpm(); }",
        "awaits while constructing")]
    [InlineData("static int F(int n) { Engine? e = new Engine(0); again: e = new Engine(n); if (--n > 0) goto again; return e.Rpm(); }",
        "goto-carrying body")]
    [InlineData("static Engine? kept; static void F() { Engine? e = new Engine(1); e = new Engine(2); kept = e; }", "escapes via `e`")]
    [InlineData("static void F() { Engine? e = Factory.Make(); e = new Engine(2); }", "an owner cannot be rebound")]
    [InlineData("static int Sink([Owned] Engine? owned) { owned = new Engine(1); return owned.rpm; }", "an owner cannot be rebound")]
    [InlineData("static void F(Engine? p) { p = new Engine(2); }", "carries no ownership")]   // a parameter has no storage to give
    [InlineData("static void F(Engine? m) { Engine? e = new Engine(1); e = m ?? new Engine(2); }", "escapes via `e`")]
    public void Rebirth_ThatIsNotSound_IsRejected(string body, string expected)
    {
        var msg = Rejected(Ctors + "[ByVal] public class W { " + body + " }");
        Assert.Contains(expected, msg);
    }
}
