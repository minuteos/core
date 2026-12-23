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
    [InlineData("public class P { public uint v; public P(uint a, ushort x) { v = x; } public P(uint a, int x) { v = 1; } } public class W { static P F(byte b) { return new P(x: b, a: 1); } }", "names a parameter out of its position")]
    [InlineData("public class B { public uint P => 1; } public class D : B { public new uint P => 2; }", "`D.P` at")]
    [InlineData("namespace A { public class Seg { } } namespace B { public class Seg { } } public class C { public C(A.Seg s) { } public C(B.Seg s) { } }", "would both take `ctor__Seg`")]
    public void What_no_name_can_settle_is_refused(string src, string why)
        => Assert.Contains(why, Rejected(src));

    [Theory]
    [InlineData("public class P { public uint v; public P(ushort x) { v = x; } public P(int x) { v = 1; } } public class W { static P F(byte b) { return new P(b); } }", "P(P::ctor__ushort(), b)")]
    [InlineData("public class C { public uint v; public C(in ushort x) { v = 1; } public C(int x) { v = 2; } } public class W { static C F(byte b) { return new C(b); } }", "C(C::ctor__ref_ushort(), b)")]
    [InlineData("public class C { public C(params uint[] xs) { } public C(uint a, uint b, uint c) { } }", "C(ctor__uint_uint_uint, unsigned a, unsigned b, unsigned c)")]
    [InlineData("[ByVal] public class P { public uint v; public P(ushort x) { v = x; } public P(int x) { v = 1; } public P(byte a, byte b) : this(a) { } }", "P(ctor__byte_byte, uint8_t a, uint8_t b) : P(P::ctor__ushort(), a)")]
    [InlineData("[ByVal] public class B { public uint v; public B() { } public B(D d) { v = 1; } } [ByVal] public class D : B { }", "B(ctor__D, D d)")]
    // where C++ constructs with nothing, C# would have called the one of all optional parameters
    [InlineData("[ByVal] public class B { public uint v; public B(uint x = 0) { v = x; } public B(string s) { v = 1; } } [ByVal] public class D : B { public D() { } }",
        "B() : B(ctor__uint()) { }")]
    // a struct or an interface is what an object of the class may be given as, and C++ would copy it
    [InlineData("public interface IFoo { } [ByVal] public class X : IFoo { public uint v; public X() { v = 1; } public X(IFoo? f) { v = 9; } public static X F(X a) { return new X(a); } }",
        "return X(X::ctor__IFoo(), ")]
    [InlineData("[ByVal] public class Q { public uint v; public Q() { } public Q(Q? o) { v = 9; } }", "Q(ctor__Q, ")]
    // `{ 1, 2 }` would make a `P` by the other constructor, for C++'s copy to take
    [InlineData("[ByVal] public class P { public uint w; public P(int[] a) { w = 1; } public P(int a, int b) { w = 2; } public static P F() { return new P([1, 2]); } }",
        "return P(P::ctor__int_arr(), { 1, 2 });")]
    // with its tag `X(B)` takes two arguments, and `{}` would be its tag
    [InlineData("public struct Y { } [ByVal] public class B { } [ByVal] public class X : B { public uint v; public X(B o) { v = 1; } public X(Y y, B z) { v = 2; } "
        + "public static X F(B b) { return new X(default, b); } }", "return X(X::ctor__Y_B(), (Y){}, b);")]
    [InlineData("[ByVal] public class B { public uint v; } [ByVal] public class D : B { public D(B b) { v = b.v; } public static D F(D d) { return new D(d); } }", "D(D::ctor__B(), d)")]
    [InlineData("public struct S { public uint v; public S(ref S o) { v = o.v + 1; } public static S F(S a) { return new S(ref a); } }", "S(S::ctor__ref_S(), a)")]
    [InlineData("[ByVal] public class Box<T> { public T held; public Box(T x) { held = x; } } public class W { static Box<uint> F() { return new Box<uint>(5u); } }",
        "Box<unsigned>(typename Box<unsigned>::ctor__T(), 5u)")]
    public void A_constructor_Cpp_has_a_rival_for_takes_a_tag_of_its_own(string src, string emitted) => Assert.Contains(emitted, Cpp(src));

    [Theory]
    [InlineData("[ByVal] public class P { public uint v; public P(uint x) { v = x; } public P(uint x, uint y) { v = y; } } public class W { static P F() { return new P(1, 2); } }", "return P(1, 2);")]
    [InlineData("public struct Tok { public Tok() { } } [ByVal] public class Timeout { public uint v; public Timeout(Tok t) { v = 0; } public static Timeout F(Tok t) { return new Timeout(t); } }", "return Timeout(t);")]
    [InlineData("[ByVal] public class B { public uint v; public B(uint x = 0) { v = x; } } [ByVal] public class D : B { public D() { } }", "D() {  }")]
    public void A_constructor_Cpp_has_no_rival_for_is_left_as_written(string src, string emitted) => Assert.Contains(emitted, Cpp(src));

    [Theory]
    [InlineData("[ByVal] public class B { public uint this[long i] => 1; } [ByVal] public class D : B { public uint this[int i] => 2; } public class W { static uint F(D? d, long k) { return d[k]; } }",
        "return d->get_Item__long(k);")]
    [InlineData("[ByVal] public class P { public uint this[int i] => 0; public uint this[uint i] => 1; } public class W { static uint F(P p, ushort k) { return p[k]; } }", "return p.get_Item__int(k);")]
    [InlineData("public unsafe struct Buf { public byte* p; public ref byte this[int i] => ref p[i]; public byte this[uint i] { get { return p[i]; } } } "
        + "public unsafe class W { static void F(Buf b, uint k) { b[1] = b[k]; b[2] += 1; } }", "b.get_Item__int(1) = b.get_Item__uint(k);")]
    [InlineData("[ByVal] public class P { public uint this[int i] => 0; } public class W { static uint F(P p, ushort k) { return p[k]; } }", "return p[k];")]
    // an interface's or a base's indexer is named with the one that implements or overrides it
    [InlineData("public interface I { uint this[int i] { get; } } public class D : I { public uint this[int i] => 3; public uint this[uint i] => 2; }",
        "unsigned get_Item__int(int i) const { return 3; }")]
    [InlineData("public interface I { uint this[int i] { get; } } public class X : I { public uint this[int i] => 3; public uint this[uint i] => 2; } "
        + "public class B { public uint this[int i] => 1; } public class D : B, I { } public class W { static uint F(D d) { return d[0]; } }", "return d->get_Item__int(0);")]
    [InlineData("[ByVal] public class B { public virtual uint this[int i] => 1; public uint this[uint i] => 2; } [ByVal] public class D : B { public override uint this[int i] => 3; }",
        "unsigned get_Item__int(int i) const override { return 3; }")]
    // a `const` function hands the field out by reference
    [InlineData("[ByVal] public class B { public uint n; public ref uint this[int i] => ref n; public uint this[uint i] => 0; }", "mutable unsigned n;")]
    public void An_indexer_its_class_sees_another_of_is_a_named_getter(string src, string emitted) => Assert.Contains(emitted, Cpp(src));

    [Theory]
    [InlineData("public struct V { public static implicit operator V(long x) => default; } public class C { public uint v; public C(V a) { v = 1; } public C(int x) { v = 2; } } "
        + "public class W { static C F(long k) { return new C(k); } }", "V::op_Implicit__long_V(k)")]
    [InlineData("public struct V { public uint v; public static V operator +(V a, long b) { return a; } public static V operator +(V a, uint b) { return a; } } "
        + "public class W { static V F(V a, uint u, int i) { return a + (u + i); } }", "return V::op_Addition__V_long(a, u + i);")]
    [InlineData("public struct V { public uint v; public static implicit operator V(ushort x) { return default; } public static implicit operator V(int x) { return default; } } "
        + "public class W { static V F(byte b) { V v = b; return v; } }", "V v = V::op_Implicit__ushort_V(b);")]
    [InlineData("public struct V { public uint v; public static implicit operator byte(V x) => 0; public static implicit operator int(V x) => 1; } "
        + "public class W { static long F(V v) { long x = v; return x; } }", "int64_t x = V::op_Implicit__V_int(v);")]
    [InlineData("public struct V { public static implicit operator int(V x) => 1; } public class W { static byte F(V v) { return (byte)v; } }", "return (uint8_t)V::op_Implicit__V_int(v);")]
    [InlineData("public struct V { public static implicit operator uint(V x) => 1; public static explicit operator V(int x) => default; } "
        + "public class W { static uint F(long k, V v) { uint r = (V)k; return r + (V)v; } }", "auto&& __t3 = V::op_Implicit__V_uint(__t2);")]
    [InlineData("[ByVal] public class B { public static uint operator +(B a, long k) => 1; } [ByVal] public class D : B { public static uint operator +(D a, int k) => 2; } "
        + "public class W { static uint G<T>(T d, long k) where T : B { return d + k; } }", "return B::op_Addition__B_long(d, k);")]
    [InlineData("[ByVal] public class Ring<T> { public uint n; public static bool operator ==(Ring<T> a, Ring<T> b) => a.n == b.n; public static bool operator !=(Ring<T> a, Ring<T> b) => !(a == b); } "
        + "public class W { static bool F(Ring<uint> a, Ring<uint> b) { return a != b; } }", "return Ring<unsigned>::op_Inequality(a, b);")]
    [InlineData("public struct V { public uint v; public static V operator -(V a) => a; public static explicit operator V(int x) => default; } public class W { static V F(long k) { return -(V)k; } }",
        "return V::op_UnaryNegation(V::op_Explicit__int_V((int)k));")]
    [InlineData("public class Outer { public struct V { public uint x; public static bool operator ==(V a, V b) => a.x == b.x; public static bool operator !=(V a, V b) => a.x != b.x; } } "
        + "public class W { static bool F(Outer.V a, Outer.V b) { return a == b; } }", "return Outer::V::op_Equality(a, b);")]
    [InlineData("public struct Box<T> { public T v; public static implicit operator T(Box<T> b) => b.v; } public class W { static uint F(Box<uint> b) { uint x = b; return x; } }",
        "unsigned x = Box<unsigned>::op_Implicit__Box_T_T(b);")]
    // the cast that stays is broken across lines
    [InlineData("public struct V { public static explicit operator int(V x) => 1; } public class W { static long F(V v) { long l = (long\n )v; return l; } }",
        "V::op_Explicit__V_int(v)")]
    public void An_operator_or_a_conversion_is_called_by_its_name(string src, string emitted) => Assert.Contains(emitted, Cpp(src));

    [Theory]
    [InlineData("a += 3u; a += 4;", "a = V::op_Addition(a, 3u);")]
    [InlineData("a++; ++a; var b = ++a;", "auto b = a = V::op_Increment(a);")]
    [InlineData("h.P += 1;", "h->P(V::op_Addition(h->P(), 1));")]
    [InlineData("h.next.f += 2;", "h->next->f = V::op_Addition(h->next->f, 2);")]
    [InlineData("a -= 3u;", "a.op_SubtractionAssignment(3u);")]
    [InlineData("s[i] += 1u;", "s[i] = V::op_Addition(s[i], 1u);")]
    [InlineData("for (a += 1u; ; a++) { }", "for (;; a = V::op_Increment(a))")]
    public void A_compound_write_stores_what_the_named_operator_returns(string body, string emitted)
        => Assert.Contains(emitted, Cpp(Stepped + "public class W { static void F(V a, H h, System.Span<V> s, int i) { " + body + " } }"));

    // generic code reaches `+` through the type parameter, which C++ resolves where the template is used: the operator stays beside its function
    [Fact]
    public void An_operator_that_implements_one_of_an_interface_is_both()
    {
        var stepped = Cpp("public struct V : System.Numerics.IIncrementOperators<V>, System.Numerics.IAdditionOperators<V, V, V> { public uint v; "
            + "public static V operator ++(V a) { a.v++; return a; } static V System.Numerics.IAdditionOperators<V, V, V>.operator +(V a, V b) => a; }");
        // C# stores what `++` returns, where C++'s own steps its operand
        Assert.Contains("friend V& operator++(V& a) { return a = V::op_Increment__fn(a); }", stepped);
        Assert.Contains("friend V operator++(V& a, int) { V was = a; a = V::op_Increment__fn(a); return was; }", stepped);
        Assert.Contains("friend V operator+(V a, V b) { return V::op_Addition__fn(a, b); }", stepped);

        var cpp = Cpp("public struct V : System.Numerics.IAdditionOperators<V, V, V> { public uint v; public static V operator +(V a, V b) { a.v += b.v; return a; } } "
            + "public class W { static T Twice<T>(T a) where T : System.Numerics.IAdditionOperators<T, T, T> { return a + a; } static V F(V x) { return Twice(x + x); } }");
        Assert.Contains("friend V operator+(V a, V b) { return V::op_Addition__fn(a, b); }", cpp);
        Assert.Contains("= a + a;", cpp);
        Assert.Contains("V::op_Addition__fn(x, x)", cpp);
    }

    [Fact]
    public void A_generic_method_reached_through_a_dependent_base_keeps_its_type_arguments()
    {
        var cpp = Cpp("[ByVal] public class G<T> { public uint GM<U>(int x) { return 1; } public static uint Stat<U>(int x) { return 1; } } "
            + "[ByVal] public class D<T> : G<T> { public uint F() { return GM<long>(5) + Stat<long>(5); } }");
        Assert.Contains("= this->template GM<int64_t>(5);", cpp);
        Assert.Contains("= G<T>::template Stat<int64_t>(5);", cpp);
    }

    [Fact]
    public void An_alias_of_an_operators_type_is_written_as_the_type()
        => Assert.Contains("return V::op_Addition(a, b);", Cpp("using VV = V; public struct V { public static V operator +(V a, V b) => a; } public class W { static V F(V a, V b) { return a + b; } }"));

    [Fact]
    public void A_property_reached_through_a_dependent_base_is_written_through_it()
        => Assert.Contains("this->Level(5);", Cpp("[ByVal] public class G<T> { public uint n; public uint Level { get { return n; } set { n = value; } } } "
            + "[ByVal] public class D<T> : G<T> { public void F() { Level = 5; } }"));

    [Fact]
    public void An_extension_called_with_type_arguments_keeps_them()
        => Assert.Contains("X::template Size<int64_t>(h, 5)", Cpp("public class H { } public static class X { public static uint Size<U>(this H h, U u) { return 1; } } "
            + "public class W { static uint F(H h) { return h.Size<long>(5); } }"));

    [Fact]
    public void An_operator_of_a_type_a_member_is_named_like_is_reached_from_the_root()
        => Assert.Contains("return ::V::op_Addition(a, b);", Cpp("public struct V { public static uint operator +(V a, V b) => 1; } public class W { public int V; static uint F(V a, V b) { return a + b; } }"));

    [Fact]
    public void A_step_whose_value_nothing_takes_is_a_statement()
        => Assert.Contains("t = V::op_Increment(t);", Cpp(Stepped + "public class W { static V t; static void M() => t++; }"));

    [Theory]
    [InlineData("var b = a++;", "leaves the value from before the step")]
    [InlineData("Get().f += 1;", "would be evaluated twice")]
    [InlineData("h.Next.f += 1;", "would be evaluated twice")]
    [InlineData("s[i++] += 1u;", "would be evaluated twice")]
    [InlineData("h.R += 1u;", "would be evaluated twice")]
    [InlineData("var t = new V[2]; t[a] += 1u;", "would be evaluated twice")]
    [InlineData("h?.f += 1u;", "writes what `?.` reached")]
    [InlineData("var b = a -= 3u;", "is used for its value")]
    [InlineData("if (a && a) { }", "is reached through `&&` or `||`")]
    [InlineData("foreach (uint x in new V[2]) { }", "converts each element where no call can stand")]
    [InlineData("V? n = a; var b = n + 1u;", "is lifted over a nullable operand")]
    [InlineData("V? n = a; var b = (uint?)n;", "is lifted over a nullable operand")]
    public void An_operator_no_call_can_stand_for_is_refused(string body, string why)
        => Assert.Contains(why, Rejected(Stepped + "public class W { static H? Get() { return null; } static void F(V a, H h, System.Span<V> s, int i) { " + body + " } }"));

    [Theory]
    [InlineData("static void F(Walk w) { foreach (uint x in w) { } }", "`w` at W.cs: (3,320)-(3,321) is walked by `GetEnumerator` in C#, where the emitted loop calls `begin` and `end` of `Walk`")]
    [InlineData("static void F<T>(T w) where T : System.Collections.Generic.IEnumerable<uint> { foreach (uint x in w) { } }", "`begin` and `end` of `T`")]
    [InlineData("static void F(Far f) { foreach (uint x in f) { } }", "`begin` and `end` of `Far`")]
    public void A_foreach_walks_nothing_of_the_programs(string member, string what)
        => Assert.Contains(what, Rejected("public struct Walk { public Walk GetEnumerator() { return this; } public bool MoveNext() { return false; } public uint Current => 0; } "
            + "[CppName(\"NList\")] public class Near { public Walk GetEnumerator() { return default; } } [ByVal] public class Far : Near { } public class W { " + member + " }"));

    [Theory]
    [InlineData("public class W { static uint F(uint @x) { return @x; } }", "`@x` at W.cs: (3,")]
    [InlineData("public class W { static uint F(uint x) { return x; } static uint G() { return F(@x: 1); } }", "`@x` at W.cs: (3,")]
    [InlineData("public class W { static uint a\\u0062c; }", "is not spelled as the name it is")]
    [InlineData("public class W { static uint __x; }", "`__x` at W.cs: (3,")]
    [InlineData("public class W { static uint F() { uint __t0 = 1; return __t0; } }", "begins with `__`")]
    [InlineData("public class W { static extern void __drop(W p); }", "begins with `__`")]
    [InlineData("public class A { [ExternC] public static void hook() { } } public class B { [ExternC] public static void hook() { } }", "are both the C function `hook`")]
    public void A_name_is_what_it_is_written_as(string src, string why)
        => Assert.Contains(why, Rejected(src));

    [Fact]
    public void The_pool_is_the_global_one_and_the_native_side_keeps_its_names()
    {
        var cpp = Cpp("public class Seg { public uint n; } public class Pl { public void Free(Seg? p) { } } "
            + "[CppName(\"NativeRegs\")] public class N { public uint __pad; } [CppName(\"NativeE\")] public enum E { __first } "
            + "public class W { [Owned] Seg seg; public W() { seg = new Seg(); } static Pl? MemPoolGet<T>() { return null; } "
            + "[ExternC] public static void __aeabi_x() { } [CppName(\"__WFI\")] static extern void __Wfi(uint __x); [CppName(\"__nat\")] static uint __n; "
            + "static uint F(N? n) { __Wfi(__n); return n.__pad + (uint)E.__first; } }");
        Assert.Contains("::MemPoolGet<Seg>()->Free(p->seg);", cpp);
        Assert.Contains("extern \"C\" void __aeabi_x();", cpp);
        Assert.Contains("__WFI(__nat);", cpp);
        Assert.Contains("n->__pad", cpp);
    }

    [Fact]
    public void A_foreach_walks_an_array_a_span_and_a_native_type()
        => Assert.Contains("for (auto x : s)", Cpp("public struct It { public bool MoveNext() { return false; } public uint Current => 0; } "
            + "[CppName(\"NList\")] public class Near { public It GetEnumerator() { return default; } } public class W { static readonly uint[] t = { 1, 2 }; "
            + "static uint F(System.Span<byte> s, Near l) { uint n = 0; foreach (uint v in t) { n += v; } foreach (byte x in s) { n += x; } foreach (uint y in l) { n += y; } return n; } }"));

    [Theory]
    [InlineData("public struct V { } public struct X { public static V operator +(X a, uint b) => default; public static implicit operator X(V v) => default; } "
        + "public class W { static void F(X x) { x += 1u; } }", "converts its target on the way")]
    [InlineData("public struct V { public static V operator +(V a, long b) => a; public static V op_Addition(V a, int b) => a; } public class W { static V F(V a) { return a + 5; } }",
        "names another function than the one C# chose")]
    [InlineData("public struct V { public static V operator +(V a, int b) => a; public static V op_Addition(V a, long b) => a; } public class W { static V F(V a) { return V.op_Addition(a, 5); } }",
        "is the name an operator or an indexer of its type is called by")]
    [InlineData("[ByVal] public class G<T> { public enum NE { A, B } } public class Outer { enum NE { A, B } [ByVal] public class D<T> : G<T> { public uint F() { return (uint)NE.B; } } }",
        "is a type nested in `G<T>`")]
    [InlineData("[ByVal] public class G<T> { public enum NE { A, B } } [ByVal] public class D<T> : G<T> { public NE e; }", "is a type nested in `G<T>`")]
    [InlineData("[ByVal] public class P { public uint this[int i] => 0; public uint this[uint i] => 1; } public class W { static void F(P? p) { var b = p?[1]; } }",
        "is used in a form no call stands for")]
    [InlineData("public struct V { public static implicit operator V(uint u) => default; } public class W { static V F(uint? a, V b) { V r = a ?? b; return r; } }",
        "is used where it cannot be written out by name")]
    public void A_use_the_rewrite_cannot_keep_to_what_CSharp_bound_is_refused(string src, string why) => Assert.Contains(why, Rejected(src));

    const string Stepped = "public struct V { public uint v; public static V operator +(V a, uint b) => a; public static V operator ++(V a) => a; public void operator -=(uint k) { v -= k; } "
        + "public static V operator &(V a, V b) => a; public static bool operator true(V a) => true; public static bool operator false(V a) => false; "
        + "public static implicit operator uint(V a) => a.v; } "
        + "public class H { public V P { get; set; } public H? next; public H? Next => next; public V f; public ref V R => ref f; } ";

    // C++ would not find these in `G<T>`: it would take what `Outer` has of the name, or nothing
    [Theory]
    [InlineData("return Size;", "return this->Size();")]
    [InlineData("return q;", "return this->q;")]
    [InlineData("return Lim;", "return G<T>::Lim;")]
    [InlineData("return M(5);", "return this->M__int(5);")]
    [InlineData("return Own;", "return Own;")]
    [InlineData("return deep;", "return this->deep;")]
    [InlineData("return Root;", "return R::Root;")]
    public void A_member_of_a_base_that_depends_on_a_type_parameter_is_reached_through_it(string body, string emitted)
        => Assert.Contains(emitted, Cpp("[ByVal] public class R { public uint deep; public static uint Root = 1; } "
            + "[ByVal] public class G<T> : R { public uint q; public uint Size => 1; public static uint Lim = 1; public uint M(int x) { return 1; } } "
            + "public class Outer { static uint Size => 7; static uint Lim = 7; static uint M(long x) { return 2; } static uint deep = 7; static uint Root = 7; "
            + "[ByVal] public class D<T> : G<T> { public uint Own; public uint F() { " + body + " } } }"));

    [Fact]
    public void A_class_inside_reaches_a_static_of_its_holders_dependent_base_through_it()
        => Assert.Contains("return G<T>::Lim;", Cpp("[ByVal] public class G<T> { public static uint Lim = 1; } public class Outer { static uint Lim = 7; "
            + "[ByVal] public class D<T> : G<T> { public static class N { public static uint Get() { return Lim; } } } }"));

    [Fact]
    public void What_a_rewrite_leaves_stays_on_the_line_it_was()
    {
        var cpp = string.Concat(new TranspilerDriver(new TranspilerOptions()).Transpile("""
            public struct V { public uint v;
             public static V operator
              +(V a, uint b)
             {
              V r = a;
              return r;
             }
            }
            [ByVal] public class P { public V f;
             public uint this[int i]
             {
              get { return 1; }
             }
             public uint this[uint i]
             {
              get
              {
               uint n = i;
               return n;
              }
             }
             static uint Cnt(uint k) { return k; }
             public uint After(P q, uint k)
             {
              q
               .f += k;
              V s = q.f
               +
               Cnt(k);
              return q[k];
             }
            }
            """, "W.cs").OutputFiles.Select(f => f.Content));
        foreach (var (line, text) in new[] { (5, "V r = a;"), (18, "unsigned n = i;"), (25, @"q\.f = V::op_Addition\(q\.f, k\);"), (29, @"auto&& __t\d = Cnt\(k\);"), (30, @"return q\.get_Item__uint\(k\);") })
            Assert.Matches($"#line {line} \"W.cs\"\n\\s*{text}", cpp);
    }

    [Fact]
    public void A_named_argument_in_its_position_is_written_plain()
        => Assert.Contains("Pick(1, 2)", Cpp("public class W { static uint F(C c) { return c.Pick(1, m: 2); } } public class C { public uint Pick(uint n, uint m) { return n + m; } }"));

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
    [InlineData("[ByVal] public class S { } [ByVal] public class D : S { public D(S? s) { } public static D Wrap(D? d) { return new D(d); } }", "D(D::ctor__S(), d)")]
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
    public void Two_names_that_mangle_alike_are_refused()
        => Assert.Contains("would both be `M__Seg_in_W` to `W` in C++", Rejected("namespace A { public class Seg { } } namespace B { public class Seg { } } "
            + "public class W { static void M(A.Seg s) { } static void M(B.Seg s) { } }"));
}
