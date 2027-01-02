using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

// Tier-1 slice 1a (docs/memory.md): the producer half of sync return-transfer.
// An [Owned] method that returns a `new` pool-allocates and hands the caller an
// owner; a pass-through return transfers that ownership onward. Receiving the
// owned value into a scope that must release it fails loud until slice 1b emits
// the release placement - sound, never a silent leak.
public class OwnedTransferTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions());

    // A trivial [Owned] producer emits header-inline, so search every output.
    private string Cpp(string src)
        => string.Concat(_transpiler.Transpile(src, "W.cs").OutputFiles.Select(f => f.Content));

    private const string Makers = "using MinuteOS.Attributes; public class Seg { public uint n; public Seg(uint n) { this.n = n; } } "
        + "public class Hold { public static Seg? kept; } public abstract class Maker { [Owned] public abstract Seg Make(); } public interface IMake { [Owned] Seg Make(); } ";

    [Theory]
    [InlineData("public class M : Maker { public override Seg Make() { return Hold.kept; } }")]
    [InlineData("public class Mid : Maker { public override Seg Make() { return new Seg(1); } } public class M : Mid { public override Seg Make() { return Hold.kept; } }")]
    [InlineData("public class M : IMake { public Seg Make() { return Hold.kept; } }")]
    [InlineData("public class M : IMake { Seg IMake.Make() { return Hold.kept; } }")]
    [InlineData("public class Mid : IMake { public virtual Seg Make() { return new Seg(1); } } public class M : Mid { public override Seg Make() { return Hold.kept; } }")]
    public void AnOverrideOfAProducer_IsHeldToItsReturns_MarkedOrNot(string type)
        => Assert.Contains("an [Owned] member must return a fresh `new Seg`", Assert.Throws<TranspileException>(() => Cpp(Makers + type)).Message);

    [Fact]
    public void AnOwnedField_SharesNoStorage()
        => Assert.Contains("[Owned] field `a` at W.cs: (0,", Assert.Throws<TranspileException>(() => Cpp(Makers
            + "[Union] public class M { [Owned] Seg a; uint raw; public M() { a = new Seg(1); } }")).Message);

    private static string Flat(string cpp) => System.Text.RegularExpressions.Regex.Replace(
        System.Text.RegularExpressions.Regex.Replace(cpp, @"#line[^\n]*\n", ""), @"\s+", " ");

    [Fact]
    public void AConstructor_TakesAnOwner_IntoItsField_OrReleasesIt()
    {
        var cpp = Flat(Cpp(Makers + "public class Box { [Owned] Seg seg; uint k; public Box([Owned] Seg s) { k = s.n; seg = s; } } "
            + "public class Peek { uint k; public Peek([Owned] Seg s, bool c) { if (c) return; k = s.n; } } "
            + "public class W { [Owned] static Box Mk() { return new Box(new Seg(1)); } }"));
        Assert.Contains("Box::Box(Seg* s) { k = s->n; seg = s; }", cpp);
        Assert.Contains("if (c) { ::MemPoolGet<Seg>()->Free(s); return; } k = s->n; ::MemPoolGet<Seg>()->Free(s); }", cpp);
        Assert.Contains("new (::MemPoolGet<Box>()->Alloc()) Box(new (::MemPoolGet<Seg>()->Alloc()) Seg(1))", cpp);
    }

    [Fact]
    public void AnEmptyBody_StillReleasesWhatItWasHanded()
    {
        var cpp = Flat(Cpp(Makers + "public class Drop { public Drop([Owned] Seg s) { } public static void Discard([Owned] Seg s) { } }"));
        Assert.Contains("Drop::Drop(Seg* s) { ::MemPoolGet<Seg>()->Free(s); }", cpp);
        Assert.Contains("void Drop::Discard(Seg* s) { ::MemPoolGet<Seg>()->Free(s); }", cpp);
        // a struct nested in a struct is defined like any other
        Assert.Contains("void Outer::Inner::Give(Seg* a) { ::MemPoolGet<Seg>()->Free(a); }", Flat(Cpp(Makers
            + "public struct Outer { public uint k; public struct Inner { public uint j; public void Give([Owned] Seg a) { } } }")));
        Assert.Contains("void Outer::In::Give(Seg* a) { ::MemPoolGet<Seg>()->Free(a); }", Flat(Cpp(Makers
            + "public struct Outer { public uint k; public class In { public uint j; public void Give([Owned] Seg a) { } } }")));
        // a native stub is the native side's to define
        Assert.DoesNotContain("NS::Give", Cpp(Makers + "public struct NS { public uint k; [CppName(\"native_give\")] public static void Give([Owned] Seg a) { } }"));
    }

    [Fact]
    public void AnOwnedCall_ThatSuspendsAmongItsArguments_GoesStraightToItsSink()
    {
        var cpp = Flat(Cpp(Makers + "public class W { [Owned] static Seg Mk(uint n) { return new Seg(n); } "
            + "static async System.Threading.Tasks.Task<uint> N() { await System.Threading.Tasks.Task.Yield(); return 1; } "
            + "static uint Sink([Owned] Seg s) { return s.n; } static uint Both(uint k, [Owned] Seg s) { return s.n + k; } "
            + "static async System.Threading.Tasks.Task<uint> F() { return Sink(Mk(await N())); } "
            + "static async System.Threading.Tasks.Task<uint> G() { return Both(await N(), Mk(1)) + await N(); } }"));
        // made in the state that hands it over: it is never held in the frame
        Assert.Contains("auto&& __t0 = W::Mk(f.__x0); return _drComplete(::MemPoolGet<__frame_W_F>(), __base, (intptr_t)(W::Sink(__t0)));", cpp);
        // and the call that takes it is made ahead of the await written after it
        Assert.Matches(@"auto&& __t0 = W::Mk\(1\); f\.__x1 = W::Both\(f\.\w+, __t0\); \{ __async_res_t __r", cpp);
    }

    [Fact]
    public void AReturn_WhoseValueAwaits_ReleasesWhatTheBodyHolds()
    {
        const string t = "System.Threading.Tasks.Task";
        var cpp = Flat(Cpp(Makers + "public class W { [Owned] static Seg Mk() { return new Seg(1); } "
            + $"static async {t}<uint> N() {{ await {t}.Yield(); return 3; }} static uint Two(uint a, uint b) {{ return a + b; }} "
            + $"static async {t}<uint> A([Owned] Seg s) {{ return (await N()); }} "
            + $"static async {t}<uint> B() {{ Seg? x = Mk(); return Two(await N(), x.n); }} "
            + $"static async {t}<uint> C(uint k) {{ return Two(await N(), k); }} }}"));
        Assert.Contains("::MemPoolGet<Seg>()->Free(f.s); return _drComplete(::MemPoolGet<__frame_W_A>(), __base, (intptr_t)(f.__x0));", cpp);
        // the value reads the owner: it is taken before the release
        Assert.Contains("intptr_t __ret = (intptr_t)(W::Two(f.__x0, f.x->n)); ::MemPoolGet<Seg>()->Free(f.x); "
            + "return _drComplete(::MemPoolGet<__frame_W_B>(), __base, __ret);", cpp);
        // with nothing held, the exit is what it was
        Assert.Contains("return _drComplete(::MemPoolGet<__frame_W_C>(), __base, (intptr_t)(W::Two(f.__x0, f.k)));", cpp);
    }

    [Fact]
    public void AProducer_HandsBack_AnOwnerItHolds()
    {
        var cpp = Flat(Cpp(Makers + "public class W { [Owned] static Seg Mk() { return new Seg(1); } "
            + "[Owned] static Seg Two(bool c) { Seg? a = Mk(); Seg? b = Mk(); if (c) return a; b.n = 2; return b; } "
            + "[Owned] static Seg Pass([Owned] Seg s) { s.n = 5; return s; } "
            + "static Seg? Get() { Seg? s = Mk(); s.n = 1; return s; } static uint F() { Seg? x = Get(); return x.n; } }"));
        // the exit that hands one back releases the other
        Assert.Contains("if (c) { ::MemPoolGet<Seg>()->Free(b); return a; } b->n = 2; ::MemPoolGet<Seg>()->Free(a); return b; }", cpp);
        Assert.Contains("Seg* W::Pass(Seg* s) { s->n = 5; return s; }", cpp);
        // a member that hands back its receipt is a producer by inference: its caller releases
        Assert.Contains("Seg* x = Get(); { unsigned __ret = x->n; ::MemPoolGet<Seg>()->Free(x); return __ret; } }", cpp);
    }

    [Theory]
    [InlineData("public class W { [Owned] static Seg Mk() { return new Seg(1); } [Owned] static Seg Bad(bool c) { Seg? a = Mk(); if (c) return a; Hold.kept = a; return Mk(); } }",
        "owned local `a` at W.cs: (0,")]
    [InlineData("public class W { [Owned] static Seg Mk() { return new Seg(1); } [Owned] static Seg Bad() { Seg? a = Mk(); Seg? t = a; return t; } }", "[Owned] `Bad` returns `t`")]
    [InlineData("public class W { [Owned] static Seg Bad(Seg s) { return s; } }", "[Owned] `Bad` returns `s`")]
    [InlineData("public class Base { public Base(Seg? s) { } } public class Box : Base { public Box([Owned] Seg s) : base(s) { } }", "is named in the constructor's initializer")]
    [InlineData("public class W { [Owned] static Seg Mk() { return new Seg(1); } static uint Peek([Owned] Seg a, Seg? b) { return b.n; } "
        + "static void Bad() { Seg? x = Mk(); Peek(x, x); } }", "carries no ownership to hand over")]
    [InlineData("public class W { [Owned] static Seg Mk(uint n) { return new Seg(n); } static async System.Threading.Tasks.Task<uint> N() { await System.Threading.Tasks.Task.Yield(); return 1; } "
        + "static async System.Threading.Tasks.Task<uint> Bad() { Seg? x = Mk(await N()); return x.n; } }", "suspends among its arguments")]
    [InlineData("public class W { [Owned] static Seg Mk(uint n) { return new Seg(n); } static async System.Threading.Tasks.Task<uint> N() { await System.Threading.Tasks.Task.Yield(); return 1; } "
        + "static uint Look(Seg? s) { return s.n; } static async System.Threading.Tasks.Task<uint> Bad() { return Look((Mk(await N()))); } }", "suspends among its arguments")]
    [InlineData("public class W { [Owned] static Seg Mk(uint n) { return new Seg(n); } static async System.Threading.Tasks.Task<uint> N() { await System.Threading.Tasks.Task.Yield(); return 1; } "
        + "static uint Both([Owned] Seg s, uint k) { return s.n + k; } static async System.Threading.Tasks.Task<uint> Bad() { return Both(Mk(1), await N()); } }",
        "hands over an owner ahead of a suspension in the same statement")]
    [InlineData("public class W { [Owned] static Seg Mk(uint n) { return new Seg(n); } static async System.Threading.Tasks.Task<uint> N() { await System.Threading.Tasks.Task.Yield(); return 1; } "
        + "static uint Both([Owned] Seg s, uint k) { return s.n + k; } static async System.Threading.Tasks.Task<uint> Bad() { return Both(Mk(await N()), await N()); } }",
        "hands over an owner ahead of a suspension in the same statement")]
    [InlineData("public struct O { public uint k; [Operator(\"<<\")] public static void Shl(O o, [Owned] Seg a) { } }", "needs a non-virtual ordinary method or a constructor")]
    [InlineData("public class Box { [Owned] Seg seg; public Box([Owned] Seg s) { seg = s; s.n = 1; } }", "[Owned] field `seg` is assigned `s`")]
    [InlineData("public class W { [Owned] static Seg Mk() { return new Seg(1); } static uint Both([Owned] Seg a, [Owned] Seg b) { return a.n + b.n; } "
        + "static void Bad() { Seg? x = Mk(); Both(x, x); } }", "carries no ownership to hand over")]
    public void AnOwner_IsHandedOn_OnlyWhereItIsLetGo(string src, string why)
        => Assert.Contains(why, Assert.Throws<TranspileException>(() => Cpp(Makers + src)).Message);

    [Fact]
    public void AReceiver_HandsOverNoOwner()
        => Assert.Contains("[Owned] parameter `s` at W.cs: (0,", Assert.Throws<TranspileException>(() => Cpp(Makers
            + "public static class Ext { public static uint Eat([Owned] this Seg? s) { return 1; } }")).Message);

    [Fact]
    public void AnAccessor_HandsOverNoOwner()
        => Assert.Contains("has an [Owned] accessor", Assert.Throws<TranspileException>(() => Cpp(Makers
            + "public class M { public Seg Fresh { [Owned] get { return new Seg(1); } } }")).Message);

    [Fact]
    public void AConstructor_BuildsItsOwnOwnedField_NotAnothers()
        => Assert.Contains("outside its one top-level constructor assignment", Assert.Throws<TranspileException>(() => Cpp(Makers
            + "public class Box { [Owned] Seg seg; public Box(Box other) { seg = new Seg(1); other.seg = new Seg(2); } }")).Message);

    [Fact]
    public void AnOverrideOfAProducer_IsAProducerToItsOwnCallers()
        => Assert.Contains("::MemPoolGet<Seg>()->Free(s);", Cpp(Makers + "public class M : Maker { public override Seg Make() { return new Seg(2); } } "
            + "public class W { static uint F(M m) { Seg s = m.Make(); return s.n; } }"));

    [Theory]
    [InlineData("public class Plain { public virtual Seg? Make() { return Hold.kept; } } public class M : Plain { [Owned] public override Seg? Make() { return new Seg(2); } }", "hands over an owner and `Plain.Make()`")]
    [InlineData("public interface IPlain { Seg? Make(); } public class M : IPlain { [Owned] public Seg? Make() { return new Seg(2); } }", "hands over an owner and `IPlain.Make()`")]
    [InlineData("public class Plain { public virtual Seg Make() { return Hold.kept; } } public class M : Plain, IMake { public override Seg Make() { return new Seg(2); } }", "hands over an owner and `Plain.Make()`")]
    [InlineData("public class DSeg : Seg { public DSeg(uint n) : base(n) { } } public class M : Maker { public override DSeg Make() { return new DSeg(2); } }", "or not one of the same type")]
    public void AnOverride_AddsNoPinItsDeclarationLacks(string types, string why)
        => Assert.Contains(why, Assert.Throws<TranspileException>(() => Cpp(Makers + types)).Message);

    [Fact]
    public void AMemberAnotherDeclarationNames_IsNotInferredAProducer()
        => Assert.Contains("flows into a pointer (T?) target that carries no ownership", Assert.Throws<TranspileException>(() => Cpp(Makers
            + "public interface IPlain { Seg? Make(); } public class M : IPlain { public Seg? Make() { return new Seg(1); } }")).Message);

    [Fact]
    public void AMemberABaseClassLendsToAStructuralInterface_IsAProducerByItsOwnMark()
        => Assert.Contains("`Base.Make()` implements [Owned] `IShape.Make()` for `M`", Assert.Throws<TranspileException>(() => Cpp(Makers
            + "[Structural] public interface IShape { [Owned] Seg Make(); } public class Base { public Seg Make() { return Hold.kept; } } public class M : Base, IShape { }")).Message);

    [Fact]
    public void OwnedMethod_ReturningNew_PoolAllocates()
    {
        var cpp = Cpp("""
            using MinuteOS.Attributes;
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class W { [Owned] static Node? Make() { return new Node(); } }
            """);
        Assert.Contains("new (::MemPoolGet<Node>()->Alloc()) Node()", cpp);
    }

    [Fact]
    public void OwnedMethod_ReturningNewWithArgs_PoolAllocatesWithArgs()
    {
        var cpp = Cpp("""
            using MinuteOS.Attributes;
            [ByVal] public class Node { public Node(int v) {} }
            [ByVal] public class W { [Owned] static Node? Make(int x) { return new Node(x); } }
            """);
        Assert.Contains("new (::MemPoolGet<Node>()->Alloc()) Node(x)", cpp);
    }

    [Fact]
    public void OwnedMethod_ExpressionBodiedNew_PoolAllocates()
    {
        var cpp = Cpp("""
            using MinuteOS.Attributes;
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class W { [Owned] static Node? Make() => new Node(); }
            """);
        Assert.Contains("new (::MemPoolGet<Node>()->Alloc()) Node()", cpp);
    }

    [Fact]
    public void OwnedMethod_ReturningTargetTypedNew_PoolAllocates()
    {
        var cpp = Cpp("""
            using MinuteOS.Attributes;
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class W { [Owned] static Node? Make() { return new(); } }
            """);
        Assert.Contains("new (::MemPoolGet<Node>()->Alloc()) Node()", cpp);
    }

    [Fact]
    public void OwnedMethod_PassThroughReturn_TransfersWithoutFailing()
    {
        // Returning another [Owned] call's result directly forwards ownership - no
        // local release obligation, so it transfers rather than failing loud.
        var cpp = Cpp("""
            using MinuteOS.Attributes;
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                [Owned] static Node? Wrap() { return Make(); } }
            """);
        Assert.Contains("return Make();", cpp);
    }

    [Fact]
    public void UnpinnedProducer_IsInferred_NoAttributeNeeded()
    {
        // Slice 5: every return is a fresh exact-type `new`, so the method IS a
        // producer - inferred, no [Owned] pin - and its consumer places the
        // release like any other receipt.
        var cpp = Cpp("""
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class W {
                static Node? Make() { return new Node(); }
                static int F() { Node? n = Make(); return n.V; } }
            """);
        Assert.Contains("new (::MemPoolGet<Node>()->Alloc()) Node()", cpp);
        Assert.Contains("::MemPoolGet<Node>()->Free(n);", cpp);
    }

    [Fact]
    public void InferredProducer_ChainsThroughUnpinnedForwarder()
    {
        var cpp = Cpp("""
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class W {
                static Node? Make() { return new Node(); }
                static Node? Wrap() { return Make(); }
                static int F() { Node? n = Wrap(); return n.V; } }
            """);
        Assert.Contains("return Make();", cpp);
        Assert.Contains("::MemPoolGet<Node>()->Free(n);", cpp);
    }

    [Fact]
    public void InferredProducer_FeedsOwnedParamAndOwnedField()
    {
        // The inferred producer is a first-class owned source everywhere the
        // pinned one is: [Owned]-param arguments and ctor field assignments.
        var cpp = Cpp("""
            using MinuteOS.Attributes;
            [ByVal] public class Node { public int V = 0; }
            public static class H {
                public static void Push([Owned] Node? n) { n.V = 1; }
                public static Node? Make() { return new Node(); } }
            [ByVal] public class Msg {
                [Owned] public Node? payload;
                public Msg() { payload = H.Make(); } }
            [ByVal] public class W {
                [Owned] static Msg? MakeMsg() { return new Msg(); }
                static void F() { H.Push(H.Make()); } }
            """);
        Assert.Contains("payload = H::Make()", cpp);
        Assert.Contains("H::Push(__t0)", cpp);
    }

    [Fact]
    public void UnpinnedRecursion_IsNotInferred_FailsLoud()
    {
        // A cycle is pessimistically not a producer - recursion keeps the
        // explicit pin, so inference never guesses ownership into a loop.
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class W { static Node? Make(int n) { if (n == 0) return new Node(); return Make(n - 1); } }
            """));
        Assert.Contains("docs/memory.md", ex.Message);
    }

    [Fact]
    public void PinnedRecursion_Works()
    {
        // The pin breaks the cycle: the recursive return forwards an [Owned]
        // call of the same type, satisfying the producer contract.
        var cpp = Cpp("""
            using MinuteOS.Attributes;
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class W {
                [Owned] static Node? Make(int n) { if (n == 0) return new Node(); return Make(n - 1); }
                static int F() { Node? p = Make(3); return p.V; } }
            """);
        Assert.Contains("new (::MemPoolGet<Node>()->Alloc()) Node()", cpp);
        Assert.Contains("::MemPoolGet<Node>()->Free(p);", cpp);
    }

    [Fact]
    public void BorrowReturner_IsNotAProducer_CallStaysPlain()
    {
        // `return null` disqualifies inference; the method stays a plain
        // borrow-shaped call - no receipt, no release.
        var cpp = Cpp("""
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class W {
                static Node? Find() { return null; }
                static int F() { Node? n = Find(); return n == null ? 0 : 1; } }
            """);
        Assert.DoesNotContain("MemPoolGet", cpp);
    }

    [Fact]
    public void OwnedResult_PassedAsArgument_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            using MinuteOS.Attributes;
            [ByVal] public class Node { public int V = 0; }
            public static class H { public static void U(Node? x) {} }
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                static void F() { H.U(Make()); } }
            """));
        Assert.Contains("release", ex.Message);
    }

    // ---- slice 1b: the consumer's placed release ----

    private const string MakeNode = """
        using MinuteOS.Attributes;
        [ByVal] public class Node { public int V = 0; }
        """;

    [Fact]
    public void Consumer_ReturnReadingOwner_HoistsValueThenFrees()
    {
        // Free overwrites the block's first word (the freelist link), so the
        // return value must be computed before the release lands.
        var cpp = Cpp(MakeNode + """
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                static int F() { Node? n = Make(); n.V = 1; return n.V; } }
            """);
        Assert.Contains("::MemPoolGet<Node>()->Free(n);", cpp);
        int hoist = cpp.IndexOf("int __ret = ");
        int free = cpp.IndexOf("::MemPoolGet<Node>()->Free(n);");
        int ret = cpp.IndexOf("return __ret;");
        Assert.True(0 <= hoist && hoist < free && free < ret, cpp);
    }

    [Fact]
    public void Consumer_VoidBody_FreesAtFallOff()
    {
        var cpp = Cpp(MakeNode + """
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                static void F() { Node? n = Make(); n.V = 1; } }
            """);
        Assert.Contains("::MemPoolGet<Node>()->Free(n);", cpp);
    }

    [Fact]
    public void Consumer_ReturnBeforeReceipt_DoesNotFree()
    {
        // An exit before the receipt owns nothing; only the exits after it free.
        var cpp = Cpp(MakeNode + """
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                static int F(int c) { if (c == 0) return 0; Node? n = Make(); return n.V; } }
            """);
        Assert.Equal(1, cpp.Split("::MemPoolGet<Node>()->Free(n);").Length - 1);
    }

    [Fact]
    public void Consumer_EveryExitFrees()
    {
        // A return in an arm and the final return are both exits; each frees.
        var cpp = Cpp(MakeNode + """
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                static int F(int c) { Node? n = Make(); n.V = c; if (c > 0) return n.V; return 0; } }
            """);
        Assert.Equal(2, cpp.Split("::MemPoolGet<Node>()->Free(n);").Length - 1);
    }

    [Fact]
    public void Consumer_ReturnInSwitchSection_HoistIsBraced()
    {
        // The hoisted `__ret` is a declaration; a later `case` label jumping
        // over its initialization is ill-formed C++, so the hoist+free+return
        // sequence gets its own braces.
        var cpp = Cpp(MakeNode + """
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                static int F(int c) { Node? n = Make(); switch (c) { case 1: return n.V; case 2: return 7; } return 0; } }
            """);
        Assert.Matches(@"case 1:\s*\{\s*int __ret = n->V;\s*::MemPoolGet<Node>\(\)->Free\(n\);\s*return __ret;\s*\}", cpp);
    }

    [Fact]
    public void Consumer_DeclaredInASwitchSection_IsFreedOnEveryWayOut()
    {
        var cpp = Cpp(MakeNode + """
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                static int F(int c) { switch (c) { case 1: Node? n = Make(); if (n.V > 2) break; return n.V; case 2: return 7; } return 0; } }
            """);
        Assert.Matches(@"case 1:\s*\{[\s\S]*Free\(n\);\s*break;[\s\S]*int __ret = n->V;\s*::MemPoolGet<Node>\(\)->Free\(n\);\s*return __ret;\s*\}\s*\}\s*case 2:", cpp);
        Assert.Equal(2, cpp.Split("->Free(n);").Length - 1);
    }

    [Fact]
    public void Consumer_MultipleOwners_AllFreedAtExit()
    {
        var cpp = Cpp(MakeNode + """
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                static int F() { Node? a = Make(); a.V = 1; Node? b = Make(); b.V = 2; return a.V + b.V; } }
            """);
        Assert.Contains("::MemPoolGet<Node>()->Free(a);", cpp);
        Assert.Contains("::MemPoolGet<Node>()->Free(b);", cpp);
    }

    [Fact]
    public void Consumer_BorrowLocalOfTheOwner_IsReadBeforeTheRelease()
    {
        // a second name for the owner's object (docs/byref.md): the release
        // still has one owner, and the return's read is hoisted ahead of it
        var cpp = Cpp(MakeNode + """
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                static int F() { Node? n = Make(); Node? m = n; return m.V; } }
            """);
        Assert.Matches(@"int __ret = m->V;\s+::MemPoolGet<Node>\(\)->Free\(n\);\s+return __ret;", cpp);
    }

    [Fact]
    public void Consumer_InNestedScope_ReleasesOnTheBlocksExits()
    {
        // block-scoped owners (docs/byref.md): the return inside the block
        // frees it; the return after the block does not
        var cpp = Cpp(MakeNode + """
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                static int F(int c) { if (c > 0) { Node? n = Make(); return n.V; } return 0; } }
            """);
        Assert.Matches(@"int __ret = n->V;\s+::MemPoolGet<Node>\(\)->Free\(n\);\s+return __ret;", cpp);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(cpp, @"Free\(n\)"));
    }

    [Fact]
    public void Consumer_InAsyncBody_OwnerLastReadBeforeAwait_StillFramedAndFreed()
    {
        // The release at the exit is itself a use, so an owner whose last source
        // read precedes the await must still be frame-resident - the free reads
        // it after the suspension.
        var cpp = Cpp("""
            using MinuteOS.Attributes;
            using System.Threading.Tasks;
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                async Task<int> X() { return 1; }
                public async Task<int> M() { Node? n = Make(); int r = n.V; await X(); return r; } }
            """);
        Assert.Contains("::MemPoolGet<Node>()->Free(f.n);", cpp);
    }

    [Fact]
    public void Consumer_DeclaredTypeMismatch_FailsLoud()
    {
        // The declared type names the release pool; a base-typed local over a
        // derived producer would free through the wrong size class.
        var ex = Assert.Throws<TranspileException>(() => Cpp(MakeNode + """
            [ByVal] public class Derived : Node { public int W2 = 0; }
            [ByVal] public class W {
                [Owned] static Derived? Make() { return new Derived(); }
                static int F() { Node? n = Make(); return n.V; } }
            """));
        Assert.Contains("match exactly", ex.Message);
    }

    // ---- slice 2: the async consumer - the release rides every frame exit ----

    private const string AsyncScaffold = """
        using System.Threading.Tasks;
        using MinuteOS;
        using MinuteOS.Attributes;
        [Exception] [ByVal] public class Fault : System.Exception { public Fault(int code) { } }
        [ByVal] public class Node { public int V = 0; }
        """;

    [Fact]
    public void AsyncConsumer_ReturnAfterAwait_FreesFramedOwnerOnEveryExit()
    {
        // The owner crosses a suspension (framed, `f.n`); the release lands on the
        // return (value hoisted first - Free clobbers the block's first word) AND
        // on both exception-propagate paths of the throwing await.
        var cpp = Cpp(AsyncScaffold + """
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                async Task<int> Risky(int x) { await Async.DelayTicks(1); if (x < 0) throw new Fault(x); return x; }
                public async Task<int> M() { Node? n = Make(); n.V = 1; int v = await Risky(2); return n.V + v; } }
            """);
        Assert.Contains("::MemPoolGet<Node>()->Free(f.n);", cpp);
        Assert.Contains(
            "if (__r.u.IsException()) { ::MemPoolGet<Node>()->Free(f.n); "
            + "return _drPropagate(::MemPoolGet<__frame_W_M>(), __base, __r.p); }", cpp);
        Assert.Contains(
            "if (_ASYNC_RES_IS_EXCEPTION(__in)) { ::MemPoolGet<Node>()->Free(f.n); "
            + "return _drPropagate(::MemPoolGet<__frame_W_M>(), __base, __in); }", cpp);
        int hoist = cpp.IndexOf("intptr_t __ret = ");
        int free = cpp.IndexOf("::MemPoolGet<Node>()->Free(f.n);", hoist);
        int complete = cpp.IndexOf("return _drComplete(::MemPoolGet<__frame_W_M>(), __base, __ret);");
        Assert.True(0 <= hoist && hoist < free && free < complete, cpp);
    }

    [Fact]
    public void AsyncConsumer_ThrowAfterReceipt_FreesBeforeDrThrow()
    {
        var cpp = Cpp(AsyncScaffold + """
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                public async Task<int> M() { Node? n = Make(); n.V = 1; await Async.DelayTicks(1);
                    if (n.V > 0) throw new Fault(n.V); return 0; } }
            """);
        int free = cpp.IndexOf("::MemPoolGet<Node>()->Free(f.n);");
        int thr = cpp.IndexOf("return _drThrow(::MemPoolGet<__frame_W_M>()");
        Assert.True(0 <= free && free < thr, cpp);
    }

    [Fact]
    public void AsyncConsumer_AwaitBeforeReceipt_ThatPathDoesNotFree()
    {
        // The first await precedes the receipt - its propagate exits own nothing;
        // only the second await's paths free.
        var cpp = Cpp(AsyncScaffold + """
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                async Task<int> Risky(int x) { await Async.DelayTicks(1); if (x < 0) throw new Fault(x); return x; }
                public async Task<int> M() { int v = await Risky(1); Node? n = Make(); n.V = v;
                    await Risky(2); return n.V; } }
            """);
        Assert.Contains("if (__r.u.IsException()) return _drPropagate(::MemPoolGet<__frame_W_M>(), __base, __r.p);", cpp);
        Assert.Contains("if (__r.u.IsException()) { ::MemPoolGet<Node>()->Free(f.n); return _drPropagate(::MemPoolGet<__frame_W_M>(), __base, __r.p); }", cpp);
    }

    [Fact]
    public void AsyncConsumer_VoidFallOff_FreesBeforeComplete()
    {
        var cpp = Cpp(AsyncScaffold + """
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                public async Task M() { Node? n = Make(); n.V = 1; await Async.DelayTicks(1); n.V = 2; } }
            """);
        int free = cpp.IndexOf("::MemPoolGet<Node>()->Free(f.n);");
        int complete = cpp.IndexOf("return _drComplete(::MemPoolGet<__frame_W_M>(), __base, 0);");
        Assert.True(0 <= free && free < complete, cpp);
    }

    [Fact]
    public void AsyncConsumer_ReturnAwait_FreesOnBothCompletionPaths()
    {
        // `return await X()` completes inline or on resume; the owner frees on both.
        var cpp = Cpp(AsyncScaffold + """
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                async Task<int> Risky(int x) { await Async.DelayTicks(1); if (x < 0) throw new Fault(x); return x; }
                public async Task<int> M() { Node? n = Make(); n.V = 1; return await Risky(n.V); } }
            """);
        Assert.True(cpp.Split("::MemPoolGet<Node>()->Free(f.n);").Length - 1 >= 2, cpp);
    }

    [Fact]
    public void WorkerConsumer_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(AsyncScaffold + """
            [ByVal] public class W {
                [Owned] static Node? Make() { return new Node(); }
                [Worker] public async Task<int> M() { Node? n = Make(); int v = n.V;
                    await Async.DelayTicks(1); return v; } }
            """));
        Assert.Contains("not yet supported", ex.Message);
    }

    // ---- slice 3: field ownership - the container's teardown frees its fields ----

    private const string MsgScaffold = """
        using MinuteOS.Attributes;
        [ByVal] public class Node { public int V = 0; }
        [ByVal] public class Msg {
            [Owned] public Node? payload;
            public int T = 0;
            public Msg() { payload = new Node(); payload.V = 1; } }
        """;

    [Fact]
    public void OwnedField_CtorNewAssignment_PoolAllocates()
    {
        var cpp = Cpp(MsgScaffold + """
            [ByVal] public class W {
                [Owned] static Msg? MakeMsg() { return new Msg(); } }
            """);
        Assert.Contains("payload = new (::MemPoolGet<Node>()->Alloc()) Node()", cpp);
    }

    [Fact]
    public void OwnedField_CtorProducerAssignment_Transfers()
    {
        var cpp = Cpp("""
            using MinuteOS.Attributes;
            [ByVal] public class Node { public int V = 0; }
            public static class H { [Owned] public static Node? Make() { return new Node(); } }
            [ByVal] public class Msg {
                [Owned] public Node? payload;
                public Msg() { payload = H.Make(); } }
            [ByVal] public class W { [Owned] static Msg? MakeMsg() { return new Msg(); } }
            """);
        Assert.Contains("payload = H::Make()", cpp);
    }

    [Fact]
    public void OwnedField_ConsumerRelease_FreesFieldThenContainer()
    {
        // The class releases its own members (its fields are private to a
        // consumer): the consumer's exit is ONE call, __release drops the
        // members and then returns the container's block - after which
        // p->payload would be unreachable.
        var cpp = Cpp(MsgScaffold + """
            [ByVal] public class W {
                [Owned] static Msg? MakeMsg() { return new Msg(); }
                static int F() { Msg? m = MakeMsg(); return m.T; } }
            """);
        Assert.Contains("static void __drop(Msg* p);", cpp);
        Assert.Contains("static void __release(Msg* p) { __drop(p); ::MemPoolGet<Msg>()->Free(p); }", cpp);
        Assert.Contains("inline void Msg::__drop(Msg* p) { ::MemPoolGet<Node>()->Free(p->payload); }", cpp);
        Assert.Contains("Msg::__release(m);", cpp);
        // the consumer names no member and no pool of the container's
        Assert.DoesNotContain("Free(m->payload)", cpp);
        Assert.DoesNotContain("::MemPoolGet<Msg>()->Free(m);", cpp);
    }

    [Fact]
    public void PoolCode_BringsTheAllocatorHeader()
    {
        // A unit that pool-allocates without any async method used to include
        // only its own header - MemPoolGet undeclared. The header gets the ABI
        // include when pool code lands in it, the .cpp when only it has some.
        var files = _transpiler.Transpile(MakeNode + """
            [ByVal] public class W {
                static Node? Make() { return new Node(); }
                static int F() { Node? n = Make(); n.V = 2; return n.V; } }
            """, "W.cs").OutputFiles;
        var header = files.Single(f => f.RelativePath.EndsWith(".h")).Content;
        var impl = files.Single(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("#include <kernel/async.h>", header);      // the producer is in the header
        Assert.Contains("::MemPoolGet<Node>()->Free(n);", impl);

        var implOnly = _transpiler.Transpile(MakeNode + """
            [ByVal] public class W {
                static Node? Make() { Node? n = Other(); return new Node(); }
                static Node? Other() { return null; }
                static int F() { return 1; } }
            """, "W.cs").OutputFiles;
        Assert.DoesNotContain("MemPoolGet", implOnly.Single(f => f.RelativePath.EndsWith(".h")).Content);
        Assert.Contains("#include <kernel/async.h>", implOnly.Single(f => f.RelativePath.EndsWith(".cpp")).Content);

        // no pool code, no include
        var plain = _transpiler.Transpile("[ByVal] public class P { static int F() { return 1; } }", "P.cs").OutputFiles;
        Assert.DoesNotContain(plain, f => f.Content.Contains("kernel/async.h"));
    }

    [Fact]
    public void OneLineCallee_WithOwnedParameter_StillReleasesIt()
    {
        // `return p.V;` is the header's inline shortcut, which renders the bare
        // expression - and would drop the release the callee owes, leaking the
        // argument on every call (found by running it: the boot sample's pool
        // watermark moved). Such a body goes out of line, built from the IR.
        var files = _transpiler.Transpile(MakeNode + """
            public static class H { public static int Sink([Owned] Node? p) { return p.V; } }
            """, "W.cs").OutputFiles;
        var header = files.Single(f => f.RelativePath.EndsWith(".h")).Content;
        var impl = files.Single(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("static int Sink(Node* p);", header);
        Assert.DoesNotContain("return p->V", header);
        Assert.Contains("int __ret = p->V;", impl);
        int free = impl.IndexOf("::MemPoolGet<Node>()->Free(p);");
        Assert.True(free > impl.IndexOf("int __ret = p->V;") && free < impl.IndexOf("return __ret;"), impl);
    }

    [Fact]
    public void OneLineProducer_IsDefinedAfterEveryType()
    {
        // `new (pool) Node()` needs Node complete; a one-line producer emitted
        // inside a class that PRECEDES Node would name an incomplete type. It is
        // declared in its class and defined below every type in the header.
        var header = _transpiler.Transpile("""
            using MinuteOS.Attributes;
            public static class Nodes { public static Node? Make() { return new Node(); } }
            [ByVal] public class Node { public int V = 0; }
            """, "W.cs").OutputFiles.Single(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("    static Node* Make();", header);
        int def = header.IndexOf("Node* Nodes::Make()");
        Assert.True(def > header.IndexOf("class Node\n"), header);
        Assert.Contains("return new (::MemPoolGet<Node>()->Alloc()) Node();", header[def..]);
    }

    [Fact]
    public void OwnedField_NestedOwnership_FreesDeepestFirst()
    {
        var cpp = Cpp(MsgScaffold + """
            [ByVal] public class Box {
                [Owned] public Msg? inner;
                public Box() { inner = MakeMsg(); }
                [Owned] public static Msg? MakeMsg() { return new Msg(); } }
            [ByVal] public class W {
                [Owned] static Box? MakeBox() { return new Box(); }
                static void F() { Box? b = MakeBox(); b.inner.T = 2; } }
            """);
        // each level releases its own: Box drops `inner` through Msg's release,
        // which drops `payload` before returning Msg's block
        Assert.Contains("inline void Box::__drop(Box* p) { Msg::__release(p->inner); }", cpp);
        Assert.Contains("inline void Msg::__drop(Msg* p) { ::MemPoolGet<Node>()->Free(p->payload); }", cpp);
        Assert.Contains("Box::__release(b);", cpp);
    }

    [Fact]
    public void OwnedField_AsyncConsumer_FieldFreesRideExceptionPaths()
    {
        var cpp = Cpp("""
            using System.Threading.Tasks;
            using MinuteOS;
            using MinuteOS.Attributes;
            [Exception] [ByVal] public class Fault : System.Exception { public Fault(int code) { } }
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class Msg {
                [Owned] public Node? payload;
                public int T = 0;
                public Msg() { payload = new Node(); } }
            [ByVal] public class W {
                [Owned] static Msg? MakeMsg() { return new Msg(); }
                static async Task<int> Risky(int x) { await Async.DelayTicks(1); if (x < 0) throw new Fault(x); return x; }
                public async Task<int> M() { Msg? m = MakeMsg(); int v = await W.Risky(2); return m.T + v; } }
            """);
        Assert.Contains(
            "if (__r.u.IsException()) { Msg::__release(f.m); "
            + "return _drPropagate(::MemPoolGet<__frame_W_M>(), __base, __r.p); }", cpp);
    }

    [Fact]
    public void OwnedField_InheritedFromBase_FreedByDerivedOwner()
    {
        // A derived owner tears down the whole object: its own owned fields,
        // then the base chain's through the base's __drop (the base's fields
        // are private to the derived class too), then the object's own block.
        var cpp = Cpp(MsgScaffold + """
            [ByVal] public class Big : Msg { [Owned] public Node? extra; public Big() { extra = new Node(); } }
            [ByVal] public class W {
                [Owned] static Big? MakeBig() { return new Big(); }
                static void F() { Big? b = MakeBig(); b.T = 1; } }
            """);
        Assert.Contains("inline void Big::__drop(Big* p) { ::MemPoolGet<Node>()->Free(p->extra); Msg::__drop(p); }", cpp);
        Assert.Contains("static void __release(Big* p) { __drop(p); ::MemPoolGet<Big>()->Free(p); }", cpp);
        Assert.Contains("Big::__release(b);", cpp);
    }

    [Fact]
    public void OwnedField_ReadAsBorrow_Ok()
    {
        // Passing the field to a caging callee and reading through it are borrows.
        var cpp = Cpp(MsgScaffold + """
            public static class H { public static void Use(Node? n) {} }
            [ByVal] public class W {
                [Owned] static Msg? MakeMsg() { return new Msg(); }
                static int F() { Msg? m = MakeMsg(); H.Use(m.payload); return m.payload.V; } }
            """);
        Assert.Contains("H::Use(", cpp);
    }

    [Fact]
    public void OwnedField_ReassignedOutsideCtor_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(MsgScaffold + """
            [ByVal] public class W {
                [Owned] static Msg? MakeMsg() { return new Msg(); }
                static void F() { Msg? m = MakeMsg(); m.payload = new Node(); } }
            """));
        Assert.Contains("outside", ex.Message);
    }

    [Fact]
    public void OwnedField_BorrowedIntoLocal_IsReadBeforeTheContainerIsReleased()
    {
        // a borrow local of a member (docs/byref.md): it names part of `m`
        var cpp = Cpp(MsgScaffold + """
            [ByVal] public class W {
                [Owned] static Msg? MakeMsg() { return new Msg(); }
                static int F() { Msg? m = MakeMsg(); Node? p = m.payload; return p.V; } }
            """);
        Assert.Matches(@"int __ret = p->V;\s+Msg::__release\(m\);\s+return __ret;", cpp);
    }

    [Fact]
    public void OwnedField_CtorMissingAssignment_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            using MinuteOS.Attributes;
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class Msg {
                [Owned] public Node? payload;
                public Msg(int mode) { if (mode > 0) payload = new Node(); } }
            """));
        Assert.Contains("exactly once", ex.Message);
    }

    [Fact]
    public void OwnedField_NoCtor_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            using MinuteOS.Attributes;
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class Msg { [Owned] public Node? payload; }
            """));
        Assert.Contains("no constructor", ex.Message);
    }

    [Fact]
    public void OwnedField_ReadBeforeCtorAssign_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            using MinuteOS.Attributes;
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class Msg {
                [Owned] public Node? payload;
                public int T;
                public Msg() { T = payload.V; payload = new Node(); } }
            """));
        Assert.Contains("before its constructor assignment", ex.Message);
    }

    [Fact]
    public void OwnedCarrier_ByValueLocal_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(MsgScaffold + """
            [ByVal] public class W { static void F() { Msg m = new Msg(); } }
            """));
        Assert.Contains("by value", ex.Message);
    }

    [Fact]
    public void OwnedCarrier_Tier0Materialization_FailsLoud()
    {
        // A Tier-0 backing dies silently - nothing would free the ctor-allocated
        // fields, so a non-Tier-1 birth is rejected.
        var ex = Assert.Throws<TranspileException>(() => Cpp(MsgScaffold + """
            [ByVal] public class W { static int F() { Msg? m = new Msg(); return m.T; } }
            """));
        Assert.Contains("born", ex.Message);
    }

    [Fact]
    public void OwnedField_OwnershipCycle_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            using MinuteOS.Attributes;
            [ByVal] public class A { [Owned] public B? b; public A() { b = B.Make(); } }
            [ByVal] public class B {
                [Owned] public A? a;
                public B() { a = A2.Make(); }
                [Owned] public static B? Make() { return new B(); } }
            public static class A2 { [Owned] public static A? Make() { return new A(); } }
            """));
        Assert.Contains("[Owned] field `B.a` at W.cs: (3,22)-(3,23) closes an ownership cycle", ex.Message);
    }

    [Fact]
    public void OwnedField_InAGenericClass_IsTornDownByItsTemplate()
        => Assert.Contains("template<typename T> inline void Cell<T>::__drop(Cell* p) { if (p->cur) ::MemPoolGet<Seg>()->Free(p->cur); }",
            Cpp(Makers + "public class Cell<T> { [Owned] Seg? cur; public T v; public void Fill(uint n) { cur = new Seg(n); } }"));

    [Fact]
    public void OwnedField_Volatile_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(Makers + "public class W { [Owned] volatile Seg? cur; public void Fill(uint n) { cur = new Seg(n); } }"));
        Assert.Contains("[Owned] field `cur` at W.cs: ", ex.Message);
        Assert.Contains("is `volatile` - an owner is filled and released through a reference to it, which C++ does not take of a volatile", ex.Message);
    }

    [Fact]
    public void OwnedField_ReturnBeforeItsAssignment_FailsLoud()
    {
        // the teardown frees unconditionally: a path that leaves the
        // constructor early would free garbage
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            using MinuteOS.Attributes;
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class Box
            {
                [Owned] Node? n;
                public Box(bool c) { if (c) return; n = new Node(); }
            }
            """));
        Assert.Contains("leaves the constructor before [Owned] field `n`", ex.Message);
    }

    // ---- slice 4: parameter transfer - the callee assumes the release ----

    private const string SinkScaffold = """
        using MinuteOS.Attributes;
        [ByVal] public class Node { public int V = 0; }
        public static class H {
            public static void Push([Owned] Node? n) { n.V = 1; }
            [Owned] public static Node? Make() { return new Node(); } }
        """;

    [Fact]
    public void OwnedParam_FreshNewArgument_PoolAllocatesAtCallSite()
    {
        // The sink pattern: the allocation transfers straight into the callee.
        var cpp = Cpp(SinkScaffold + """
            [ByVal] public class W { static void F() { H.Push(new Node()); } }
            """);
        Assert.Contains("H::Push(new (::MemPoolGet<Node>()->Alloc()) Node())", cpp);
    }

    [Fact]
    public void OwnedParam_CalleeFreesOnEveryExit()
    {
        var cpp = Cpp(SinkScaffold + """
            [ByVal] public class W { static void F() { H.Push(new Node()); } }
            """);
        // Push's body frees its parameter at the fall-off.
        Assert.Contains("::MemPoolGet<Node>()->Free(n);", cpp);
    }

    [Fact]
    public void OwnedParam_ProducerCallArgument_Transfers()
    {
        // The statement split hoists the call argument (calls are instructions,
        // docs/tac-ir.md); the temp hands straight over - no caller free.
        var cpp = Cpp(SinkScaffold + """
            [ByVal] public class W { static void F() { H.Push(H.Make()); } }
            """);
        Assert.Contains("auto&& __t0 = H::Make();", cpp);
        Assert.Contains("H::Push(__t0);", cpp);
        Assert.DoesNotContain("Free(__t0)", cpp);
    }

    [Fact]
    public void OwnedParam_LocalOwnerTransfer_CallerStopsFreeing()
    {
        // The handoff statement moves the obligation: the caller's body must not
        // free `q` anywhere - the only Free of the pointer lives in Push.
        var cpp = Cpp(SinkScaffold + """
            [ByVal] public class W {
                static void F() { Node? q = H.Make(); q.V = 2; H.Push(q); } }
            """);
        Assert.DoesNotContain("Free(q)", cpp);
        Assert.Contains("H::Push(q)", cpp);
        Assert.Contains("::MemPoolGet<Node>()->Free(n);", cpp);
    }

    [Fact]
    public void OwnedParam_ExitBeforeTransfer_StillFrees()
    {
        // An exit before the handoff still owns the local; only exits after it
        // must not free.
        var cpp = Cpp(SinkScaffold + """
            [ByVal] public class W {
                static int F(int c) { Node? q = H.Make(); if (c > 0) return c; H.Push(q); return 0; } }
            """);
        Assert.Equal(1, cpp.Split("::MemPoolGet<Node>()->Free(q);").Length - 1);
    }

    [Fact]
    public void OwnedParam_OnwardTransfer_CalleeToCallee()
    {
        // A's parameter hands off to Push; A frees nothing itself.
        var cpp = Cpp(SinkScaffold + """
            [ByVal] public class W {
                static void A([Owned] Node? m) { H.Push(m); }
                static void F() { A(new Node()); } }
            """);
        Assert.DoesNotContain("Free(m)", cpp);
        Assert.Contains("H::Push(m)", cpp);
    }

    [Fact]
    public void OwnedParam_UseAfterTransfer_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(SinkScaffold + """
            [ByVal] public class W {
                static int F() { Node? q = H.Make(); H.Push(q); return q.V; } }
            """));
        Assert.Contains("docs/memory.md", ex.Message);
    }

    [Fact]
    public void OwnedParam_ConditionalTransfer_FailsLoud()
    {
        // A conditional handoff leaks on the untaken path - not a top-level
        // statement, so it is rejected.
        var ex = Assert.Throws<TranspileException>(() => Cpp(SinkScaffold + """
            [ByVal] public class W {
                static void F(int c) { Node? q = H.Make(); if (c > 0) { H.Push(q); } } }
            """));
        Assert.Contains("docs/memory.md", ex.Message);
    }

    [Fact]
    public void OwnedParam_BorrowedArgument_FailsLoud()
    {
        // A plain pointer parameter carries no ownership to hand over - the
        // callee would free what the caller's caller still holds.
        var ex = Assert.Throws<TranspileException>(() => Cpp(SinkScaffold + """
            [ByVal] public class W { static void F(Node? borrowed) { H.Push(borrowed); } }
            """));
        Assert.Contains("carries no ownership", ex.Message);
    }

    [Fact]
    public void OwnedParam_NullArgument_FailsLoud()
    {
        // Free(nullptr) corrupts the freelist - null never carries ownership.
        var ex = Assert.Throws<TranspileException>(() => Cpp(SinkScaffold + """
            [ByVal] public class W { static void F() { H.Push(null); } }
            """));
        Assert.Contains("carries no ownership", ex.Message);
    }

    [Fact]
    public void OwnedParam_OwnedFieldArgument_FailsLoud()
    {
        // A field's ownership belongs to its container's teardown; handing it
        // to a callee would double-free.
        var ex = Assert.Throws<TranspileException>(() => Cpp(SinkScaffold + """
            [ByVal] public class Msg {
                [Owned] public Node? payload;
                public Msg() { payload = new Node(); } }
            [ByVal] public class W {
                [Owned] static Msg? MakeMsg() { return new Msg(); }
                static void F() { Msg? m = MakeMsg(); H.Push(m.payload); } }
            """));
        Assert.Contains("docs/memory.md", ex.Message);
    }

    [Fact]
    public void OwnedParam_HandoffStatementCarryingAwait_FailsLoud()
    {
        // An await anywhere in the handoff statement routes it through the
        // decomposed lowering, which never drops the owner - the caller would
        // free what the callee already freed. Not a sanctioned handoff.
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            using System.Threading.Tasks;
            using MinuteOS;
            using MinuteOS.Attributes;
            [ByVal] public class Node { public int V = 0; }
            public static class H {
                public static void Push([Owned] Node? n, int x) { n.V = x; }
                [Owned] public static Node? Make() { return new Node(); } }
            [ByVal] public class W {
                static async Task<int> X() { return 1; }
                public async Task M() { Node? q = H.Make(); H.Push(q, await W.X()); } }
            """));
        Assert.Contains("carries no ownership", ex.Message);
    }

    [Fact]
    public void OwnedParam_AwaitedIdentifierTransfer_FailsLoud()
    {
        // An awaited handoff is not the sanctioned sync shape (later slice).
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            using System.Threading.Tasks;
            using MinuteOS;
            using MinuteOS.Attributes;
            [ByVal] public class Node { public int V = 0; }
            public static class H { [Owned] public static Node? Make() { return new Node(); } }
            [ByVal] public class W {
                static async Task Send([Owned] Node? n) { n.V = 1; await Async.DelayTicks(1); }
                public async Task M() { Node? q = H.Make(); await W.Send(q); } }
            """));
        Assert.Contains("docs/memory.md", ex.Message);
    }

    [Fact]
    public void OwnedParam_AsyncCallee_FreesRideItsExits()
    {
        // An async callee owns the parameter across its suspensions: framed and
        // freed at its completion.
        var cpp = Cpp("""
            using System.Threading.Tasks;
            using MinuteOS;
            using MinuteOS.Attributes;
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class W {
                static async Task Send([Owned] Node? n) { n.V = 1; await Async.DelayTicks(1); n.V = 2; }
                public static async Task M() { await W.Send(new Node()); } }
            """);
        Assert.Contains("Send(", cpp);
        Assert.Contains("::MemPoolGet<Node>()->Free(f.n);", cpp);
        Assert.Contains("new (::MemPoolGet<Node>()->Alloc()) Node()", cpp);
    }

    [Fact]
    public void OwnedParam_OnAbstractMethod_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            using MinuteOS.Attributes;
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public abstract class B { public abstract void Push([Owned] Node? n); }
            """));
        Assert.Contains("block body", ex.Message);
    }

    // ---- the producer contract the placed release relies on ----

    [Fact]
    public void Producer_ReturningNull_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(MakeNode + """
            [ByVal] public class W { [Owned] static Node? Make() { return null; } }
            """));
        Assert.Contains("fresh `new Node`", ex.Message);
    }

    [Fact]
    public void Producer_ReturningBorrowedPointer_FailsLoud()
    {
        // Handing out a pointer that was never pool-allocated would have the
        // consumer free foreign memory.
        var ex = Assert.Throws<TranspileException>(() => Cpp(MakeNode + """
            [ByVal] public class W { [Owned] static Node? Id(Node? x) { return x; } }
            """));
        Assert.Contains("fresh `new Node`", ex.Message);
    }

    [Fact]
    public void Producer_CovariantNew_FailsLoud()
    {
        // `new Derived()` behind a Node? return allocates the Derived pool but
        // the consumer frees the Node pool - freelist corruption.
        var ex = Assert.Throws<TranspileException>(() => Cpp(MakeNode + """
            [ByVal] public class Derived : Node { public int W2 = 0; }
            [ByVal] public class W { [Owned] static Node? Make() { return new Derived(); } }
            """));
        Assert.Contains("fresh `new Node`", ex.Message);
    }

    [Fact]
    public void Producer_NonPointerReturn_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(MakeNode + """
            [ByVal] public class W { [Owned] static int Make() { return 1; } }
            """));
        Assert.Contains("pointer (T?) return", ex.Message);
    }
}
