using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

// Tier-0 static ownership (docs/memory.md): a pointer-typed local bound to a
// `new`-site is an owned allocation. Escape analysis decides whether it can
// materialize in place (a backing value + address bind, zero heap) or must fail
// loud pending the Tier-1 owner machinery / async frame-slot materialization.
public class OwnedNewTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions());

    private string Cpp(string src)
        => _transpiler.Transpile(src, "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;

    [Fact]
    public void PointerNew_NonEscaping_MaterializesInPlace()
    {
        // A `T? x = new T()` whose pointer never leaves the body is not a heap
        // allocation - it is its own backing value with the pointer bound to its
        // address, so every `x->` use stays valid at zero cost.
        var cpp = Cpp("""
            [ByVal] public class Node { public int V; }
            [ByVal] public class W { static int Local() { Node? n = new Node(); n.V = 3; return n.V; } }
            """);
        Assert.Contains("Node __own_n = Node();", cpp);
        Assert.Contains("Node* n = &__own_n;", cpp);
        Assert.Contains("n->V = 3;", cpp);
        // no heap: the pool alloc/free of the deferred tiers never appears
        Assert.DoesNotContain("MemPool", cpp);
    }

    [Fact]
    public void PointerNew_WithCtorArgs_MaterializesWithArgs()
    {
        var cpp = Cpp("""
            [ByVal] public class Node { public Node(int a) { V = a; } public int V; }
            [ByVal] public class W { static int Args() { Node? n = new Node(5); return n.V; } }
            """);
        Assert.Contains("Node __own_n = Node(5);", cpp);
        Assert.Contains("Node* n = &__own_n;", cpp);
    }

    [Fact]
    public void PointerNew_NullGuard_StaysMaterialized()
    {
        // A `!= null` guard reads the pointer without retaining it - a borrow - so
        // the object still materializes.
        var cpp = Cpp("""
            [ByVal] public class Node { public int V; }
            [ByVal] public class W { static int G() { Node? n = new Node(); if (n != null) n.V = 1; return n.V; } }
            """);
        Assert.Contains("Node __own_n = Node();", cpp);
        Assert.Contains("Node* n = &__own_n;", cpp);
    }

    [Theory]
    [InlineData("static Node? F() { Node? n = new Node(); return n; }")]                        // returned
    public void PointerNew_Escaping_FailsLoud(string body)
    {
        // An escape needs the Tier-1 owner machinery; Tier 0 rejects it with the
        // source location rather than emit a dangling `&backing`.
        var ex = Assert.Throws<TranspileException>(() => Cpp($$"""
            [ByVal] public class Node { public int V; public int Get() { return V; } }
            [ByVal] public class W { {{body}} }
            """));
        Assert.Contains("docs/memory.md", ex.Message);
    }

    [Fact]
    public void MethodCall_ReceiverBorrowed_Materializes()
    {
        // Cross-body (docs/memory.md): a method call on the owned object is a
        // borrow when the callee keeps its own receiver caged - so an object can
        // be used through its methods, not just its fields.
        var cpp = Cpp("""
            [ByVal] public class Node { public int V; int Inner() { return V; } public int Get() { return Inner(); } }
            [ByVal] public class W { static int F() { Node? n = new Node(); return n.Get(); } }
            """);
        Assert.Contains("Node __own_n = Node();", cpp);
        Assert.Contains("return n->Get();", cpp);
    }

    [Fact]
    public void MethodCall_MutuallyRecursive_Materializes()
    {
        // A call cycle that reaches no real escape does not escape (the least
        // fixpoint the summary computes) - the analysis terminates and borrows.
        var cpp = Cpp("""
            [ByVal] public class Node { public int V; public int A() { return V > 0 ? B() : V; } public int B() { return A(); } }
            [ByVal] public class W { static int F() { Node? n = new Node(); return n.A(); } }
            """);
        Assert.Contains("Node __own_n = Node();", cpp);
    }

    [Theory]
    [InlineData("public Node Self() { return this; }", "n.Self();")]              // callee returns the receiver
    [InlineData("public static Node? S; public void K() { S = this; }", "n.K();")] // callee stashes the receiver
    public void MethodCall_ReceiverEscapes_FailsLoud(string member, string call)
    {
        // A callee that lets `this` escape keeps the object off the stack
        // (docs/memory.md).
        var ex = Assert.Throws<TranspileException>(() => Cpp($$"""
            [ByVal] public class Node { public int V; {{member}} }
            [ByVal] public class W { static int F() { Node? n = new Node(); {{call}} return n.V; } }
            """));
        Assert.Contains("docs/memory.md", ex.Message);
    }

    [Theory]
    [InlineData("public static void U(Node? x) {}")]                         // ignores the argument
    [InlineData("public static int U(Node? x) { return x.V; }")]            // reads a field of it
    [InlineData("public static void Inner(Node? y) {} public static void U(Node? x) { Inner(x); }")] // passes it onward
    public void Argument_ParameterBorrowed_Materializes(string helper)
    {
        // Cross-body arguments (docs/memory.md): passing the owned object to a
        // parameter the callee keeps caged is a borrow.
        var cpp = Cpp($$"""
            [ByVal] public class Node { public int V = 0; }
            public static class H { {{helper}} }
            [ByVal] public class W { static int F() { Node? n = new Node(); H.U(n); return n.V; } }
            """);
        Assert.Contains("Node __own_n = Node();", cpp);
    }

    [Theory]
    [InlineData("public static Node? S; public static void U(Node? x) { S = x; }")] // stashes the argument
    [InlineData("public static Node? U(Node? x) { return x; }")]                    // returns the argument
    [InlineData("public static void U(ref Node? x) {}", "ref n")]                   // by-ref: callee may rebind/alias
    [InlineData("public static void U(Node x) {}")]                                 // by-value copy site (Tier 1)
    public void Argument_ParameterEscapes_FailsLoud(string helper, string arg = "n")
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp($$"""
            [ByVal] public class Node { public int V; }
            public static class H { {{helper}} }
            [ByVal] public class W { static int F() { Node? n = new Node(); H.U({{arg}}); return n.V; } }
            """));
        Assert.Contains("docs/memory.md", ex.Message);
    }

    [Theory]
    // no suspension at all - a frameless body materializes like a sync one
    [InlineData("public async Task<int> M() { Node? n = new Node(); n.V = 3; return n.V; }")]
    // used only before the await - the object never crosses the suspension
    [InlineData("public async Task<int> M() { Node? n = new Node(); int v = n.V; await Other(); return v; }")]
    // allocated and used entirely after the await - stays within the resumed group
    [InlineData("public async Task<int> M() { await Other(); Node? n = new Node(); return n.V; }")]
    public void PointerNew_AsyncNotCrossingSuspension_Materializes(string m)
    {
        // A materialized backing is a plain local in one state function; that is
        // sound whenever the pointer does not outlive a suspension (docs/memory.md).
        var cpp = Cpp($$"""
            using System.Threading.Tasks;
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class W { async Task<int> Other() { return 1; } {{m}} }
            """);
        Assert.Contains("Node __own_n = Node();", cpp);
    }

    [Theory]
    [InlineData("public int P { get { return V; } }", "return n.P;")]                             // full-body getter read
    [InlineData("public int P => V;", "int x = n.P; return x;")]                                  // expression-bodied
    [InlineData("public int P { get { return V; } set { V = value; } }", "n.P = 4; return n.P;")] // read and write
    public void Property_AccessorBorrows_Materializes(string member, string use)
    {
        // A property access is a getter/setter call on the receiver, analyzed like
        // any method (docs/memory.md) - so `n.P` behaves like `n.Get()`, not an
        // automatic escape.
        var cpp = Cpp($$"""
            [ByVal] public class Node { public int V; {{member}} }
            [ByVal] public class W { static int F() { Node? n = new Node(); {{use}} } }
            """);
        Assert.Contains("Node __own_n = Node();", cpp);
    }

    [Theory]
    [InlineData("public static Node? S; public int P { get { S = this; return V; } }", "return n.P;")]      // getter leaks this
    [InlineData("public static Node? S; public int P { get { return V; } set { S = this; } }", "n.P = 1;")] // setter leaks this
    [InlineData("public ref int P => ref V;", "n.P = 1;")]                                                  // a write through a ref the getter hands out
    public void Property_AccessorEscapes_FailsLoud(string member, string use)
    {
        // A property whose invoked accessor lets the receiver escape is no
        // different from a method that does (docs/memory.md).
        var ex = Assert.Throws<TranspileException>(() => Cpp($$"""
            [ByVal] public class Node { public int V; {{member}} }
            [ByVal] public class W { static int F() { Node? n = new Node(); {{use}} return 0; } }
            """));
        Assert.Contains("docs/memory.md", ex.Message);
    }

    [Fact]
    public void Indexer_ReadBorrows_Materializes()
    {
        // With the pointer-receiver deref fixed, an indexer read is an accessor
        // call on the receiver like any property - it borrows (docs/memory.md).
        var cpp = Cpp("""
            [ByVal] public class Node { public int V; public int this[int i] => V + i; }
            [ByVal] public class W { static int F() { Node? n = new Node(); return n[2]; } }
            """);
        Assert.Contains("Node __own_n = Node();", cpp);
        Assert.Contains("return (*n)[2];", cpp);
    }

    [Fact]
    public void Indexer_AccessorLeaks_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            [ByVal] public class Node { public int V; public static Node? S; public int this[int i] => (S = this).V; }
            [ByVal] public class W { static int F() { Node? n = new Node(); return n[0]; } }
            """));
        Assert.Contains("docs/memory.md", ex.Message);
    }

    [Fact]
    public void PointerNew_AsyncCrossesSuspension_FrameResident()
    {
        // The pointer is live across the await, so both it and its backing live in
        // the frame - reclaimed with the frame on completion and on the DrThrow
        // unwind: the backing stores into its slot, the pointer binds to its
        // address (docs/memory.md).
        var cpp = Cpp("""
            using System.Threading.Tasks;
            [ByVal] public class Node { public int V; }
            [ByVal] public class W { async Task<int> Other() { return 1; }
                public async Task<int> M() { Node? n = new Node(); n.V = 7; await Other(); return n.V; } }
            """);
        Assert.Contains("Node* n; Node __own_n;", cpp);   // both carried in the frame struct
        Assert.Contains("f.__own_n = Node();", cpp);      // backing constructs into its slot
        Assert.Contains("f.n = &f.__own_n;", cpp);        // pointer binds to the slot's address
    }

    [Theory]
    [InlineData("Node? f; void F() { f = new Node(); }")]                              // stored in a plain field
    [InlineData("static Node? F(int c) { if (c > 0) return new Node(); return null; }")] // mixed returns: not a producer
    [InlineData("Node? f = new Node();")]                                               // field initializer
    [InlineData("static Node? g = new Node();")]                                        // static field initializer
    [InlineData("static void F() { for (Node? n = new Node(); n.V < 3; n.V++) { } }")] // for-initializer
    [InlineData("static void F(Node? m) { Node? n = m ?? new Node(); }")]               // through a coalesce
    public void PointerNew_InNonLocalPosition_FailsLoud(string body)
    {
        // A `new` flowing into a pointer (T?) target that carries no ownership -
        // a plain field, a borrowing parameter, a return of a method whose
        // other returns disqualify it from producer inference, a field or
        // for-initializer (no materialization path), or any pointer target
        // reached through a conditional/coalesce/parentheses - must fail loud,
        // not emit a value where a pointer is required (docs/memory.md).
        var ex = Assert.Throws<TranspileException>(() => Cpp($$"""
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class W { {{body}} }
            """));
        Assert.Contains("docs/memory.md", ex.Message);
    }

    [Fact]
    public void TargetTypedNew_Local_Materializes()
    {
        // `T? x = new()` is the same owned allocation as `new T()`, materialized
        // consistently (docs/memory.md).
        var cpp = Cpp("""
            [ByVal] public class Node { public int V; }
            [ByVal] public class W { static int F() { Node? n = new(); n.V = 3; return n.V; } }
            """);
        Assert.Contains("Node __own_n = ", cpp);
        Assert.Contains("Node* n = &__own_n;", cpp);
    }

    [Theory]
    [InlineData("static Node? F(int c) { if (c > 0) return new(); return null; }")] // mixed returns: not a producer
    [InlineData("Node? f = new();")]                                                // field initializer
    public void TargetTypedNew_InNonLocalPosition_FailsLoud(string body)
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp($$"""
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class W { {{body}} }
            """));
        Assert.Contains("docs/memory.md", ex.Message);
    }

    [Theory]
    [InlineData("[ByVal] public class Node { public int V; public void Set(int v) { V = v; } }",
                "Node? n = new Node(); n.Set(3); return n.V;")]                        // written by a method on the owner
    [InlineData("[ByVal] public class Node { public int V; public Node() { Init(); } void Init() { V = 0; } }",
                "Node? n = new Node(); return n.V;")]                                   // written by a method the ctor calls
    [InlineData("[ByVal] public class Inner { public int X = 0; } [ByVal] public class Node { public Inner V; }",
                "Node? n = new Node(); return n.V.X;")]                                 // a by-value field is constructed
    [InlineData("[ByVal] public class Node { public int V; } public static class H { public static void Fill(Node? n) { n.V = 1; } }",
                "Node? n = new Node(); H.Fill(n); return n.V;")]                       // written through a callee the owner is passed to
    public void FieldInitializedIndirectly_IsNotFlagged(string types, string body)
    {
        // The read-before-write rider is the sound subset: a field written
        // through a method on the owner, through a method the constructor
        // calls, through a callee the owner is passed to, or by its own
        // by-value type's construction, is initialized - never a false positive.
        var cpp = Cpp($$"""
            {{types}}
            [ByVal] public class W { static int F() { {{body}} } }
            """);
        Assert.Contains("__own_n", cpp);
    }

    [Fact]
    public void UninitializedFieldRead_FailsLoud()
    {
        // The dialect leaves fields raw, so reading one that construction never
        // sets and the body never assigns is an uninitialized read (docs/memory.md).
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            [ByVal] public class Node { public int V; }
            [ByVal] public class W { static int F() { Node? n = new Node(); return n.V; } }
            """));
        Assert.Contains("never initialized", ex.Message);
    }

    [Theory]
    [InlineData("[ByVal] public class Node { public int V = 3; }")]                       // field initializer
    [InlineData("[ByVal] public class Node { public int V; public Node() { V = 0; } }")]  // constructor
    [InlineData("[ByVal] public class Node { public int V; public Node() : this(0) {} public Node(int a) { V = a; } }")] // this-chain
    public void FieldInitializedByConstruction_Materializes(string node)
    {
        var cpp = Cpp($$"""
            {{node}}
            [ByVal] public class W { static int F() { Node? n = new Node(); return n.V; } }
            """);
        Assert.Contains("Node __own_n = ", cpp);
    }

    [Fact]
    public void FieldWrittenBeforeRead_Materializes()
    {
        // A field the body assigns is backed, order-insensitively - the sound,
        // cheap subset (docs/memory.md).
        var cpp = Cpp("""
            [ByVal] public class Node { public int V; }
            [ByVal] public class W { static int F() { Node? n = new Node(); n.V = 5; return n.V; } }
            """);
        Assert.Contains("Node __own_n = Node();", cpp);
    }

    [Fact]
    public void PointerNew_AsyncAwaitedCtorArg_FailsLoud()
    {
        // The construction itself spans a suspension (an awaited ctor argument);
        // materialization does not model that, so it fails loud (docs/memory.md).
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            using System.Threading.Tasks;
            [ByVal] public class Node { public Node(int a) { V = a; } public int V; }
            [ByVal] public class W { async Task<int> Other() { return 3; }
                public async Task<int> M() { Node? n = new Node(await Other()); return n.V; } }
            """));
        Assert.Contains("docs/memory.md", ex.Message);
    }

    [Fact]
    public void FrameBacking_ConstructorArgument_KeepsItsSlotAlive()
    {
        // The backing's initializer reads its constructor arguments. The
        // liveness walk used to miss that read (found by CHECK_REFS over the
        // boot sample): `k` then looked dead after its definition, and a
        // same-typed variable written before the `new` could be colored into
        // its slot and clobber it.
        var cpp = Cpp("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class Part { public int V; public Part(int v) { V = v; } }
            [ByVal] public class W {
                public async Task<int> M(int a) {
                    int k = a + 1;
                    await Async.DelayTicks(1);
                    int j = a + 2;
                    Part? p = new Part(k);
                    await Async.DelayTicks(1);
                    return p.V + j; } }
            """);
        Assert.Contains("f.__own_p = Part(f.k);", cpp);
        Assert.Contains("int k;", cpp);
        Assert.Contains("int j;", cpp);
        Assert.DoesNotContain("_k_j", cpp);
        Assert.DoesNotContain("_j_k", cpp);
    }

    [Fact]
    public void UninitializedRead_SeesAConstructorInAnotherFile()
    {
        var made = new SourceFile("Made.cs", "public class Made { public int set; public int raw; public Made(int v) { set = v; } }");
        string Use(string field) => "public class W { static int F() { Made m = new Made(1); return m." + field + "; } }";
        new TranspilerDriver(new TranspilerOptions()).Transpile([made, new SourceFile("W.cs", Use("set"))]);
        var ex = Assert.Throws<TranspileException>(() =>
            new TranspilerDriver(new TranspilerOptions()).Transpile([made, new SourceFile("W.cs", Use("raw"))]));
        Assert.Contains("never initialized", ex.Message);
    }
}
