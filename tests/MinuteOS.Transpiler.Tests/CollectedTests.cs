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
            [ByVal] public class W {
                static Node? head;
                static int Walk(Node? n) { int s = 0; Node? c = n; while (c != null) { s += c.V; c = c.next; } return s; }
                static int F() { return Walk(head); } }
            """);
        Assert.Contains("W::Walk(", cpp);
    }

    [Theory]
    [InlineData("static void F() { Node? n = new Node(); n.V = 1; }", "only an async method")]            // sync body
    [InlineData("static Node? head = new Node();", "outside a method body")]                               // field initializer
    [InlineData("static async Task<int> F() { System.Func<int> g = () => new Node().V; await Async.DelayTicks(1); return g(); }", "lambda")]
    [InlineData("[Worker] static async Task<int> F() { head = new Node(); await Async.DelayTicks(1); return 1; } static Node? head;", "[Worker]")]
    public void Birth_OutsideAFramedBody_FailsLoud(string member, string message)
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(AsyncScaffold + $$"""
            [ByVal] public class W { {{member}} }
            """));
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public void Birth_WithAwaitedConstructorArgument_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            using System.Threading.Tasks;
            using MinuteOS;
            using MinuteOS.Attributes;
            [Collected] public class Node { public int V; public Node(int v) { V = v; } }
            [ByVal] public class W {
                static async Task<int> G() { await Async.DelayTicks(1); return 1; }
                static async Task<int> F() { Node? n = new Node(await G()); return n.V; } }
            """));
        Assert.Contains("awaited constructor argument", ex.Message);
    }

    [Fact]
    public void Birth_WithConstructorArgumentsInNoPromisedOrder_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            using System.Threading.Tasks;
            using MinuteOS;
            using MinuteOS.Attributes;
            [Collected] public class Node { public int V; public Node(int a, int b) { V = a - b; } }
            [ByVal] public class W {
                static int n;
                static int Next() { return ++n; }
                static async Task<int> F() { Node? x = new Node(Next(), Next()); await Async.DelayTicks(1); return x.V; } }
            """));
        Assert.Contains("evaluates its operands in an order C++ does not promise", ex.Message);
    }

    [Theory]
    [InlineData("[Collected] public struct S { public int V; }", "did not compile")]   // AttributeUsage(Class)
    [InlineData("[Collected] public static class S { }", "non-static class")]
    [InlineData("[ByVal] public class Plain { public int P = 0; } [Collected] public class D : Plain { }", "base chain")]
    [InlineData("[ByVal] public class D : Node { }", "without being [Collected]")]
    [InlineData("[ByVal] public class Other { public int Q = 0; } [Collected] public class Holder { public Other? o; }", "only reference collected")]
    [InlineData("[Collected] public class Holder { [Owned] public Node? n; public Holder() { n = null; } }", "nothing would place")]
    public void Declaration_Fences_FailLoud(string decl, string message)
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(Scaffold + decl));
        Assert.Contains(message, ex.Message);
    }

    [Theory]
    [InlineData("static void F(Node n) { }", "by value")]                                        // by-value param
    [InlineData("static Node? head; static void F() { Node local = head; }", "by value")]        // by-value local
    [InlineData("[ByVal] public class Box { public Node? n; }", "non-collected")]                       // untraced instance field
    [InlineData("[ByVal] public class Box { public Node? N { get; set; } }", "non-collected")]         // untraced property
    [InlineData("static Node?[] table = { null };", "array")]                                   // array element
    [InlineData("static void F(System.Span<Node?> s) { }", "type argument")]                   // span of pointers
    [InlineData("static async System.Threading.Tasks.Task<Node?> M() { return null; }", "type argument")] // in-flight result
    [InlineData("static void F(Node? n) { object o = n; }", "fence 1")]                         // object erasure
    [InlineData("static unsafe void F(Node? n) { void* p = MinuteOS.Ptr.Of(n); }", "fence 3")] // Ptr surface
    [InlineData("static unsafe void F(Node? n) { fixed (int* p = &n.V) { } }", "fence 3")]     // address-of
    [InlineData("static Node? Head { get; set; }", "auto-property")]                            // unnameable backing field
    [InlineData("static void F([Owned] Node? n) { }", "no owner")]                              // owned param
    [InlineData("[Owned] static Node? F(Node? n) { return n; }", "no owner")]                   // owned return
    public void Use_Fences_FailLoud(string member, string message)
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(Scaffold + $$"""
            [ByVal] public class W { {{member}} }
            """));
        Assert.Contains(message, ex.Message);
    }

    private const string AsyncScaffold = """
        using System.Threading.Tasks;
        using MinuteOS;
        using MinuteOS.Attributes;
        [Collected] public class Node { public Node? next; public int V = 0; }
        """;

    [Fact]
    public void FrameMap_ListsCollectedSlots_AndEntryNullsUnseeded()
    {
        // A collected pointer live across a suspension is framed; the frame map
        // lists its slot, _drEnter gets the map, and a slot no parameter seeds
        // is nulled before the first state runs (a pool frame starts as garbage).
        var cpp = Cpp(AsyncScaffold + """
            [ByVal] public class W {
                static Node? head;
                static async Task<int> M(Node? p) { Node? n = head; await Async.DelayTicks(1); return n.V + p.V; } }
            """);
        Assert.Contains("static const uint16_t __frame_W_M_gcrefs[] = { offsetof(__frame_W_M, p), offsetof(__frame_W_M, n) };", cpp);
        Assert.Contains("static const GcFrameMap __frame_W_M_gcmap = { 2, __frame_W_M_gcrefs };", cpp);
        Assert.Contains("_drEnter(::MemPoolGet<__frame_W_M>(), __ret, __retf, &__frame_W_M_gcmap);", cpp);
        Assert.Contains("__f->p = p;", cpp);
        Assert.Contains("__f->n = nullptr;", cpp);
        Assert.DoesNotContain("__f->p = nullptr;", cpp);
    }

    [Fact]
    public void New_OfAnOverloadedConstructor_NamesItByItsTag()
        => Assert.Contains("Node(Node::ctor__int(), f.k)", Cpp("""
            using System.Threading.Tasks;
            using MinuteOS;
            using MinuteOS.Attributes;
            [Collected] public class Node { public int V; public Node(int v) { V = v; } public Node(uint v) { V = 1; } }
            [ByVal] public class W { static async Task<int> M(int k) { Node? n = new Node(k); await Async.DelayTicks(1); return n.V; } }
            """));

    [Fact]
    public void New_ThatWritesNoArgument_StillNamesTheConstructor()
        => Assert.Contains("Node(Node::ctor__int())", Cpp("""
            using System.Threading.Tasks;
            using MinuteOS;
            using MinuteOS.Attributes;
            [Collected] public class Node { public int V; public Node(int v = 0) { V = v; } public Node(uint v) { V = 1; } }
            [ByVal] public class W { static async Task<int> M() { Node? n = new Node(); await Async.DelayTicks(1); return n.V; } }
            """));

    [Fact]
    public void New_InAsyncBody_LowersToAwaitableAlloc_AndPlacementConstruct()
    {
        // The allocation is an async_once-shaped await of GcAllocOnce(typeIdx):
        // the block arrives inline in __r or, after a Collect suspension, in
        // __in - placement-constructed on either path; the local is framed
        // (live across the suspension) and the frame map lists it.
        var cpp = Cpp("""
            using System.Threading.Tasks;
            using MinuteOS;
            using MinuteOS.Attributes;
            [Collected] public class Node { public Node? next; public int V; public Node(int v) { V = v; } }
            [ByVal] public class W {
                static Node? head;
                static async Task<int> M(int k) { Node? n = new Node(k); n.next = head; await Async.DelayTicks(1); return n.V; } }
            """);
        Assert.Contains("{ __async_res_t __r { GcAllocOnce(/* Node */ 0) };", cpp);
        Assert.Contains("if (__r.u.type != AsyncResult::Complete) { f.__dr.suspended = true; return _drSuspend(&s1, __base, __r.p); }", cpp);
        Assert.Contains("f.n = new ((void*)__r.u.value) Node(f.k); }", cpp);
        Assert.Contains("f.n = new ((void*)_ASYNC_RES_VALUE(__in)) Node(f.k);", cpp);
        Assert.Contains("offsetof(__frame_W_M, n)", cpp);
        Assert.Contains("__f->n = nullptr;", cpp);
    }

    [Fact]
    public void New_ResumePath_PropagatesExhaustion()
    {
        // When a full collection leaves no room the dispatch resumes the task
        // with the kernel's GcExhausted exception instead of a block: the
        // allocation's resume state propagates it (the inline path cannot
        // throw), an allocating method therefore "can throw" - its awaiters
        // check, a throw-free callee's do not - and an owner live at the
        // allocation is released before the frame unwinds.
        var cpp = Cpp(AsyncScaffold + """
            [ByVal] public class Box { public int B = 0; }
            [ByVal] public class W {
                static Box? MakeBox() { return new Box(); }
                static async Task<int> Make() { Node? n = new Node(); await Async.DelayTicks(1); return n.V; }
                static async Task<int> Quiet() { await Async.DelayTicks(1); return 1; }
                static async Task<int> M() { int a = await Make(); int b = await Quiet(); return a + b; }
                static async Task<int> Owner() { Box? b = MakeBox(); Node? n = new Node(); n.V = b.B; await Async.DelayTicks(1); return n.V + b.B; } }
            """);
        Assert.Contains("if (_ASYNC_RES_IS_EXCEPTION(__in)) return _drPropagate(::MemPoolGet<__frame_W_Make>(), __base, __in);", cpp);
        // M: one inline and one resume check, both for the await of Make
        Assert.Contains("if (__r.u.IsException()) return _drPropagate(::MemPoolGet<__frame_W_M>(), __base, __r.p);", cpp);
        Assert.Equal(1, cpp.Split("return _drPropagate(::MemPoolGet<__frame_W_M>(), __base, __r.p);").Length - 1);
        Assert.Equal(1, cpp.Split("return _drPropagate(::MemPoolGet<__frame_W_M>(), __base, __in);").Length - 1);
        Assert.Contains("if (_ASYNC_RES_IS_EXCEPTION(__in)) { ::MemPoolGet<Box>()->Free(f.b); return _drPropagate(::MemPoolGet<__frame_W_Owner>(), __base, __in); }", cpp);
    }

    [Fact]
    public void New_StoreShapes_AndDiscard()
    {
        // A static target, a field through a pointer another task could change
        // (held ahead of the allocation, in a slot the map lists), a discarded
        // allocation (still constructed), and an argument position (hoisted
        // to a framed temp the map lists).
        var cpp = Cpp(AsyncScaffold + """
            [ByVal] public class W {
                static Node? head;
                static int Count(Node? n) { return n != null ? 1 : 0; }
                static async Task<int> M() {
                    head = new Node();
                    head.next = new Node();
                    new Node();
                    int c = Count(new Node());
                    await Async.DelayTicks(1);
                    return c; } }
            """);
        Assert.Contains("W::head = new ((void*)__r.u.value) Node(); }", cpp);
        Assert.Contains("f.___x0___x2 = W::head;", cpp);
        Assert.Contains("f.__x1 = new ((void*)__r.u.value) Node(); }", cpp);
        Assert.Contains("f.___x0___x2->next = f.__x1;", cpp);
        Assert.Contains("    new ((void*)__r.u.value) Node();\n", cpp);
        Assert.Contains("f.___x0___x2 = new ((void*)__r.u.value) Node(); }", cpp);
        Assert.Contains("{ offsetof(__frame_W_M, ___x0___x2), offsetof(__frame_W_M, __x1) }", cpp);
        Assert.Contains("Node* ___x0___x2; Node* __x1;", cpp);
    }

    [Fact]
    public void New_InsideALoop_IsASuspension()
    {
        // A loop whose only suspension is the allocation is state-lowered, so
        // its break binds to the lowered loop's exit state.
        var cpp = Cpp(AsyncScaffold + """
            [ByVal] public class W {
                static async Task<int> M() { int seen = 0; while (true) { Node? n = new Node(); if (n.V > 2) break; seen++; } return seen; } }
            """);
        Assert.Contains("GcAllocOnce(/* Node */ 0)", cpp);
        Assert.Contains("__frame_W_M_gcmap", cpp);
    }

    [Fact]
    public void New_AsAwaitedCallArgument_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp(AsyncScaffold + """
            [ByVal] public class W {
                static async Task<int> G(Node? n) { await Async.DelayTicks(1); return n.V; }
                static async Task<int> M() { return await G(new Node()); } }
            """));
        Assert.Contains("hoist it to a local", ex.Message);
    }

    [Fact]
    public void FrameMap_AbsentWithoutCollectedSlots()
    {
        var cpp = Cpp(AsyncScaffold + """
            [ByVal] public class W {
                static async Task<int> M() { int n = 1; await Async.DelayTicks(1); return n; } }
            """);
        Assert.Contains("_drEnter(::MemPoolGet<__frame_W_M>(), __ret, __retf);", cpp);
        Assert.DoesNotContain("gcmap", cpp);
    }

    [Fact]
    public void GcUnit_EmitsTypeTable_StaticRoots_AndStrongHook()
    {
        var results = _transpiler.Transpile(new[]
        {
            new SourceFile("Node.cs", """
                using MinuteOS.Attributes;
                [Collected] public class Node { public Node? next; public int V = 0; }
                [Collected] public class Both : Node { public int W = 0; public Node? other; }
                [Collected] public class Leaf { public int X = 0; }
                """),
            new SourceFile("App.cs", """
                [ByVal] public class App { static Node? head; static Both? last; static int Count() { return 0; } }
                """),
        });
        var gc = results[^1].OutputFiles.Single(f => f.RelativePath.EndsWith("__gc.g.cpp")).Content;
        Assert.Contains("#include <Node.h>", gc);
        Assert.Contains("#include <App.h>", gc);
        // type index = ordinal order of the qualified name; a derived type's
        // table traces the inherited fields too, through one flat offsets array
        Assert.Contains("const uint16_t GcTables::refs[] = { offsetof(Both, next), offsetof(Both, other), offsetof(Node, next) };", gc);
        Assert.Contains("{ sizeof(Both), 2, GcTables::refs + 0 },   // 0: Both", gc);
        Assert.Contains("{ sizeof(Leaf), 0, nullptr },   // 1: Leaf", gc);
        Assert.Contains("{ sizeof(Node), 1, GcTables::refs + 2 },   // 2: Node", gc);
        Assert.Contains("static_assert(sizeof(Both) <= (GC_CLASSES - 1) * GC_GRAN - sizeof(gcword_t)", gc);
        Assert.Contains("&App::head,", gc);
        Assert.Contains("&App::last,", gc);
        Assert.Contains("const unsigned GcTables::staticCount = 2;", gc);
        Assert.Contains("async_res_t _gcDispatch(TCB* active, TCB* parked, intptr_t typeIdx)", gc);
        Assert.Contains("return _gcDispatchImpl(active, parked, typeIdx);", gc);
        // the tables' initializers name private slots: every described class befriends them
        var headers = results.SelectMany(r => r.OutputFiles).Where(f => f.RelativePath.EndsWith(".h")).ToDictionary(f => Path.GetFileName(f.RelativePath), f => f.Content);
        Assert.Contains("friend struct GcTables;", headers["Node.h"]);
        Assert.Contains("friend struct GcTables;", headers["App.h"]);
        var plain = _transpiler.Transpile("[ByVal] public class P { static int n; }", "P.cs").OutputFiles.First(f => f.RelativePath.EndsWith("P.h")).Content;
        Assert.DoesNotContain("GcTables", plain);
    }

    [Fact]
    public void GcUnit_AbsentWithoutCollectedTypes()
    {
        var results = _transpiler.Transpile("[ByVal] public class W { static int F() { return 1; } }", "W.cs");
        Assert.DoesNotContain(results.OutputFiles, f => f.RelativePath.EndsWith("__gc.g.cpp"));
    }

    [Fact]
    public void Fences_IgnoreNullableFlowState()
    {
        // After `n = new Node()` the compiler's flow state reads `n` as non-null
        // `Node`; the fences and the slot typing must still see the pointer.
        var ex = Assert.Throws<TranspileException>(() => Cpp(AsyncScaffold + """
            [ByVal] public class W {
                static async Task<int> F() { Node? n = new Node(); object o = n; await Async.DelayTicks(1); return 1; } }
            """));
        Assert.Contains("fence 1", ex.Message);
        var ex3 = Assert.Throws<TranspileException>(() => Cpp(AsyncScaffold + """
            [ByVal] public class W {
                static async Task<int> F() { Node? n = new Node(); unsafe { void* p = MinuteOS.Ptr.Of(n); } await Async.DelayTicks(1); return 1; } }
            """));
        Assert.Contains("fence 3", ex3.Message);
    }

    [Fact]
    public void ExpressionTemp_OfCollectedType_IsAPointerSlot()
    {
        // A collected operand hoisted across an await (its flow type non-null
        // `Node`) lands in a `Node*` frame slot the map lists, never a by-value
        // object.
        var cpp = Cpp(AsyncScaffold + """
            [ByVal] public class W {
                static int Count(Node? a, int b) { return b; }
                static async Task<int> G() { await Async.DelayTicks(1); return 1; }
                static async Task<int> F() { Node? n = new Node(); n.next = new Node(); int c = Count(n.next, await G()); return c; } }
            """);
        Assert.Contains("Node* __x0;", cpp);
        Assert.Contains("offsetof(__frame_W_F, __x0)", cpp);
        Assert.DoesNotContain(" Node __x0;", cpp);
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
            [ByVal] public class W {
                static Node? head;
                [Worker] public async Task<int> M() { Node? n = head; await Async.DelayTicks(1); return n.V; } }
            """));
        Assert.Contains("[Worker]", ex.Message);
    }
}
