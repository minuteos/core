using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

// Inline members (docs/byref.md, mechanism A). samples/boot/KernelTest.cs executes these shapes under QEMU.
public class InlineMemberTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions());

    private string Cpp(string src)
        => string.Concat(_transpiler.Transpile(Parts + src, "W.cs").OutputFiles.Select(f => f.Content));

    private string Rejected(string src)
        => Assert.Throws<TranspileException>(() => Cpp(src)).Message;

    private const string Parts = """
        using MinuteOS.Attributes;
        [ByVal] public class Engine { public int rpm; public Engine(int r) { rpm = r; } public void Start() { rpm += 1; } }
        [ByVal] public class Shape { public int id; public virtual int Area() { return 0; } }
        [ByVal] public class Circle : Shape { public override int Area() { return 3; } }
        [ByVal] public class Pair
        {
            [Owned] Engine? a;
            public Pair(int x) { a = new Engine(x); }
        }

        """;

    [Fact]
    public void InitializerBorn_EmbedsTheObject_AndReadsItsAddress()
    {
        var cpp = Cpp("""
            [ByVal] public class Car { readonly Engine? e = new Engine(7); public void Go() { e.Start(); } }
            """);
        Assert.Contains("mutable Engine e = Engine(7);", cpp);
        Assert.Contains("(&e)->Start();", cpp);
        Assert.DoesNotContain("Engine* e", cpp);
    }

    [Fact]
    public void Read_IsGroupedOnlyWhereSomethingIsReachedThroughIt()
    {
        var cpp = Cpp("""
            [ByVal] public class Gear
            {
                int n;
                public int Teeth { get { return n; } set { n = value; } }
                public static int Count(Gear? g, int x) { return x; }
                public async System.Threading.Tasks.Task Run() { await MinuteOS.Async.DelayTicks(1); }
            }
            [ByVal] public class Box
            {
                readonly Gear? g = new Gear();
                public bool None() { return g == null; }
                public int Pass() { return Gear.Count(g, 1); }
                public void Set() { g.Teeth = 3; g.Teeth += 2; }
                public async System.Threading.Tasks.Task Go() { await g.Run(); n = 1; }
                int n;
            }
            """);
        Assert.Contains("return &g == NULL;", cpp);
        Assert.Contains("return Gear::Count(&g, 1);", cpp);
        Assert.Contains("(&g)->Teeth(3);", cpp);
        Assert.Contains("(&g)->Teeth((&g)->Teeth() + 2);", cpp);
        Assert.Contains("(&__self->g)->Run(&s1, __base)", cpp);
    }

    [Fact]
    public void Getter_IsAConstMemberFunction_AndStillReadsThePointer()
    {
        // the field was declared a pointer: constness of the container does
        // not reach the object, so the embedded storage is mutable
        var cpp = Cpp("""
            [ByVal] public class Car { readonly Engine? e = new Engine(7); public int Kick { get { e.Start(); return e.rpm; } } }
            """);
        Assert.Contains("mutable Engine e = Engine(7);", cpp);
    }

    [Fact]
    public void ConstructorBorn_IsRawStorage_ConstructedWhereTheAssignmentStands()
    {
        var cpp = Cpp("""
            [ByVal] public class Car
            {
                int scale;
                readonly Engine? e;
                public Car(int r) { scale = 2; this.e = new Engine(r * scale); }
                public void Go() { e.Start(); }
            }
            """);
        Assert.Contains("alignas(Engine) char e[sizeof(Engine)];", cpp);
        Assert.Contains("#include <new>", cpp);
        // in the body, after the statement its argument reads - not hoisted
        // into the member-init list
        Assert.Matches(@"scale = 2;\s+(#line[^\n]*\s+)?new \(this->e\) Engine\(r \* scale\);", cpp);
        Assert.Contains("((Engine*)e)->Start();", cpp);
    }

    [Fact]
    public void Storage_TakesTheCreatedType()
    {
        var cpp = Cpp("""
            [ByVal] public class Sign { readonly Shape? s = new Circle(); public int A() { return s.id; } }
            """);
        Assert.Contains("mutable Circle s = Circle();", cpp);
        // C# bound `id` against Shape; a Circle that hides it must not capture the read
        Assert.Contains("return static_cast<Shape*>(&s)->id;", cpp);
    }

    [Fact]
    public void TargetTypedNew_Embeds()
    {
        var cpp = Cpp("""
            [ByVal] public class Sign { readonly Shape? s = new(); public int A() { return s.id; } }
            """);
        Assert.Contains("mutable Shape s = Shape();", cpp);
    }

    [Fact]
    public void Static_IsRawStorage_ConstructedByInit_AheadOfInitMethods()
    {
        var results = _transpiler.Transpile(new[] { new SourceFile("W.cs", Parts + """
            [ByVal] public class Board
            {
                static readonly Engine? main = new Engine(5);
                [Init] public static void Setup() { main.Start(); }
            }
            """) });
        var cpp = string.Concat(results.SelectMany(r => r.OutputFiles).Select(f => f.Content));
        Assert.Contains("static char main[];", cpp);
        Assert.Contains("static void __cctor();", cpp);
        // bytes, not an Engine: the link fails on a dynamic initializer
        Assert.Contains("alignas(Engine) char Board::main[sizeof(Engine)];", cpp);
        Assert.Contains("void Board::__cctor()\n{\n    new (main) Engine(5);\n}", cpp);
        Assert.Contains("((Engine*)main)->Start();", cpp);
        Assert.Contains("#include <new>", cpp);
        Assert.Matches(@"minuteos_init\(\)\s*\{\s*Board::__cctor\(\);\s*Board::Setup\(\);", cpp);
    }

    [Fact]
    public void Static_IsImmortal_SoItsAddressMayTravel()
    {
        var cpp = Cpp("""
            [ByVal] public class Board
            {
                static readonly Engine? main = new Engine(5);
                public static Engine? Main() { return main; }
            }
            """);
        Assert.Contains("return (Engine*)main;", cpp);
    }

    [Fact]
    public void Static_OfItsOwnClass_IsTheSingleton()
    {
        // the storage is sized in the .cpp, so the class need not be complete
        // where the member is declared
        var cpp = Cpp("""
            [ByVal] public class Bus
            {
                static readonly Bus? instance = new Bus();
                int n;
                public static int N() { return instance.n; }
            }
            """);
        Assert.Contains("static char instance[];", cpp);
        Assert.Contains("alignas(Bus) char Bus::instance[sizeof(Bus)];", cpp);
    }

    [Fact]
    public void PartialContainer_IsRejected()
    {
        var msg = Rejected("""
            [ByVal] public partial class Board { static readonly Engine? main = new Engine(5); }
            [ByVal] public partial class Board { }
            """);
        Assert.Contains("partial type `Board`", msg);
    }

    [Fact]
    public void Static_InAGenericClass_IsRejected()
    {
        var msg = Rejected("[ByVal] public class Slot<T> { static readonly Engine? main = new Engine(5); }");
        Assert.Contains("static inline member `main`", msg);
    }

    [Fact]
    public void InheritedMember_ReadThroughBase_IsAnAddress_NotAPointerToMember()
    {
        var cpp = Cpp("""
            [ByVal] public class Chassis { protected readonly Engine? e = new Engine(1); }
            [ByVal] public class Car : Chassis { public void Go() { base.e.Start(); } }
            """);
        Assert.Contains("(&this->Chassis::e)->Start();", cpp);
    }

    [Fact]
    public void Drop_DescendsIntoAnInlineMember_ThatOwnsPoolBlocks()
    {
        var cpp = Cpp("""
            [ByVal] public class Rig
            {
                readonly Pair? p;
                readonly Pair? q = new Pair(2);
                readonly Engine? e = new Engine(1);
                public Rig(int x) { p = new Pair(x); }
            }
            public static class Rigs { public static Rig? Make() { return new Rig(1); } }
            [ByVal] public class W { static void F() { Rig? r = Rigs.Make(); } }
            """);
        // the embedded Pair has no block of its own: dropped, not released;
        // the embedded Engine holds nothing and is not visited
        Assert.Contains("inline void Rig::__drop(Rig* p) { Pair::__drop((Pair*)p->p); Pair::__drop(&p->q); }", cpp);
        Assert.Contains("Rig::__release(r);", cpp);
    }

    [Fact]
    public void VirtualCallOnAMember_Borrows_WhenNoOverrideKeepsTheReceiver()
    {
        var cpp = Cpp("[ByVal] public class Sign { readonly Shape? s = new Circle(); public int A() { return s.Area(); } }");
        Assert.Contains("return static_cast<Shape*>(&s)->Area();", cpp);
    }

    [Fact]
    public void NonReadonlyField_StaysAHeapNewError()
    {
        var msg = Rejected("[ByVal] public class Car { Engine? e = new Engine(1); }");
        Assert.Contains("carries no ownership", msg);
    }

    [Fact]
    public void ConstructorThatDoesNotBuildIt_IsRejected()
    {
        var msg = Rejected("""
            [ByVal] public class Car
            {
                readonly Engine? e;
                public Car() { e = new Engine(1); }
                public Car(int r) { }
            }
            """);
        Assert.Contains("inline member `e` exactly once", msg);
    }

    [Fact]
    public void ConditionalConstruction_IsRejected()
    {
        var msg = Rejected("""
            [ByVal] public class Car
            {
                readonly Engine? e;
                public Car(bool c) { e = new Engine(1); if (c) e = new Engine(2); }
            }
            """);
        Assert.Contains("inline member `e` is written", msg);
    }

    [Fact]
    public void InitializerAndConstructor_IsRejected()
    {
        var msg = Rejected("""
            [ByVal] public class Car
            {
                readonly Engine? e = new Engine(1);
                public Car() { e = new Engine(2); }
            }
            """);
        Assert.Contains("constructed exactly once", msg);
    }

    [Fact]
    public void RebindingAnInitializerBornMember_IsRejected()
    {
        var msg = Rejected("""
            [ByVal] public class Car
            {
                readonly Engine? e = new Engine(1);
                public Car(Engine? other) { e = other; }
            }
            """);
        Assert.Contains("inline member `e` is written", msg);
    }

    [Fact]
    public void TwoCreatedTypes_AreRejected()
    {
        var msg = Rejected("""
            [ByVal] public class Sign
            {
                readonly Shape? s;
                public Sign() { s = new Circle(); }
                public Sign(int x) { s = new Shape(); }
            }
            """);
        Assert.Contains("one type", msg);
    }

    [Fact]
    public void UseBeforeConstruction_IsRejected()
    {
        var msg = Rejected("""
            [ByVal] public class Car
            {
                readonly Engine? e;
                public Car() { e.Start(); e = new Engine(1); }
            }
            """);
        Assert.Contains("before its constructor assignment completes", msg);
    }

    [Fact]
    public void InstanceMember_MayNotEscapeItsContainer()
    {
        var msg = Rejected("""
            [ByVal] public class Car
            {
                readonly Engine? e = new Engine(1);
                static Engine? kept;
                public void Keep() { kept = e; }
            }
            """);
        Assert.Contains("inline member `e` escapes", msg);
    }

    [Fact]
    public void SelfEmbedding_IsRejected()
    {
        var msg = Rejected("""
            [ByVal] public class A { readonly B? b = new B(); }
            [ByVal] public class B { readonly A? a = new A(); }
            """);
        Assert.Contains("cycle", msg);
    }

    [Fact]
    public void StructContainer_IsRejected()
    {
        var msg = Rejected("public struct S { readonly Engine? e; public S(int r) { e = new Engine(r); } }");
        Assert.Contains("non-class type", msg);
        msg = Rejected("public struct S { static readonly Engine? e = new Engine(1); }");
        Assert.Contains("static inline member `e`", msg);
    }

    [Fact]
    public void ReturnBeforeConstruction_IsRejected()
    {
        var msg = Rejected("""
            [ByVal] public class Car
            {
                readonly Engine? e;
                public Car(bool c) { if (c) return; e = new Engine(1); }
            }
            """);
        Assert.Contains("leaves the constructor before inline member `e`", msg);
    }

    [Fact]
    public void EmbeddedTypeDeclaredAfterItsContainer_IsRejected()
    {
        var msg = Rejected("""
            [ByVal] public class Car { readonly Wheel? w = new Wheel(); }
            [ByVal] public class Wheel { }
            """);
        Assert.Contains("declare `Wheel` before `Car`", msg);
    }

    [Fact]
    public void ConstructorThatAssignsSomethingElse_IsRejected()
    {
        var msg = Rejected("""
            [ByVal] public class Car
            {
                readonly Engine? e;
                public Car() { e = new Engine(1); }
                public Car(Engine? other) { e = other; }
            }
            """);
        Assert.Contains("every constructor constructs it with `new Engine(...)`", msg);
    }
}
