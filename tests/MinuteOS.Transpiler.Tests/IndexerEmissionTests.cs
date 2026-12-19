using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

public class IndexerEmissionTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions());

    [Fact]
    public void IndexerAccess_DerefsPointerReceiver()
    {
        // A class indexer is `operator[]` on the value class; on a `T?` (= T*)
        // receiver bare `n[i]` is C++ pointer subscript and bypasses the operator,
        // so the receiver is dereferenced (the same discipline member access uses
        // with `->`). A value receiver and a raw pointer subscript are unchanged.
        var h = _transpiler.Transpile("""
            using System;
            [ByVal] public class Node { public int V; public int this[int i] => V; }
            [ByVal] public class W
            {
                public static int Val(Node x) { return x[0]; }
                public static int Ptr(Node? n) { return n[0]; }
                public static unsafe byte Raw(byte* b) { return b[0]; }
            }
            """, "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("return x[0];", h);       // value: operator[] on the value
        Assert.Contains("return (*n)[0];", h);    // pointer: deref, then operator[]
        Assert.Contains("return b[0];", h);       // raw pointer: a genuine subscript
    }
}
