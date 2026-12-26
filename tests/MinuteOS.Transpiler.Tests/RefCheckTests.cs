using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

public class RefCheckTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions { CheckRefs = true });

    private void Checked(string members)
        => _transpiler.Transpile("""
            using System.Threading.Tasks;
            public class Leaf { public async Task<uint> Get(uint n) { await Task.Yield(); return n; } }
            public class W {
            static readonly Leaf leaf = new Leaf();

            """ + members + "\n}", "W.cs");

    [Fact]
    public void AwaitedCall_ReadsAFramedReceiverOnce()
        => Checked("static async Task<uint> Twice() { Leaf l = leaf; uint a = await l.Get(1); uint b = await l.Get(2); return a + b; }");

    [Fact]
    public void NamedArgument_LabelIsNotARead()
        => Checked("static async Task<uint> Named(uint k) { uint n = k; uint r = await leaf.Get(n: n); return r + n; }");

    [Fact]
    public void StoreThatPrintsItsPlaceTwice_IsOneUse()
        => Checked("enum E { X = 1, Y = 2 } static async Task<E> Step() { E m = E.X; m |= (E)await leaf.Get(1); m++; uint n = 1; n += await leaf.Get(2); return m + (int)n; }");

    [Fact]
    public void AwaitedStore_WritesAFramedTarget()
        => Checked("static async Task<uint> Late() { uint x; x = await leaf.Get(1); return x; }");
}
