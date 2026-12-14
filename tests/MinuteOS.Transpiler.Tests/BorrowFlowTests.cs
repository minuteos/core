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

    private const string Cars = """
        using MinuteOS.Attributes;
        public class Engine { public int rpm; public Engine(int r) { rpm = r; } public int Rpm() { return rpm; } }
        public class Car
        {
            [Owned] Engine? owned;
            readonly Engine? fitted = new Engine(2);
            public Car() { owned = new Engine(1); }
            public Engine? Owned => owned;
            public Engine? Fitted() { return fitted; }
        }
        public static class Cars { public static Car? Make() { return new Car(); } }

        """;

    [Fact]
    public void BorrowedReturn_OfAHeldField_IsUsableWhereTheReceiverIs()
    {
        var cpp = Cpp(Cars + "public class W { static int F() { Car? c = Cars.Make(); return c.Owned.Rpm() + c.Fitted().Rpm(); } }");
        Assert.Contains("Engine* Owned() const { return owned; }", cpp);
        Assert.Contains("Engine* Fitted() { return (&fitted); }", cpp);
        // the value is read before the owner is released
        Assert.Matches(@"int __ret = [^;]*;\s+Car::__release\(c\);\s+return __ret;", cpp);
    }

    [Fact]
    public void BorrowedReturn_MayNotOutliveTheReceiver()
    {
        var msg = Rejected(Cars + "public class W { static Engine? F() { Car? c = Cars.Make(); return c.Owned; } }");
        Assert.Contains("owned local `c`", msg);
        Assert.Contains("escapes via `c`", msg);
    }

    [Fact]
    public void BorrowedReturn_ThroughABorrowedParameter_MakesTheParameterEscape()
    {
        // Peek hands the caller part of its argument, so the argument is not caged
        var msg = Rejected(Cars + """
            public class W
            {
                static Engine? kept;
                static Engine? Peek(Car? c) { return c.Fitted(); }
                static void F() { Car? c = Cars.Make(); kept = Peek(c); }
            }
            """);
        Assert.Contains("escapes via `c`", msg);
    }

    // a container that may live by value: its member is embedded and holds no pool block
    private const string Vans = """
        public class Engine { public int rpm = 0; public int Rpm() { return rpm; } }
        public class Van { readonly Engine? fitted = new Engine(); public Engine? Fitted() { return fitted; } public Engine? Motor => fitted; }

        """;

    [Theory]
    [InlineData("static Engine? F() { Van v = new Van(); return v.Fitted(); }")]          // a by-value local
    [InlineData("static Engine? kept; static void F(Van v) { kept = v.Motor; }")]         // a by-value parameter
    [InlineData("static Engine? F() { return new Van().Fitted(); }")]                     // a temporary
    [InlineData("static Engine? F() { var v = new Van(); return v.Fitted(); }")]          // `var` of a value
    public void BorrowedReturn_OfAByValueReceiver_MayNotOutliveIt(string body)
    {
        // nothing tracks a by-value object's name, so its borrow is checked where it is taken
        var msg = Rejected(Vans + "public class W { " + body + " }");
        Assert.Contains("hands out part of the by-value", msg);
    }

    [Fact]
    public void BorrowedReturn_OfAByValueReceiver_UsedInPlace_Borrows()
    {
        var cpp = Cpp(Vans + "public class W { static int F() { Van v = new Van(); return v.Fitted().Rpm() + v.Motor.Rpm(); } }");
        Assert.Contains("v.Fitted()->Rpm()", cpp);
    }

    [Fact]
    public void BorrowedReturn_Discarded_IsABorrow()
    {
        var cpp = Cpp(Cars + "public class W { static void F() { Car? c = Cars.Make(); c.Fitted(); } }");
        Assert.Contains("c->Fitted();", cpp);
    }

    [Theory]
    [InlineData("public virtual Engine? Get() { return e; }")]                 // dispatch could run another body
    [InlineData("public Engine? Get() { System.Func<Engine?> f = () => e; return f(); }")]   // a closure outlives the call
    [InlineData("public static Engine? Of(Box? b) { return b.e; }")]            // not the receiver's own field
    public void HeldField_ReturnedAnyOtherWay_StillEscapes(string member)
    {
        var msg = Rejected($$"""
            using MinuteOS.Attributes;
            public class Engine { public int rpm = 0; }
            public class Box { readonly Engine? e = new Engine(); {{member}} }
            """);
        Assert.Contains("inline member `e` escapes", msg);
    }
}
