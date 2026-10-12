using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

// Tier 2 (docs/gc.md): the [Collected] contract. The collector's root walk
// chases typed base pointers from frames, statics and collected objects; every
// fence here keeps a collected pointer out of storage that walk cannot see.
public class CollectedTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions());

    private string Cpp(string src)
        => string.Concat(_transpiler.Transpile(src, "W.cs").OutputFiles.Select(f => f.Content));

    private const string Scaffold = """
        using MinuteOS.Attributes;
        [Collected] public class Node { public Node? next; public int V = 0; }
        """;

    [Fact]
    public void WellFormed_Declaration_Transpiles()
    {
        // A collected class, a static root, a frame-slot local and parameter,
        // and a collected field pointing at a collected object: all legal.
        var cpp = Cpp(Scaffold + """
            public class W {
                static Node? head;
                static int Walk(Node? n) { int s = 0; Node? c = n; while (c != null) { s += c.V; c = c.next; } return s; }
                static int F() { return Walk(head); } }
            """);
        Assert.Contains("W::Walk(", cpp);
    }

    [Fact]
    public void Birth_FailsLoudUntilLowered()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(Scaffold + """
            public class W { static void F() { Node? n = new Node(); n.V = 1; } }
            """));
        Assert.Contains("awaitable", ex.Message);
    }

    [Theory]
    [InlineData("[Collected] public struct S { public int V; }", "did not compile")]   // AttributeUsage(Class)
    [InlineData("[Collected] public static class S { }", "non-static class")]
    [InlineData("public class Plain { public int P = 0; } [Collected] public class D : Plain { }", "base chain")]
    [InlineData("public class D : Node { }", "without being [Collected]")]
    [InlineData("public class Other { public int Q = 0; } [Collected] public class Holder { public Other? o; }", "only reference collected")]
    [InlineData("[Collected] public class Holder { [Owned] public Node? n; public Holder() { n = null; } }", "nothing would place")]
    public void Declaration_Fences_FailLoud(string decl, string message)
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(Scaffold + decl));
        Assert.Contains(message, ex.Message);
    }

    [Theory]
    [InlineData("static void F(Node n) { }", "by value")]                                        // by-value param
    [InlineData("static Node? head; static void F() { Node local = head; }", "by value")]        // by-value local
    [InlineData("public class Box { public Node? n; }", "non-collected")]                       // untraced instance field
    [InlineData("public class Box { public Node? N { get; set; } }", "non-collected")]         // untraced property
    [InlineData("static Node?[] table = { null };", "array")]                                   // array element
    [InlineData("static void F(System.Span<Node?> s) { }", "type argument")]                   // span of pointers
    [InlineData("static async System.Threading.Tasks.Task<Node?> M() { return null; }", "type argument")] // in-flight result
    [InlineData("static void F(Node? n) { object o = n; }", "fence 1")]                         // object erasure
    [InlineData("static unsafe void F(Node? n) { void* p = MinuteOS.Ptr.Of(n); }", "fence 3")] // Ptr surface
    [InlineData("static unsafe void F(Node? n) { fixed (int* p = &n.V) { } }", "fence 3")]     // address-of
    [InlineData("static void F([Owned] Node? n) { }", "no owner")]                              // owned param
    [InlineData("[Owned] static Node? F(Node? n) { return n; }", "no owner")]                   // owned return
    public void Use_Fences_FailLoud(string member, string message)
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(Scaffold + $$"""
            public class W { {{member}} }
            """));
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public void WorkerLocal_FailsLoud()
    {
        // A worker's state lives on its own machine stack, which the root walk
        // never scans.
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            using System.Threading.Tasks;
            using MinuteOS;
            using MinuteOS.Attributes;
            [Collected] public class Node { public int V = 0; }
            public class W {
                static Node? head;
                [Worker] public async Task<int> M() { Node? n = head; await Async.DelayTicks(1); return n.V; } }
            """));
        Assert.Contains("[Worker]", ex.Message);
    }
}
