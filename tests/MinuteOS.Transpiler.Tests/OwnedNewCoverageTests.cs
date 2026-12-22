using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

// Characterization coverage for Tier-0 materialization behaviors not pinned by
// OwnedNewTests: closures, by-ref/out arguments, this-as-argument, and multiple
// owned locals in one body.
public class OwnedNewCoverageTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions());

    private string Cpp(string src)
        => _transpiler.Transpile(src, "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;

    [Fact]
    public void Lambda_CapturesOwnedPointer_FailsLoud()
    {
        // A lambda captures locals by reference ([&]); if the closure outlives the
        // frame the captured owned pointer (and its backing) dangle, so any use of
        // the pointer inside a closure must escape (docs/memory.md).
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            using System;
            [ByVal] public class Node { public int V = 0; }
            public static class H { public static void Use(Func<int> f) {} }
            [ByVal] public class W { static void F() { Node? n = new Node(); Func<int> f = () => n.V; H.Use(f); } }
            """));
        Assert.Contains("docs/memory.md", ex.Message);
    }

    [Fact]
    public void OwnedAsRefArgument_FailsLoud()
    {
        // `ref n` hands the callee the caller's pointer variable to rebind - an escape.
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            [ByVal] public class Node { public int V = 0; }
            public static class H { public static void U(ref Node? x) {} }
            [ByVal] public class W { static int F() { Node? n = new Node(); H.U(ref n); return n.V; } }
            """));
        Assert.Contains("docs/memory.md", ex.Message);
    }

    [Fact]
    public void ThisPassedAsArgument_FromBorrowingMethod_Materializes()
    {
        // A method that passes `this` to a function that only borrows it does not
        // let the receiver escape, so an object using that method materializes.
        var cpp = Cpp("""
            [ByVal] public class Node { public int V = 0; static void Sink(Node? x) {} public int Get() { Sink(this); return V; } }
            [ByVal] public class W { static int F() { Node? n = new Node(); return n.Get(); } }
            """);
        Assert.Contains("Node __own_n = Node();", cpp);
        Assert.Contains("return n->Get();", cpp);
    }

    [Fact]
    public void PointerArg_ToByValueParameter_FailsLoud()
    {
        // A T? (pointer) argument to a by-value T parameter passes a pointer where
        // a value is required; the dialect inserts no deref, so rather than emit
        // broken `U(n)` it fails loud (docs/dialect.md).
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            [ByVal] public class Node { public int V = 0; }
            public static class H { public static void U(Node x) {} }
            [ByVal] public class W { static void F(Node? n) { H.U(n); } }
            """));
        Assert.Contains("by-value parameter", ex.Message);
    }

    [Theory]
    [InlineData("public static void U(Node? x) {}")]   // pointer param: a pointer is expected
    [InlineData("public static void U(object x) {}")]  // object -> void*: a pointer is accepted
    public void PointerArg_ToPointerOrObjectParameter_Ok(string helper)
    {
        // The guard fires only for a by-value user-class parameter - a pointer or
        // an object (void*) target takes the pointer as-is.
        var cpp = Cpp($$"""
            [ByVal] public class Node { public int V = 0; }
            public static class H { {{helper}} }
            [ByVal] public class W { static void F(Node? n) { H.U(n); } }
            """);
        Assert.Contains("H::U(n)", cpp);
    }

    [Fact]
    public void DerivedIntoBaseLocal_BackingIsCreatedType_NotSliced()
    {
        // The backing must be the created type, not the declared base - otherwise
        // `Node __own_n = Derived()` slices to the base subobject. The pointer keeps
        // the declared type (a Derived* upcasts to Node*).
        var cpp = Cpp("""
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class Derived : Node { }
            [ByVal] public class W { static int F() { Node? n = new Derived(); n.V = 3; return n.V; } }
            """);
        Assert.Contains("Derived __own_n = Derived();", cpp);
        Assert.Contains("Node* n = &__own_n;", cpp);
    }

    [Fact]
    public void DerivedIntoAbstractBaseLocal_Materializes()
    {
        // An abstract base can't be a value local, so a backing typed as the base
        // would not compile; the concrete created type does.
        var cpp = Cpp("""
            [ByVal] public abstract class Node { public int V = 0; }
            [ByVal] public class Derived : Node { }
            [ByVal] public class W { static int F() { Node? n = new Derived(); n.V = 3; return n.V; } }
            """);
        Assert.Contains("Derived __own_n = Derived();", cpp);
    }

    [Fact]
    public void TwoSameNamedOwnedLocals_CrossingSuspension_GetDistinctFrameFields()
    {
        // Two owned locals named `n` in disjoint scopes, both frame-resident, must
        // get distinct backing fields - the frame struct is flat, so a raw-name
        // backing collides (a duplicate field that would not compile).
        var cpp = Cpp("""
            using System.Threading.Tasks;
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class W { async Task<int> X() { return 1; }
                public async Task<int> M() { int r = 0;
                    { Node? n = new Node(); n.V = 1; await X(); r += n.V; }
                    { Node? n = new Node(); n.V = 2; await X(); r += n.V; }
                    return r; } }
            """);
        Assert.Contains("Node __own_n;", cpp);
        Assert.Contains("Node __own_n_2;", cpp);   // disambiguated, no duplicate field
    }

    [Fact]
    public void NameofOwned_IsNotAnEscape_Materializes()
    {
        // `nameof(n)` is a compile-time string; it never reads the pointer, so it
        // must not count as an escape.
        var cpp = Cpp("""
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class W { static string F() { Node? n = new Node(); n.V = 1; return nameof(n); } }
            """);
        Assert.Contains("Node __own_n = Node();", cpp);
        Assert.Contains("\"n\"", cpp);
    }

    [Fact]
    public void MultipleOwnedLocals_EachMaterialize()
    {
        var cpp = Cpp("""
            [ByVal] public class Node { public int V; }
            [ByVal] public class W { static int F() { Node? a = new Node(); a.V = 1; Node? b = new Node(); b.V = 2; return a.V + b.V; } }
            """);
        Assert.Contains("Node __own_a = Node();", cpp);
        Assert.Contains("Node* a = &__own_a;", cpp);
        Assert.Contains("Node __own_b = Node();", cpp);
        Assert.Contains("Node* b = &__own_b;", cpp);
    }

    [Fact]
    public void ByValueField_MethodReturningThis_IsAnEscape()
    {
        // `n.V` is a borrow of n, but V is embedded by value: a method on it
        // that hands out `this` hands out an interior pointer into the backing.
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            [ByVal] public class Inner { public int X = 0; public Inner? Self() { return this; } }
            [ByVal] public class Node { public Inner V = new Inner(); }
            public static class G { public static Inner? S; }
            [ByVal] public class W { static void F() { Node? n = new Node(); G.S = n.V.Self(); } }
            """));
        Assert.Contains("escapes", ex.Message);
    }

    [Fact]
    public void ByValueField_ValueUses_StillBorrow()
    {
        // Reading through, writing, copying out and passing by value never take
        // the embedded object's address - all borrows.
        var cpp = Cpp("""
            [ByVal] public class Inner { public int X = 0; public int Get() { return X; } }
            [ByVal] public class Node { public Inner V = new Inner(); }
            public static class H { public static void Take(Inner v) {} }
            [ByVal] public class W { static int F() { Node? n = new Node(); n.V.X = 2; Inner c = n.V; H.Take(n.V); return n.V.Get() + n.V.X; } }
            """);
        Assert.Contains("Node __own_n = Node();", cpp);
    }

    [Fact]
    public void ExtensionMethod_StashingReceiver_IsAnEscape()
    {
        // A reduced extension call's receiver is parameter 0 of a static method,
        // not `this`: the summary must analyze that parameter, or a body that
        // stores the receiver reads as a borrow and the backing dangles.
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            [ByVal] public class Node { public int V = 0; }
            public static class Ext { public static Node? S; public static void Stash(this Node? x) { S = x; } }
            [ByVal] public class W { static int F() { Node? n = new Node(); n.Stash(); return n.V; } }
            """));
        Assert.Contains("escapes", ex.Message);
    }

    // an extension block's receiver is the block's parameter, in the member's form and in its holder's
    [Theory]
    [InlineData("n.Stash();")]
    [InlineData("Ext.Stash(n);")]
    public void ExtensionBlock_StashingReceiver_IsAnEscape(string call)
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp($$"""
            [ByVal] public class Node { public int V = 0; }
            public static class Ext { public static Node? S; extension(Node? x) { public void Stash() { S = x; } } }
            [ByVal] public class W { static int F() { Node? n = new Node(); {{call}} return n.V; } }
            """));
        Assert.Contains("escapes", ex.Message);
    }

    [Fact]
    public void ExtensionBlock_StaticMember_TakesItsArgumentsWhereTheyStand()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            [ByVal] public class Node { public int V = 0; }
            public static class Ext { public static Node? S; extension(Node) { public static void Stash(Node? a) { S = a; } } }
            [ByVal] public class W { static int F() { Node? n = new Node(); Ext.Stash(n); return n.V; } }
            """));
        Assert.Contains("escapes", ex.Message);
    }

    [Fact]
    public void ATaskTheKernelStarts_KeepsWhatItIsStartedWith()
    {
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            using System.Threading.Tasks; using MinuteOS;
            [ByVal] public class Node { public int V = 0; }
            public class W { async Task Later(Node? n) { await Task.Yield(); n.V = 1; } void F() { Node? n = new Node(); KernelTask.Run(this, Later, n); } }
            """));
        Assert.Contains("escapes", ex.Message);
    }

    [Fact]
    public void ExtensionMethod_BorrowingReceiver_Materializes()
    {
        var cpp = Cpp("""
            [ByVal] public class Node { public int V = 0; }
            public static class Ext { public static int Get(this Node? x) { return x.V; } }
            [ByVal] public class W { static int F() { Node? n = new Node(); return n.Get(); } }
            """);
        Assert.Contains("Node __own_n = Node();", cpp);
    }

    [Fact]
    public void ExtensionMethod_StashingSecondParameter_IsAnEscape()
    {
        // The reduced symbol's parameter list excludes the receiver while the
        // declaration's includes it; the summary must not analyze the wrong one.
        var ex = Assert.Throws<TranspileException>(() => Cpp("""
            [ByVal] public class Node { public int V = 0; }
            [ByVal] public class Other { public int Z = 0; }
            public static class Ext { public static Node? S; public static void Keep(this Other? o, Node? n) { S = n; } }
            [ByVal] public class W { static int F(Other? o) { Node? n = new Node(); o.Keep(n); return n.V; } }
            """));
        Assert.Contains("escapes", ex.Message);
    }
}
