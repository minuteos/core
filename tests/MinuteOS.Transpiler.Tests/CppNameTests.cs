using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

public class CppNameTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions { LineDirectives = false });

    private string Cpp(string src)
        => string.Concat(_transpiler.Transpile("using System.Threading.Tasks;\nusing MinuteOS;\nusing MinuteOS.Attributes;\n" + src, "W.cs")
            .OutputFiles.Select(f => f.Content));

    private string Rejected(string src)
        => Assert.Throws<TranspileException>(() => Cpp(src)).Message;

    [Fact]
    public void An_overload_is_called_by_the_name_of_the_one_CSharp_bound()
    {
        // C++ would promote the byte to int and call the other
        var cpp = Cpp("public class W { static uint Ov(ushort x) { return 0; } static uint Ov(int x) { return 1; } static uint M(byte b) { return Ov(b); } }");
        Assert.Contains("static unsigned Ov__ushort(uint16_t x)", cpp);
        Assert.Contains("static unsigned Ov__int(int x)", cpp);
        Assert.Contains("return Ov__ushort(b);", cpp);
    }

    [Fact]
    public void A_generic_body_calls_what_it_was_bound_to_whatever_it_is_instantiated_with()
    {
        var cpp = Cpp("public class W { static uint Ov<T>(T x) { return 0; } static uint Ov(uint x) { return 1; } "
            + "static uint Pick<T>(T x) { return Ov(x); } static uint M() { return Pick(5u); } }");
        Assert.Contains("return Ov__1_T(x);", cpp);
        Assert.Contains("static unsigned Ov__uint(unsigned x)", cpp);
        Assert.Contains("return Pick(5u);", cpp);
    }

    [Fact]
    public void A_member_that_hides_one_is_not_its_override()
    {
        var cpp = Cpp("public class A { public virtual uint M() { return 0; } } public class B : A { public new uint M() { return 1; } } "
            + "public class C : A { public override uint M() { return 2; } } public class W { static uint F(A a, B b) { return a.M() + b.M(); } }");
        Assert.Contains("virtual unsigned M__0()", cpp);
        Assert.Contains("unsigned M__0_in_B()", cpp);
        Assert.Contains("unsigned M__0() override { return 2; }", cpp);
        Assert.Contains("a->M__0()", cpp);
        Assert.Contains("b->M__0_in_B()", cpp);
    }

    [Fact]
    public void An_implementation_carries_the_name_its_interface_gives()
    {
        var cpp = Cpp("public interface I { uint Get(uint k); uint Get(byte k); } public class C : I { public uint Get(uint k) { return k; } public uint Get(byte k) { return 1; } } "
            + "public class W { static uint F(I? i, C c) { return i.Get(2u) + c.Get((byte)2); } }");
        Assert.Contains("virtual unsigned Get__uint(unsigned k) = 0;", cpp);
        Assert.Contains("unsigned Get__byte(uint8_t k) { return 1; }", cpp);
        Assert.Contains("i->Get__uint(2u)", cpp);
        Assert.Contains("c->Get__byte((uint8_t)2)", cpp);
    }

    [Fact]
    public void A_name_nothing_contests_is_emitted_as_written()
    {
        var cpp = Cpp("public class A { public uint Solo(uint x) { return x; } } public class B { public uint Solo(byte x) { return x; } } "
            + "public static class X { extension(A a) { public uint Twice() => a.Solo(1) * 2; } public static uint F(A a) { return a.Twice() + X.Twice(a); } }");
        Assert.DoesNotContain("__", cpp.Replace("__minute", "").Replace("__attribute__", ""));
    }

    [Fact]
    public void Async_overloads_have_a_frame_each()
    {
        var cpp = Cpp("public class W { public async Task<int> M(int a) { await Task.Yield(); return a; } public async Task<int> M(int a, int b) { await Task.Yield(); return a + b; } }");
        Assert.Contains("friend struct __frame_W_M__int;", cpp);
        Assert.Contains("friend struct __frame_W_M__int_int;", cpp);
    }

    [Fact]
    public void The_signature_tells_apart_whatever_CSharp_does()
    {
        var cpp = Cpp("using System; public unsafe class W { static void M(uint[] a) { } static void M(byte* p) { } static void M(delegate*<void> f) { } "
            + "static void M(Span<byte> s) { } static void M(ref uint r) { } static void M(uint r) { } static void M<T>() { } static void M() { } }");
        foreach (var name in new[] { "M__uint_arr(", "M__byte_ptr(", "M__fn_void(", "M__Span_byte(", "M__ref_uint(", "M__uint(", "M__1(", "M__0(" })
            Assert.Contains(name, cpp);
    }

    [Fact]
    public void An_explicit_implementation_has_its_interface_members_name()
    {
        var cpp = Cpp("public interface I { uint Get(uint k); uint Get(byte k); } public class C : I { uint I.Get(uint k) { return k; } uint I.Get(byte k) { return 1; } }");
        Assert.Contains("unsigned Get__uint(unsigned k) { return k; }", cpp);
        Assert.Contains("unsigned Get__byte(uint8_t k) { return 1; }", cpp);
    }

    [Fact]
    public void Where_the_signature_is_not_enough_the_declaring_type_says_the_rest()
    {
        var cpp = Cpp("public interface I { uint M(); } public class A : I { uint I.M() { return 1; } public uint M() { return 2; } }");
        Assert.Contains("virtual unsigned M__0_in_I() = 0;", cpp);
        Assert.Contains("unsigned M__0_in_I() { return 1; }", cpp);
        Assert.Contains("unsigned M__0_in_A() { return 2; }", cpp);
        var nested = Cpp("public class O<T> { public class In { } } public class W { static void M(O<int>.In a) { } static void M(O<long>.In a) { } }");
        Assert.Contains("M__O_int_In(", nested);
        Assert.Contains("M__O_long_In(", nested);
    }

    [Fact]
    public void An_explicit_type_argument_follows_the_name()
        => Assert.Contains("return Ov__1_T<unsigned>(x);", Cpp("public class W { static uint Ov<T>(T x) { return 0; } static uint Ov(uint x) { return 1; } static uint M(uint x) { return Ov<uint>(x); } }"));

    [Fact]
    public void What_the_emitter_names_by_hand_follows_too()
    {
        var cpp = Cpp("[ByVal] public class T { public async Task Pump(uint n) { await Async.DelayMs(n); } public async Task Pump(uint n, uint m) { await Async.DelayMs(n + m); } "
            + "public void Start(uint n) { KernelTask.Run(this, Pump, n); } "
            + "[Worker] async Task<uint> Crunch(uint seed) { await Async.DelayTicks(10); return seed; } [Worker] async Task<uint> Crunch(uint a, uint b) { await Async.DelayTicks(10); return a + b; } }");
        Assert.Contains("_drTaskRun(this, Pump__uint, n)", cpp);
        Assert.Contains("friend struct __wk_T_Crunch__uint;", cpp);
        Assert.Contains("friend struct __wk_T_Crunch__uint_uint;", cpp);

        var packed = Cpp("[Packed] [ByVal] public unsafe class Handle { internal byte* p; [Constexpr] internal Handle(byte* p) { this.p = p; } } "
            + "[ByVal] public unsafe class Pool { internal byte* data; internal Handle Get(nuint at) { if (data == null) { return default; } return new Handle(data + at); } "
            + "internal Handle Get(nuint at, nuint more) { if (data == null) { return default; } return new Handle(data + at + more); } }");
        Assert.Contains("_Get__nuint_impl(", packed);
        Assert.Contains("_Get__nuint_nuint_impl(", packed);

        var vectors = _transpiler.Transpile(new[]
        {
            new SourceFile("App.cs", "using MinuteOS.Attributes; public static class App { [Handler(1)] public static void Reset() { for (;;) { } } "
                + "[Handler(15)] public static void Tick() { } public static void Tick(uint n) { } }"),
        })[^1].OutputFiles.First(f => f.RelativePath.EndsWith("__vectors.g.cpp")).Content;
        Assert.Contains("(void*)&App::Tick__0,   // 15", vectors);
    }

    [Theory]
    [InlineData("public class P { public uint v; public P(ushort x) { v = x; } public P(int x) { v = 1; } } public class W { static P F(byte b) { return new P(b); } }", "cast it to `ushort`")]
    [InlineData("public class P { public uint v; public P(uint a, ushort x) { v = x; } public P(uint a, int x) { v = 1; } } public class W { static P F(byte b) { return new P(x: b, a: 1); } }", "names a parameter out of its position")]
    [InlineData("public class A { } public class C { public uint v; public C(A? a) { v = 1; } public C(long x) { v = 2; } } public class W { static C F() { return new C(null); } }", "cast it to `A?`")]
    [InlineData("public class C { public uint v; public C(string s) { v = 1; } public C(bool b) { v = 2; } } public class W { static C F() { return new C(\"abc\"); } }", "cast it to `string`")]
    [InlineData("public struct V { public static implicit operator V(long x) => default; } public class C { public uint v; public C(V a) { v = 1; } public C(int x) { v = 2; } } "
        + "public class W { static C F(long k) { return new C(k); } }", "cast it to `V`")]
    [InlineData("public class C { public uint v; public C(in ushort x) { v = 1; } public C(int x) { v = 2; } } public class W { static C F(byte b) { return new C(b); } }", "cast it to `ushort`")]
    [InlineData("public class C { public uint v; public C(int x) { v = 1; } public C(ulong x) { v = 2; } public C(uint x) { v = 3; } } public class W { static C F() { return new C(sizeof(int)); } }", "cast it to `int`")]
    [InlineData("public class C { public uint v; public C(uint x) { v = 1; } public C(long x) { v = 2; } } public class W { static C F() { return new C(4000000000); } }", "cast it to `uint`")]
    [InlineData("[ByVal] public class B { public uint this[long i] => 1; } [ByVal] public class D : B { public uint this[int i] => 2; } public class W { static uint F(D? d, long k) { return d[k]; } }", "`D.this[int]` at")]
    [InlineData("[ByVal] public class P { public uint v; public P(ushort x) { v = x; } public P(int x) { v = 1; } public P(byte a, byte b) : this(a) { } }", "cast it to `ushort`")]
    [InlineData("public struct V { public uint v; public static V operator +(V a, long b) { return a; } public static V operator +(V a, uint b) { return a; } } "
        + "public class W { static V F(V a, uint u, int i) { a += u + i; return a; } }", "cast it to `long`")]
    [InlineData("public struct V { public uint v; public static implicit operator V(ushort x) { return default; } public static implicit operator V(int x) { return default; } } "
        + "public class W { static V F(byte b) { V v = b; return v; } }", "a conversion declared in the type it makes")]
    [InlineData("public struct V { public uint v; public static implicit operator byte(V x) => 0; public static implicit operator int(V x) => 1; } "
        + "public class W { static long F(V v) { long x = v; return x; } }", "cast it to `int`")]
    [InlineData("[ByVal] public class P { public uint this[int i] => 0; public uint this[uint i] => 1; } public class W { static uint F(P p, ushort k) { return p[k]; } }", "cast it to `int`")]
    [InlineData("public struct V { public uint v; public static V operator +(V a, long b) { return a; } public static V operator +(V a, uint b) { return a; } } "
        + "public class W { static V F(V a, uint u, int i) { return a + (u + i); } }", "cast it to `long`")]
    [InlineData("public class C { public uint v; public C(long x) { v = 1; } public C(uint x) { v = 2; } } public class W { const uint A = 5; const int B = -1; static C F() { return new C(A + B); } }", "cast it to `long`")]
    [InlineData("public enum E { Z } public class A { } public class C { public uint v; public C(E e) { v = 1; } public C(A? a) { v = 2; } } public class W { static C F() { return new C(0); } }", "cast it to `E`")]
    [InlineData("public struct V { public uint v; public V(long x) { v = (uint)x; } public static implicit operator long(V a) => a.v; } public class W { static V F(V a) { return new V(a); } }", "which C++ copies instead")]
    [InlineData("public struct V { public uint v; public V(uint x) { v = x; } public static implicit operator V(uint x) => new V(100u); } public class W { static V F(uint u) { V a = u; return a; } }", "a conversion declared in the type it makes")]
    [InlineData("[ByVal] public class B { public static uint operator +(B a, long k) => 1; } [ByVal] public class D : B { public static uint operator +(D a, int k) => 2; } "
        + "public class W { static uint G<T>(T d, long k) where T : B { return d + k; } }", "is of a type parameter")]
    [InlineData("public class B { public uint P => 1; } public class D : B { public new uint P => 2; }", "`D.P` at")]
    [InlineData("[ByVal] public class B { public uint this[long i] => 1; } [ByVal] public class D : B { public uint this[int i] => 2; }", "`D.this[int]` at")]
    [InlineData("public class C { public uint v; public C(params uint[] xs) { v = 1; } public C(long a) { v = 2; } } public class W { static C F(uint u) { return new C(u); } }", "has another overload")]
    [InlineData("public class C { public uint v; public C(int x) { v = 1; } public C(long x) { v = 2; } } public class W { static C F() { return new C(-2147483648); } }", "cast it to `int`")]
    public void What_Cpp_names_is_given_the_type_it_was_bound_with(string src, string why)
        => Assert.Contains(why, Rejected(src));

    [Theory]
    [InlineData("public class W { static uint F(C c) { return c.Pick(1, m: 2); } } public class C { public uint Pick(uint n, uint m) { return n + m; } }", "Pick(1, 2)")]
    [InlineData("[ByVal] public class P { public uint v; public P(bool x) { v = 1; } public P(int x) { v = 2; } } public class W { static P F(int a, int b) { return new P(a == b); } }", "P(a == b)")]
    [InlineData("[ByVal] public class P { public uint v; public P(uint x) { v = 1; } public P(int x) { v = 2; } } public class W { static P F() { return new P(-1); } }", "P(-1)")]
    [InlineData("[ByVal] public class P { public uint v; public P(string s) { v = 1; } public P(uint x) { v = 2; } } public class W { static P F() { return new P(\"abc\"); } }", "P(\"abc\")")]
    [InlineData("public struct V { public uint v; public void operator +=(uint k) { v += k; } } public class W { static V F(V a) { a += 3u; return a; } }", "a += 3u")]
    public void What_Cpp_would_choose_alike_is_left_alone(string src, string emitted) => Assert.Contains(emitted, Cpp(src));

    [Theory]
    [InlineData("public interface I { uint M(); } public class A : I { public uint M() { return 1; } } public class B : A, I { public new uint M() { return 2; } }",
        "both stand for `I.M()`, which has one name in C++")]
    [InlineData("public class A { [CppName(\"f\")] public virtual uint M() { return 1; } } public class B : A { [CppName(\"f\")] public new uint M() { return 2; } }",
        "the one that hides would override the other")]
    // `C` makes one function of `I.M` and `J.M`, so what `L` gives `J` would override what `K` gave `I`
    [InlineData("public interface I { uint M(); } public interface J { uint M(); } public class C : I, J { public uint M() { return 1; } } "
        + "public class K : I { public uint M() { return 2; } } public class L : K, J { uint J.M() { return 3; } }", "the derived one would override or hide the other")]
    [InlineData("public interface J { uint M(); } public class Base { public virtual uint M() { return 2; } } public class C : Base, J { public override uint M() { return 1; } } "
        + "public class L : Base, J { uint J.M() { return 3; } }", "the derived one would override or hide the other")]
    [InlineData("public interface I { uint M(); } public interface J { uint M(); } public class C : I, J { public uint M() { return 1; } } "
        + "public class P : I { uint I.M() { return 2; } } public class Q : P, J { public uint M() { return 3; } }", "the derived one would override or hide the other")]
    [InlineData("public interface I { uint P { get; } } public class A : I { uint I.P => 1; } public class B : A, I { public uint P => 2; }", "the derived one would override or hide the other")]
    [InlineData("using System; public class A : IEquatable<A> { public bool Equals(A? o) => true; } public class B : A, IEquatable<B> { public bool Equals(B? o) => false; }",
        "the derived one would override or hide the other")]
    [InlineData("using System; public struct A : IEquatable<ushort>, IEquatable<int> { public bool Equals(ushort x) => true; public bool Equals(int x) => false; }",
        "which has one name in C++")]
    public void Two_functions_Cpp_has_one_of_are_refused(string src, string why) => Assert.Contains(why, Rejected(src));

    [Fact]
    public void A_getter_is_a_function_of_its_propertys_name()
    {
        var cpp = Cpp("public class B { public uint Count() { return 1; } } public class D : B { public new uint Count => 2; } public class W { static uint F(D d) { return d.Count(); } }");
        Assert.Contains("unsigned Count__0() { return 1; }", cpp);
        Assert.Contains("return d->Count__0();", cpp);
    }

    [Fact]
    public void A_name_found_in_an_enclosing_or_imported_type_is_the_one_bound()
    {
        var cpp = Cpp("public interface I { uint Ov(long x); } public class Outer { static uint Ov(int x) { return 1; } "
            + "public class Inner : I { uint I.Ov(long x) { return 2; } public uint F(int i) { return Ov(i); } } }");
        Assert.Contains("return Ov__int(i);", cpp);
        Assert.Contains("unsigned Ov__long(int64_t x) { return 2; }", cpp);
        var imported = Cpp("using static U; public static class U { public static uint Ov(int x) { return 1; } public static uint Size => 7; } "
            + "public interface I { uint Ov(long x); uint Size(); } public class D : I { uint I.Ov(long x) { return 2; } uint I.Size() { return 3; } public uint F(int i) { return Ov(i) + Size; } }");
        Assert.Contains("return U::Ov(i) + U::Size();", imported);
    }

    [Theory]
    [InlineData("public class B { public uint n; public void M() { n = 5; } } public class D : B { public class M { } public uint F() { M(); return n; } }", "M__0();")]
    [InlineData("public class B { public uint n; public void D() { n = 5; } } public class D : B { public uint F() { D(); return n; } }", "D__0();")]
    [InlineData("public unsafe class B { protected delegate*<int, uint> Ov; } public interface I { uint Ov(long x); } public unsafe class D : B, I { uint I.Ov(long x) { return 2; } public uint F() { return Ov(1); } }",
        "unsigned Ov__long(int64_t x) { return 2; }")]
    [InlineData("public interface I { uint Size(); } public class Outer { static uint Size => 7; public class Inner : I { uint I.Size() { return 2; } public uint F() { return Size; } } }",
        "unsigned Size__0() { return 2; }")]
    public void A_method_gives_way_to_whatever_else_Cpp_would_find_by_its_name(string src, string emitted) => Assert.Contains(emitted, Cpp(src));

    [Theory]
    [InlineData("using static Native; [CppName(\"NativeNs\")] public static class Native { public static extern uint Rd(uint a); } public class W { static uint F(uint a) { return Rd(a); } }", "return Rd(a);")]
    [InlineData("public class Seg { } public class Base<T> { protected static uint S(int x) { return 1; } } public class Outer : Base<Seg> { public class Inner { public uint F() { return S(1); } } }", "return S(1);")]
    public void What_a_bare_name_reaches_already_is_left_bare(string src, string emitted) => Assert.Contains(emitted, Cpp(src));

    [Fact]
    public void Init_order_goes_by_the_name_as_written()
    {
        var init = _transpiler.Transpile(new[]
        {
            new SourceFile("A.cs", "using MinuteOS.Attributes; public static class A { [Handler(1)] public static void Reset() { for (;;) { } } "
                + "[Init] public static void Setup() { } [Init] public static void SetupB() { } public static void Setup(uint n) { } }"),
        }).SelectMany(r => r.OutputFiles).First(f => f.RelativePath.EndsWith("__init.g.cpp")).Content;
        Assert.InRange(init.IndexOf("A::Setup__0();"), 0, init.IndexOf("A::SetupB();"));
    }

    [Theory]
    [InlineData("public class B { public virtual uint P => 1; } public class D1 : B { public override uint P => 2; } public class D2 : D1 { public override uint P => 3; }", "unsigned P() const { return 3; }")]
    [InlineData("public class W { static uint M(string? s) { return 1; } static uint M(uint x) { return 2; } }", "M__string(")]
    [InlineData("public class Stream { } public class Deco : Stream { public Deco(Stream? s) { } public static Deco Wrap(Deco? d) { return new Deco(d); } }", "Deco(d)")]
    [InlineData("[ByVal] public class S { } [ByVal] public class D : S { public D(S? s) { } public static D Wrap(D? d) { return new D(d); } }", "D(d)")]
    [InlineData("public class W { static uint M(System.Array a) { return 1; } static uint M(uint x) { return 2; } }", "M__Array(")]
    public void Ordinary_code_is_not_caught_by_the_refusals(string src, string emitted) => Assert.Contains(emitted, Cpp(src));

    [Fact]
    public void What_CSharp_declares_by_itself_is_no_second_declaration()
        => Assert.Null(Record.Exception(() => Cpp("public record class R(uint X); public record class R2(uint X, uint Y) : R(X);")));

    [Fact]
    public void What_the_program_does_not_emit_contests_nothing()
        => Assert.Contains("bool Equals(A* other)", Cpp("public class A { public uint n; public bool Equals(A other) { return other.n == n; } public uint ToString(uint k) { return k; } }"));

    [Fact]
    public void The_receiver_and_the_hidden_generic_are_part_of_the_signature()
    {
        var blocks = Cpp("public class A { } public class B { } public static class X { extension(A a) { public uint Foo() => 1; } extension(B b) { public uint Foo() => 2; } }");
        Assert.Contains("Foo__A(A* a)", blocks);
        Assert.Contains("Foo__B(B* b)", blocks);
        var hidden = Cpp("public class A { public uint M<T>(T x) { return 1; } } public class B : A { public new uint M<T>(T x) { return 2; } }");
        Assert.Contains("unsigned M__1_T(T x)", hidden);
        Assert.Contains("unsigned M__1_T_in_B(T x)", hidden);
    }

    [Fact]
    public void A_cast_settles_what_Cpp_would_choose()
        => Assert.Contains("P((uint16_t)b)", Cpp("[ByVal] public class P { public uint v; public P(ushort x) { v = x; } public P(int x) { v = 1; } } "
            + "public class W { static P F(byte b) { return new P((ushort)b); } }"));

    [Fact]
    public void Two_names_that_mangle_alike_are_refused()
        => Assert.Contains("would both be `M__Seg_in_W` to `W` in C++", Rejected("namespace A { public class Seg { } } namespace B { public class Seg { } } "
            + "public class W { static void M(A.Seg s) { } static void M(B.Seg s) { } }"));
}
