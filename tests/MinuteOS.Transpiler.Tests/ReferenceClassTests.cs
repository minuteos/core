using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

public class ReferenceClassTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions { LineDirectives = false });

    private string Cpp(string src)
        => string.Concat(_transpiler.Transpile(src, "W.cs").OutputFiles.Select(f => f.Content));

    private string Rejected(string src)
        => Assert.Throws<TranspileException>(() => Cpp(src)).Message;

    private const string Engine = "public class Engine { public int rpm = 0; public void Start() { rpm = 1; } public int Rpm() { return rpm; } }\n";

    [Theory]
    [InlineData("Engine spare;", "Engine* spare;")]
    [InlineData("Engine? maybe;", "Engine* maybe;")]
    [InlineData("static Engine last;", "static Engine* last;")]
    [InlineData("readonly Engine own = new Engine();", "mutable Engine own = Engine();")]
    [InlineData("static Engine Pick(Engine a, Engine? b) { return b ?? a; }", "static Engine* Pick(Engine* a, Engine* b) { return b ?: a; }")]
    [InlineData("public W Self() { return this; }", "W* Self() { return this; }")]
    [InlineData("static int Read(Engine e) { return e.rpm + e.Rpm(); }", "return e->rpm + e->Rpm();")]
    public void Member_OfAReferenceClassType_IsAPointer(string member, string emitted)
        => Assert.Contains(emitted, Cpp(Engine + "public class W { " + member + " }"));

    [Theory]
    [InlineData("Engine e = new Engine(); e.Start(); return e.Rpm();", "Engine __own_e = Engine();", "Engine* e = &__own_e;")]
    [InlineData("var e = new Engine(); return e.Rpm();", "Engine __own_e = Engine();", "auto e = &__own_e;")]
    [InlineData("Engine e = a; e = b; return e.Rpm();", "Engine* e = a;", "e = b;")]
    [InlineData("var e = a; return e.Rpm();", "auto e = a;", "e->Rpm()")]
    [InlineData("return (a == b ? 1 : 0) + (a != null ? 2 : 0);", "a == b ? 1 : 0", "a != NULL ? 2 : 0")]
    [InlineData("Engine e = default; return e == null ? 1 : 0;", "Engine* e = {};", "e == NULL")]
    [InlineData("return Use(new Engine());", "_temporary(Engine())", "Use(")]
    public void Local_OfAReferenceClassType_NamesAnObject(string body, string first, string second)
    {
        var cpp = Cpp(Engine + "public class W { static int Use(Engine e) { return e.Rpm(); } static int F(Engine a, Engine b) { " + body + " } }");
        Assert.Contains(first, cpp);
        Assert.Contains(second, cpp);
    }

    [Fact]
    public void ByValClass_KeepsTheValueModel_BesideAReferenceClass()
    {
        var cpp = Cpp(Engine + """
            [ByVal] public class Val { public int v; public Engine near; public Val? next; }
            public struct Slot { public Engine held; }
            public static class Util { public static Engine First(Val v, Slot s) { Val copy = v; return copy.near ?? s.held; } }
            """);
        Assert.Contains("Engine* near;", cpp);
        Assert.Contains("Val* next;", cpp);
        Assert.Contains("Engine* held;", cpp);
        Assert.Contains("static Engine* First(Val v, Slot s)", cpp);
        Assert.Contains("Val copy = v;", cpp);
    }

    [Fact]
    public void NativeStub_AndGenericArgument_KeepTheirOwnShape()
    {
        var cpp = Cpp(Engine + """
            [CppName("Hw")] public class Hw { public extern int Read(); }
            public class Box<T> { public T item; }
            public class W { static int F(Hw h, Hw? p, Box<Engine> b) { return h.Read() + p.Read() + b.item.Rpm(); } }
            """);
        Assert.Contains("static int F(Hw h, Hw* p, Box<Engine*>* b)", cpp);
        Assert.Contains("h.Read()", cpp);
        Assert.Contains("p->Read()", cpp);
        Assert.Contains("b->item->Rpm()", cpp);
    }

    [Theory]
    [InlineData("public bool Same(W o) { return this == o; }", "return this == o;")]
    [InlineData("public bool Live() { return this != null; }", "return this != NULL;")]
    [InlineData("public int Read() { W me = this; object any = this; return me == any ? 1 : 0; }", "W* me = this;")]
    [InlineData("static W[] all; public void Join() { all[0] = this; }", "all[0] = this;")]
    public void This_OfAReferenceClass_IsThePointer(string member, string emitted)
        => Assert.Contains(emitted, Cpp("public class W { " + member + " }"));

    [Fact]
    public void TypeParameter_ConstrainedToAReferenceClass_IsThePointerItsArgumentIs()
    {
        var cpp = Cpp(Engine + """
            public class Pool<T> where T : Engine { public T held; public T? spare; public int Go() { return held.Rpm() + spare.Rpm(); } }
            public class W { static int R<T>(T x) where T : Engine { return x.Rpm(); } static int F(Pool<Engine> p, Engine e) { return p.Go() + R(e); } }
            """);
        Assert.Contains("T held;", cpp);
        Assert.Contains("T spare;", cpp);
        Assert.Contains("held->Rpm()", cpp);
        Assert.Contains("x->Rpm()", cpp);
        Assert.Contains("Pool<Engine*>* p", cpp);
    }

    [Fact]
    public void Object_OfAReferenceClass_IsSpelledWithTheClass_NotThePointer()
    {
        var cpp = Cpp(Engine + """
            public class Car { [Owned] Engine e; public Car() { e = new Engine(); } public int Go() { return e.Rpm(); } }
            public static class Cars { public static Car Make() { return new Car(); } }
            public class Twin { readonly Engine a = new Engine(); public int Sum() { return a.Rpm(); } }
            public class W { static readonly Twin shared = new Twin(); static int F() { Car c = Cars.Make(); return c.Go() + shared.Sum(); } }
            """);
        Assert.Contains("return new (::MemPoolGet<Car>()->Alloc()) Car();", cpp);
        Assert.Contains("e = new (::MemPoolGet<Engine>()->Alloc()) Engine();", cpp);
        Assert.Contains("inline void Car::__drop(Car* p) { ::MemPoolGet<Engine>()->Free(p->e); }", cpp);
        Assert.Contains("static void __release(Car* p) { __drop(p); ::MemPoolGet<Car>()->Free(p); }", cpp);
        Assert.Contains("Car::__release(c);", cpp);
        Assert.Contains("alignas(Twin) char W::shared[sizeof(Twin)];", cpp);
    }

    [Fact]
    public void ClassInsideANativeStub_IsPartOfTheStub()
    {
        var cpp = Cpp("""
            [CppName("Hw")] public class Hw { public class Reg { public extern int Read(); } public extern Reg First(); }
            [ByVal] public class Mine : Hw.Reg { }
            public class W { static int F(Hw h, Hw.Reg r) { Hw.Reg c = r; return c.Read() + h.First().Read(); } }
            """);
        Assert.Contains("static int F(Hw h, Hw::Reg r)", cpp);
        Assert.Contains("Hw::Reg c = r;", cpp);
    }

    [Theory]
    [InlineData("static unsafe Engine F(void* p) { return MinuteOS.Ptr.Cast<Engine>(p); }", "Ptr.Cast<Engine>` at W.cs: (", "on `Engine`, a reference class")]
    [InlineData("static int F() { return System.Runtime.CompilerServices.Unsafe.SizeOf<Engine>(); }", "Unsafe.SizeOf<Engine>", "on `Engine`, a reference class")]
    [InlineData("public static W operator +(W a, W b) { return a; }", "operator at W.cs: (", "declared on `W`, a reference class")]
    [InlineData("public static implicit operator int(W w) => 1;", "operator at W.cs: (", "declared on `W`, a reference class")]
    [InlineData("public Engine P { get; } = new Engine();", "heap `new Engine` at W.cs: (", "flows into a pointer")]
    [InlineData("static Engine[] all; static void F() { all[0] = new Engine(); }", "heap `new Engine` at W.cs: (", "flows into a pointer")]
    [InlineData("static int F() { var e = new Engine(); object o = e; return o == null ? 1 : 0; }", "heap `new Engine` at W.cs: (", "escapes via `e`")]
    public void ReferenceClass_IsRefused_WhatTheModelForbids(string member, string named, string said)
    {
        var message = Rejected(Engine + "public class W { " + member + " }");
        Assert.Contains(named, message);
        Assert.Contains(said, message);
    }

    [Theory]
    [InlineData("[ByVal] public class Base { } public class Derived : Base { }", "`Derived`", "is a reference class and derives from `Base`, a [ByVal] class")]
    [InlineData("[ByVal] public class Old { } [CppName(\"Nat\")] public class Nat : Old { } public class Derived : Nat { }", "`Derived`", "is a reference class and derives from `Old`, a [ByVal] class")]
    [InlineData("public class Base { } [ByVal] public class Derived : Base { }", "`Derived`", "is a [ByVal] class and derives from `Base`, a reference class")]
    public void Hierarchy_OfTwoModels_IsRefused(string source, string named, string said)
    {
        var message = Rejected(source);
        Assert.Contains(named, message);
        Assert.Contains(said, message);
        Assert.Contains("W.cs: (", message);
    }

    [Theory]
    [InlineData("public class Base { } public class Derived : Base { }")]
    [InlineData("[ByVal] public class Base { } [ByVal] public class Derived : Base { }")]
    [InlineData("using MinuteOS.Attributes; [CppName(\"Hw\")] public class Hw { } public class Derived : Hw { } [ByVal] public class Other : Hw { }")]
    [InlineData("using MinuteOS.Attributes; [Exception] public class Fault : System.Exception { public Fault(int c) { } }")]
    public void Hierarchy_OfOneModel_OrOverANativeBase_IsAccepted(string source) => Cpp(source);
}
