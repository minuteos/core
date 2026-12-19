using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

// A constructor that keeps `this` (docs/memory.md, Tier 0).
public class KeptThisTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions());

    private string Cpp(string src)
        => string.Concat(_transpiler.Transpile(src, "W.cs").OutputFiles.Select(f => f.Content));

    private string Rejected(string src)
        => Assert.Throws<TranspileException>(() => Cpp(src)).Message;

    private const string Reg = """
        [ByVal] public class Reg { public static Reg? last; public int x; public Reg(int x) { this.x = x; last = this; } }

        """;

    [Theory]
    [InlineData("static int F() { Reg? r = new Reg(1); return r.x; }")]
    [InlineData("static int F() { Reg? r = null; r = new Reg(1); return r.x; }")]
    [InlineData("static int Use(Reg? r) { return r.x; } static int F() { return Use(new Reg(1)); }")]
    [InlineData("static int Use(Reg? r) { return r.x; } static int F() { return Use(new(1)); }")]
    [InlineData("readonly Reg? held = new Reg(1);")]
    [InlineData("readonly Reg? held; W() { held = new Reg(1); }")]
    [InlineData("static Reg? Make() { return new Reg(1); } static int F() { Reg? r = Make(); return r.x; }")]
    public void ObjectInReclaimedStorage_BuiltByAConstructorThatKeepsThis_FailsLoud(string members)
    {
        var msg = Rejected(Reg + "[ByVal] public class W { " + members + " }");
        Assert.Contains("the constructor of `Reg` may keep `this`", msg);
    }

    [Fact]
    public void StaticInlineMember_IsNeverReclaimed_SoItsConstructorMayKeepThis()
    {
        var cpp = Cpp(Reg + "[ByVal] public class W { static readonly Reg? held = new Reg(1); }");
        Assert.Contains("new (held) Reg(1);", cpp);
    }

    [Theory]
    // through a method the constructor calls
    [InlineData("[ByVal] public class Reg { public static Reg? last; public int x; public Reg() { Keep(); } void Keep() { last = this; } }")]
    // through the constructor it chains to
    [InlineData("[ByVal] public class Reg { public static Reg? last; public int x; Reg(int x) { last = this; } public Reg() : this(1) { } }")]
    [InlineData("[ByVal] public class Base { public static Base? last; public Base(int x) { last = this; } } [ByVal] public class Reg : Base { public int x; public Reg() : base(1) { } }")]
    // through the base constructor no initializer names
    [InlineData("[ByVal] public class Base { public static Base? last; public Base() { last = this; } } [ByVal] public class Reg : Base { public int x; public Reg() { } }")]
    [InlineData("[ByVal] public class Base { public static Base? last; public Base() { last = this; } } [ByVal] public class Reg : Base { public int x; }")]
    [InlineData("[ByVal] public class Base { public static Base? last; public Base(int b = 0) { last = this; } } [ByVal] public class Reg : Base { public int x; }")]
    // an accessor with a body is read, whatever backs its property
    [InlineData("[ByVal] public class Reg { public static Reg? last; public int x; public int Z { get; set { last = this; field = value; } } public Reg() { Z = 1; } }")]
    // a native constructor is not read
    [InlineData("[MinuteOS.Attributes.CppName(\"native_reg\")] public class Reg { public int x; }")]
    public void KeepingThis_IsFollowedThroughEverythingTheConstructionRuns(string types)
    {
        var msg = Rejected(types + " [ByVal] public class W { static int F() { Reg? r = new Reg(); return r.x; } }");
        Assert.Contains("the constructor of `Reg` may keep `this`", msg);
    }

    [Fact]
    public void Constructor_ThatOnlyBorrowsThis_StillMaterializes()
    {
        var cpp = Cpp("""
            [ByVal] public class Base { public int b; public Base(int b) { this.b = b; } }
            [ByVal] public class Reg : Base { public int x; public Reg(int x) : base(x + 1) { this.x = x; Bump(); } void Bump() { x++; } }
            [ByVal] public class W { static int F() { Reg? r = new Reg(1); return r.x; } }
            """);
        Assert.Contains("Reg __own_r = Reg(1);", cpp);
    }

    [Theory]
    [InlineData("[ByVal] public class Reg { public int Z { get; set; } public int x; public Reg() { Z = 1; x = Z; } }")]
    [InlineData("[ByVal] public class Reg { public int Z { get; } public int x; public Reg() { Z = 1; x = Z; } }")]
    [InlineData("[ByVal] public class Base { public int b; public Base(int b = 0) { this.b = b; } } [ByVal] public class Reg : Base { public int x; public Reg() { x = 1; } }")]
    public void Constructor_WhoseEveryStepIsRead_StillMaterializes(string types)
    {
        var cpp = Cpp(types + " [ByVal] public class W { static int F() { Reg? r = new Reg(); return r.x; } }");
        Assert.Contains("Reg __own_r = Reg();", cpp);
    }
}
