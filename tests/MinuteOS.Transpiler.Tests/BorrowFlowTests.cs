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
        public class Shape { public int id; public virtual int Area() { return id; } }
        public class Circle : Shape { public override int Area() { return 3; } }

        """;

    [Fact]
    public void VirtualCall_Borrows_WhenNoImplementationKeepsTheReceiver()
    {
        var cpp = Cpp(Shapes + "public class W { static int F() { Shape? s = new Circle(); return s.Area(); } }");
        Assert.Contains("Circle __own_s = Circle();", cpp);
        Assert.Contains("s->Area()", cpp);
    }

    [Fact]
    public void VirtualCall_Escapes_WhenAnyOverrideKeepsTheReceiver()
    {
        // the static type is Shape and the object a Circle, but the summary is
        // the slot's: Square's override may run for some other caller's object
        var msg = Rejected(Shapes + """
            public class Square : Shape { public static Shape? last; public override int Area() { last = this; return 4; } }
            public class W { static int F() { Shape? s = new Circle(); return s.Area(); } }
            """);
        Assert.Contains("escapes via `s`", msg);
    }

    [Fact]
    public void VirtualCall_ThroughAnOverride_JoinsTheWholeSlot()
    {
        var msg = Rejected(Shapes + """
            public class Square : Shape { public static Shape? last; public override int Area() { last = this; return 4; } }
            public class W { static int F() { Circle? s = new Circle(); return s.Area(); } }
            """);
        Assert.Contains("escapes via `s`", msg);
    }

    [Fact]
    public void AbstractSlot_Borrows_ThroughItsImplementations()
    {
        var cpp = Cpp("""
            public abstract class Shape { public abstract int Area(); }
            public class Circle : Shape { public override int Area() { return 3; } }
            public class W { static int F() { Shape? s = new Circle(); return s.Area(); } }
            """);
        Assert.Contains("Circle __own_s = Circle();", cpp);
    }

    [Fact]
    public void VirtualCall_PassingAnArgument_JoinsTheParameterSummary()
    {
        var msg = Rejected("""
            public class Item { public int v; }
            public class Sink { public virtual void Take(Item? i) { } }
            public class Keeper : Sink { Item? kept; public override void Take(Item? i) { kept = i; } }
            public class W { static void F(Sink? s) { Item? i = new Item(); s.Take(i); } }
            """);
        Assert.Contains("escapes via `i`", msg);
    }

    [Fact]
    public void InterfaceCall_StillEscapes()
    {
        var msg = Rejected("""
            public interface IShape { int Area(); }
            public class Circle : IShape { public int Area() { return 3; } }
            public class W { static int F(IShape? k) { Circle? c = new Circle(); return Use(c); } static int Use(IShape? s) { return s.Area(); } }
            """);
        Assert.Contains("escapes via `c`", msg);
    }
}
