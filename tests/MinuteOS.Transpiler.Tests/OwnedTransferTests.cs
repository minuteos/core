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
    public void OwnedResult_ReceivedIntoLocal_FailsLoud()
    {
        // Binding an owned value to a local needs the release placement of slice 1b.
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            using MinuteOS.Attributes;
            public class Node { public int V = 0; }
            public class W {
                [Owned] static Node? Make() { return new Node(); }
                static int F() { Node? n = Make(); return n.V; } }
            """));
        Assert.Contains("release", ex.Message);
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
}
