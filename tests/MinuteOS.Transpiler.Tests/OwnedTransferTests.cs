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

    [Fact]
    public void OwnedMethod_ReturningNew_PoolAllocates()
    {
        var cpp = Cpp("""
            using MinuteOS.Attributes;
            public class Node { public int V = 0; }
            public class W { [Owned] static Node? Make() { return new Node(); } }
            """);
        Assert.Contains("new (MemPoolGet<Node>()->Alloc()) Node()", cpp);
    }

    [Fact]
    public void OwnedMethod_ReturningNewWithArgs_PoolAllocatesWithArgs()
    {
        var cpp = Cpp("""
            using MinuteOS.Attributes;
            public class Node { public Node(int v) {} }
            public class W { [Owned] static Node? Make(int x) { return new Node(x); } }
            """);
        Assert.Contains("new (MemPoolGet<Node>()->Alloc()) Node(x)", cpp);
    }

    [Fact]
    public void OwnedMethod_ExpressionBodiedNew_PoolAllocates()
    {
        var cpp = Cpp("""
            using MinuteOS.Attributes;
            public class Node { public int V = 0; }
            public class W { [Owned] static Node? Make() => new Node(); }
            """);
        Assert.Contains("new (MemPoolGet<Node>()->Alloc()) Node()", cpp);
    }

    [Fact]
    public void OwnedMethod_ReturningTargetTypedNew_PoolAllocates()
    {
        var cpp = Cpp("""
            using MinuteOS.Attributes;
            public class Node { public int V = 0; }
            public class W { [Owned] static Node? Make() { return new(); } }
            """);
        Assert.Contains("new (MemPoolGet<Node>()->Alloc()) Node()", cpp);
    }

    [Fact]
    public void OwnedMethod_PassThroughReturn_TransfersWithoutFailing()
    {
        // Returning another [Owned] call's result directly forwards ownership - no
        // local release obligation, so it transfers rather than failing loud.
        var cpp = Cpp("""
            using MinuteOS.Attributes;
            public class Node { public int V = 0; }
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                [Owned] static Node? Wrap() { return Make(); } }
            """);
        Assert.Contains("return Make();", cpp);
    }

    [Fact]
    public void NonOwnedMethod_ReturningNew_StillFailsLoud()
    {
        // Without [Owned] the return is an untracked escape - Tier 1 does not cover
        // it, so it must still fail loud (unchanged behavior).
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            public class Node { public int V = 0; }
            public class W { static Node? Make() { return new Node(); } }
            """));
        Assert.Contains("docs/memory.md", ex.Message);
    }

    [Fact]
    public void OwnedResult_PassedAsArgument_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            using MinuteOS.Attributes;
            public class Node { public int V = 0; }
            public static class H { public static void U(Node? x) {} }
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                static void F() { H.U(Make()); } }
            """));
        Assert.Contains("release", ex.Message);
    }

    // ---- slice 1b: the consumer's placed release ----

    private const string MakeNode = """
        using MinuteOS.Attributes;
        public class Node { public int V = 0; }
        """;

    [Fact]
    public void Consumer_ReturnReadingOwner_HoistsValueThenFrees()
    {
        // Free overwrites the block's first word (the freelist link), so the
        // return value must be computed before the release lands.
        var cpp = Cpp(MakeNode + """
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                static int F() { Node? n = Make(); n.V = 1; return n.V; } }
            """);
        Assert.Contains("MemPoolGet<Node>()->Free(n);", cpp);
        int hoist = cpp.IndexOf("int __ret = ");
        int free = cpp.IndexOf("MemPoolGet<Node>()->Free(n);");
        int ret = cpp.IndexOf("return __ret;");
        Assert.True(0 <= hoist && hoist < free && free < ret, cpp);
    }

    [Fact]
    public void Consumer_VoidBody_FreesAtFallOff()
    {
        var cpp = Cpp(MakeNode + """
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                static void F() { Node? n = Make(); n.V = 1; } }
            """);
        Assert.Contains("MemPoolGet<Node>()->Free(n);", cpp);
    }

    [Fact]
    public void Consumer_ReturnBeforeReceipt_DoesNotFree()
    {
        // An exit before the receipt owns nothing; only the exits after it free.
        var cpp = Cpp(MakeNode + """
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                static int F(int c) { if (c == 0) return 0; Node? n = Make(); return n.V; } }
            """);
        Assert.Equal(1, cpp.Split("MemPoolGet<Node>()->Free(n);").Length - 1);
    }

    [Fact]
    public void Consumer_EveryExitFrees()
    {
        // A return in an arm and the final return are both exits; each frees.
        var cpp = Cpp(MakeNode + """
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                static int F(int c) { Node? n = Make(); n.V = c; if (c > 0) return n.V; return 0; } }
            """);
        Assert.Equal(2, cpp.Split("MemPoolGet<Node>()->Free(n);").Length - 1);
    }

    [Fact]
    public void Consumer_ReturnInSwitchSection_HoistIsBraced()
    {
        // The hoisted `__ret` is a declaration; a later `case` label jumping
        // over its initialization is ill-formed C++, so the hoist+free+return
        // sequence gets its own braces.
        var cpp = Cpp(MakeNode + """
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                static int F(int c) { Node? n = Make(); switch (c) { case 1: return n.V; case 2: return 7; } return 0; } }
            """);
        Assert.Matches(@"case 1:\s*\{\s*int __ret = n->V;\s*MemPoolGet<Node>\(\)->Free\(n\);\s*return __ret;\s*\}", cpp);
    }

    [Fact]
    public void Consumer_MultipleOwners_AllFreedAtExit()
    {
        var cpp = Cpp(MakeNode + """
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                static int F() { Node? a = Make(); a.V = 1; Node? b = Make(); b.V = 2; return a.V + b.V; } }
            """);
        Assert.Contains("MemPoolGet<Node>()->Free(a);", cpp);
        Assert.Contains("MemPoolGet<Node>()->Free(b);", cpp);
    }

    [Fact]
    public void Consumer_AliasedOwner_FailsLoud()
    {
        // An alias outlives the placement's single-owner reasoning - an escape.
        var ex = Assert.Throws<TranspileException>(() => Cpp(MakeNode + """
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                static int F() { Node? n = Make(); Node? m = n; return m.V; } }
            """));
        Assert.Contains("escapes", ex.Message);
    }

    [Fact]
    public void Consumer_InNestedScope_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(MakeNode + """
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                static int F(int c) { if (c > 0) { Node? n = Make(); return n.V; } return 0; } }
            """));
        Assert.Contains("nested scope", ex.Message);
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
            public class Node { public int V = 0; }
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                async Task<int> X() { return 1; }
                public async Task<int> M() { Node? n = Make(); int r = n.V; await X(); return r; } }
            """);
        Assert.Contains("MemPoolGet<Node>()->Free(f.n);", cpp);
    }

    [Fact]
    public void Consumer_DeclaredTypeMismatch_FailsLoud()
    {
        // The declared type names the release pool; a base-typed local over a
        // derived producer would free through the wrong size class.
        var ex = Assert.Throws<TranspileException>(() => Cpp(MakeNode + """
            public class Derived : Node { public int W2 = 0; }
            public class W {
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
        [Exception] public class Fault : System.Exception { public Fault(int code) { } }
        public class Node { public int V = 0; }
        """;

    [Fact]
    public void AsyncConsumer_ReturnAfterAwait_FreesFramedOwnerOnEveryExit()
    {
        // The owner crosses a suspension (framed, `f.n`); the release lands on the
        // return (value hoisted first - Free clobbers the block's first word) AND
        // on both exception-propagate paths of the throwing await.
        var cpp = Cpp(AsyncScaffold + """
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                async Task<int> Risky(int x) { await Async.DelayTicks(1); if (x < 0) throw new Fault(x); return x; }
                public async Task<int> M() { Node? n = Make(); n.V = 1; int v = await Risky(2); return n.V + v; } }
            """);
        Assert.Contains("MemPoolGet<Node>()->Free(f.n);", cpp);
        Assert.Contains(
            "if (__r.u.IsException()) { MemPoolGet<Node>()->Free(f.n); "
            + "return _drPropagate(MemPoolGet<__frame_W_M>(), __base, __r.p); }", cpp);
        Assert.Contains(
            "if (_ASYNC_RES_IS_EXCEPTION(__in)) { MemPoolGet<Node>()->Free(f.n); "
            + "return _drPropagate(MemPoolGet<__frame_W_M>(), __base, __in); }", cpp);
        int hoist = cpp.IndexOf("intptr_t __ret = ");
        int free = cpp.IndexOf("MemPoolGet<Node>()->Free(f.n);", hoist);
        int complete = cpp.IndexOf("return _drComplete(MemPoolGet<__frame_W_M>(), __base, __ret);");
        Assert.True(0 <= hoist && hoist < free && free < complete, cpp);
    }

    [Fact]
    public void AsyncConsumer_ThrowAfterReceipt_FreesBeforeDrThrow()
    {
        var cpp = Cpp(AsyncScaffold + """
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                public async Task<int> M() { Node? n = Make(); n.V = 1; await Async.DelayTicks(1);
                    if (n.V > 0) throw new Fault(n.V); return 0; } }
            """);
        int free = cpp.IndexOf("MemPoolGet<Node>()->Free(f.n);");
        int thr = cpp.IndexOf("return _drThrow(MemPoolGet<__frame_W_M>()");
        Assert.True(0 <= free && free < thr, cpp);
    }

    [Fact]
    public void AsyncConsumer_AwaitBeforeReceipt_ThatPathDoesNotFree()
    {
        // The first await precedes the receipt - its propagate exits own nothing;
        // only the second await's paths free.
        var cpp = Cpp(AsyncScaffold + """
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                async Task<int> Risky(int x) { await Async.DelayTicks(1); if (x < 0) throw new Fault(x); return x; }
                public async Task<int> M() { int v = await Risky(1); Node? n = Make(); n.V = v;
                    await Risky(2); return n.V; } }
            """);
        Assert.Contains("if (__r.u.IsException()) return _drPropagate(MemPoolGet<__frame_W_M>(), __base, __r.p);", cpp);
        Assert.Contains("if (__r.u.IsException()) { MemPoolGet<Node>()->Free(f.n); return _drPropagate(MemPoolGet<__frame_W_M>(), __base, __r.p); }", cpp);
    }

    [Fact]
    public void AsyncConsumer_VoidFallOff_FreesBeforeComplete()
    {
        var cpp = Cpp(AsyncScaffold + """
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                public async Task M() { Node? n = Make(); n.V = 1; await Async.DelayTicks(1); n.V = 2; } }
            """);
        int free = cpp.IndexOf("MemPoolGet<Node>()->Free(f.n);");
        int complete = cpp.IndexOf("return _drComplete(MemPoolGet<__frame_W_M>(), __base, 0);");
        Assert.True(0 <= free && free < complete, cpp);
    }

    [Fact]
    public void AsyncConsumer_ReturnAwait_FreesOnBothCompletionPaths()
    {
        // `return await X()` completes inline or on resume; the owner frees on both.
        var cpp = Cpp(AsyncScaffold + """
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                async Task<int> Risky(int x) { await Async.DelayTicks(1); if (x < 0) throw new Fault(x); return x; }
                public async Task<int> M() { Node? n = Make(); n.V = 1; return await Risky(n.V); } }
            """);
        Assert.True(cpp.Split("MemPoolGet<Node>()->Free(f.n);").Length - 1 >= 2, cpp);
    }

    [Fact]
    public void WorkerConsumer_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(AsyncScaffold + """
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                [Worker] public async Task<int> M() { Node? n = Make(); int v = n.V;
                    await Async.DelayTicks(1); return v; } }
            """));
        Assert.Contains("not yet supported", ex.Message);
    }

    // ---- the producer contract the placed release relies on ----

    [Fact]
    public void Producer_ReturningNull_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(MakeNode + """
            public class W { [Owned] static Node? Make() { return null; } }
            """));
        Assert.Contains("fresh `new Node`", ex.Message);
    }

    [Fact]
    public void Producer_ReturningBorrowedPointer_FailsLoud()
    {
        // Handing out a pointer that was never pool-allocated would have the
        // consumer free foreign memory.
        var ex = Assert.Throws<TranspileException>(() => Cpp(MakeNode + """
            public class W { [Owned] static Node? Id(Node? x) { return x; } }
            """));
        Assert.Contains("fresh `new Node`", ex.Message);
    }

    [Fact]
    public void Producer_CovariantNew_FailsLoud()
    {
        // `new Derived()` behind a Node? return allocates the Derived pool but
        // the consumer frees the Node pool - freelist corruption.
        var ex = Assert.Throws<TranspileException>(() => Cpp(MakeNode + """
            public class Derived : Node { public int W2 = 0; }
            public class W { [Owned] static Node? Make() { return new Derived(); } }
            """));
        Assert.Contains("fresh `new Node`", ex.Message);
    }

    [Fact]
    public void Producer_NonPointerReturn_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(MakeNode + """
            public class W { [Owned] static int Make() { return 1; } }
            """));
        Assert.Contains("pointer (T?) return", ex.Message);
    }
}
