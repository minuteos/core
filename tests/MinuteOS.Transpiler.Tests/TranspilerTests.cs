using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

public class TranspilerTests
{
    private readonly TranspilerDriver _transpiler = new(new TranspilerOptions());

    [Fact]
    public void Transpile_Tac_SplitsCompoundExpression_AndFoldsShortCircuitInPrint()
    {
        // Expressions lower to typed TAC instructions (docs/tac-ir.md M3): the
        // splitter builds one-step-per-primitive structure, printing is a display
        // decision. Linear steps print as debug-mapped auto&& temps (left-deep,
        // matching evaluation order - the optimizer folds them back, verified
        // -Os-identical). A short-circuit diamond keeps its branch structure in
        // the IR but the printer folds it back into the source operator - the
        // right side stays conditionally evaluated by the operator itself.
        var result = _transpiler.Transpile("""
            [ByVal] public class W
            {
                static int Arith(int a, int b, int c) { int x = a * b + c; return x; }
                static bool Guard(bool a, bool b) { bool y = a && b; return y; }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // arithmetic split into left-deep temps; auto&& holds the result without copying
        Assert.Contains("auto&& __t0 = a * b;", cpp);
        Assert.Contains("auto&& __t1 = __t0 + c;", cpp);
        Assert.Contains("int x = __t1;", cpp);
        // the && diamond prints folded - no temp, no branch statement
        Assert.Contains("bool y = a && b;", cpp);
        Assert.DoesNotContain("if (__t", cpp);
    }

    [Fact]
    public void Transpile_Sync_BuildsPerBodyIr()
    {
        // A synchronous body routes through the same per-body IR as the async
        // lowering (docs/tac-ir.md): one group, no frame, terminators printed
        // as plain returns. Control flow dissolves into the IR's structured
        // shapes (the for prints the rewrite, the if braces its arm) - so the
        // whole-program analyses see real control flow, and the -Os output is
        // size-neutral (the optimizer folds the reshaping back).
        var result = _transpiler.Transpile("""
            [ByVal] public class W
            {
                static int Sum(int n)
                {
                    int s = 0;
                    for (int i = 0; i < n; i++) s += i;
                    return s;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // a plain sync return - not the framed _drComplete / intptr shape
        Assert.Contains("return s;", cpp);
        Assert.DoesNotContain("_drComplete", cpp);
        Assert.DoesNotContain("intptr_t", cpp);
        // the for dissolves into the IR's brace-wrapped rewrite (its init scoped)
        Assert.Matches(@"\{\s*int i = 0;\s*for \(;; i\+\+\)", cpp);
        Assert.Contains("if (!(i < n)) break;", cpp);
        // a sync method is one function, no state machine
        Assert.DoesNotContain("__frame_W_Sum", cpp);
    }

    [Fact]
    public void Transpile_Worker_BuildsPerBodyIr()
    {
        // A [Worker] body runs linearly on its own stack, so it builds the same
        // per-body IR (docs/tac-ir.md) with framing off - control flow dissolves
        // into the IR shapes - but its awaits stay INLINE (the stackful yield),
        // never state cuts, and its terminators pack the worker result.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            using MinuteOS.Attributes;
            [ByVal] public class W
            {
                [Worker] async Task<uint> Crunch(uint seed)
                {
                    uint acc = seed;
                    for (uint i = 0; i < 3; i++)
                    {
                        acc = acc * 31 + i;
                        await Async.DelayTicks(1000);
                    }
                    return acc;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // the worker packs its result - not the framed _drComplete
        Assert.Contains("return _ASYNC_RES((intptr_t)(acc), AsyncResult::Complete);", cpp);
        Assert.DoesNotContain("_drComplete", cpp);
        // the for dissolves into the IR rewrite; the await stays inline (_wkYield)
        Assert.Matches(@"\{\s*unsigned i = 0;\s*for \(;; i\+\+\)", cpp);
        Assert.Contains("_wkYield(", cpp);
    }

    [Fact]
    public void Transpile_SyncMembers_BuildPerBodyIr()
    {
        // Constructors, operators, and property accessors are synchronous bodies
        // too: they build the same per-body IR (docs/tac-ir.md), so their control
        // flow dissolves into the IR shapes - no member kind left on the base
        // emitter.
        var result = _transpiler.Transpile("""
            [ByVal] public class W
            {
                int v;
                public W(int n) { for (int i = 0; i < n; i++) v += i; }
                public int Doubled { get { if (v > 0) return v * 2; return 0; } }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // the constructor's for dissolves to the IR rewrite
        Assert.Contains("W::W(int n)", cpp);
        Assert.Contains("for (;; i++)", cpp);
        Assert.Contains("if (!(i < n)) break;", cpp);
        // the getter's if dissolves; a sync member returns plainly (no frame)
        Assert.Contains("int W::Doubled() const", cpp);
        Assert.Contains("return 0;", cpp);
        Assert.DoesNotContain("_drComplete", cpp);
    }

    [Fact]
    public void Transpile_WorkerExpressionBody_PacksResult()
    {
        // A worker's expression body builds the IR too: the parameter rides the
        // wcb (f.x), the result packs folded. (The base path reparented the
        // expression out of the syntax tree - so this shape used to throw.)
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            using MinuteOS.Attributes;
            [ByVal] public class W
            {
                [Worker] async Task<uint> Twice(uint x) => x * 2;
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("return _ASYNC_RES((intptr_t)(f.x * 2), AsyncResult::Complete);", cpp);
    }

    [Fact]
    public void Transpile_Tac_TernaryWithCall_FoldsInPrint()
    {
        // A ?: whose arm hoists a call: the IR carries the diamond (arm steps
        // conditional), the printer folds it back to a ternary - the branch shape
        // an if/else would print costs real bytes against the folded select
        // (kernel +4 B at M2, recovered here - docs/tac-ir.md M3).
        var result = _transpiler.Transpile("""
            [ByVal] public class W
            {
                static uint F(uint v) { return v + 1; }
                uint x;
                public void M(uint a, bool c)
                {
                    x = c ? F(a) : 0;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("x = c ? F(a) : 0;", cpp);
        Assert.DoesNotContain("if (c)", cpp);
    }

    [Fact]
    public void Transpile_Tac_DoWhileCallCondition_RewritesWithTailLabel()
    {
        // A do-while condition with a call TACs at the loop tail (docs/tac-ir.md
        // M3): `continue` must land on the condition, so it rewrites to a jump
        // onto the synthesized label; the body keeps its own brace scope so the
        // jump crosses no initialization. A nested plain loop's continue binds to
        // that loop and stays plain; a call-free condition stays folded.
        var result = _transpiler.Transpile("""
            [ByVal] public class W
            {
                static bool Next() { return false; }
                static void Use(int v) { }
                public void M(int n)
                {
                    do
                    {
                        int fresh = n + 1;
                        while (n > 0) { n--; if (n == 3) continue; }
                        if (n == 1) continue;
                        Use(fresh);
                    } while (Next());
                    do { n--; } while (n > 0);
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // rewritten: for(;;) + braced body + tail label + the condition guard
        Assert.Contains("for (;;)", cpp);
        Assert.Contains("__cond0:;", cpp);
        Assert.Contains("if (!(Next())) break;", cpp);
        // the do-level continue jumps to the condition; the nested one stays
        Assert.Contains("goto __cond0;", cpp);
        Assert.Contains("continue;", cpp);
        // call-free condition stays folded
        Assert.Contains("while (n > 0);", cpp);
    }

    [Fact]
    public void Transpile_Tac_GotoInAccessorBody_IsAJumpScope()
    {
        // Property accessors (like frameless/worker bodies) render without going
        // through the method entry points, so they must open their own body:
        // otherwise the jump-scope fact leaks from the previous member and a
        // goto-carrying accessor splits unwrapped - the goto then crosses the
        // temp initializations (ill-formed C++).
        var result = _transpiler.Transpile("""
            [ByVal] public class W
            {
                int x;
                static int F(int v) { return v + 1; }
                public int P
                {
                    get
                    {
                        if (x > 0) goto done;
                        x = F(x) * 2;
                        done: return x;
                    }
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // the split statement is brace-wrapped, so the goto passes over a block
        Assert.Matches(@"\{\s*(#[^\n]*\n)?\s*auto&& __t\d+ = F\(x\);[\s\S]*?x = __t\d+;\s*\}", cpp);
        Assert.Contains("goto done;", cpp);
    }

    [Fact]
    public void Transpile_Tac_Coalesce_ReadsItsLeftSideOnce()
    {
        // GNU `l ?: r` evaluates the left side once, so a call there folds like any other left side
        var result = _transpiler.Transpile("""
            [ByVal] public class N { }
            [ByVal] public class W
            {
                static N? Probe() { return null; }
                static N? Fallback() { return null; }
                public N? M(N? given)
                {
                    N? r = Probe() ?? Fallback();
                    N? s = given ?? Fallback();
                    return r ?? s;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("N* r = Probe() ?: Fallback();", cpp);
        Assert.Contains("N* s = given ?: Fallback();", cpp);
    }

    [Fact]
    public void Transpile_Tac_SplitsStatementsButNeverLoopConditionsOrLambdas()
    {
        // Statement-level splitting: assignment RHS and by-value call arguments become
        // stepping temps. It must never hoist out of a loop condition (re-evaluated
        // per iteration), a lambda body (runs at call time), or a ref argument.
        var result = _transpiler.Transpile("""
            [ByVal] public class W
            {
                int x;
                static int sa, sb;
                static void Sink(int a, int b) { }
                static void Take(ref int r, int v) { }
                static void Run(System.Action f) { }
                public void M(int a, int b)
                {
                    x = a * b + 1;
                    Sink(a * b, b + 1);
                    int r = 0;
                    Take(ref r, a * b);
                    Run(() => Sink(sa * sb, sb));
                    while (a * b > x) { x++; }
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // assignment RHS and call args split
        Assert.Matches(@"x = __t\d+;", cpp);
        Assert.Matches(@"Sink\(__t\d+, __t\d+\);", cpp);
        // ref argument keeps the lvalue; the value argument splits
        Assert.Matches(@"Take\(r, __t\d+\);", cpp);
        // nothing hoists out of the lambda body or the while condition
        Assert.Contains("return Sink(sa * sb, sb);", cpp);
        Assert.Contains("while (a * b > x)", cpp);
    }

    [Fact]
    public void Transpile_Tac_BracesSingleStatementPositions_AndSkipsJumpScopes()
    {
        // A split statement is several statements: an unbraced if body must gain braces
        // (or only the first temp binds to the condition). In a switch section a case
        // label may pass over the statement, and C++ forbids jumping over a declaration:
        // the section's splitting statement gets a brace scope of its own, so the jump
        // passes over a complete block instead of crossing the temps.
        var result = _transpiler.Transpile("""
            [ByVal] public class W
            {
                int x;
                public void M(int a, int b)
                {
                    if (a > b) x = a * b;
                    switch (a)
                    {
                        case 1: x = a * b; break;
                        default: break;
                    }
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // the unbraced if body is braced around temp + assignment (the condition
        // TAC's first, so it takes __t0; #line directives sit between)
        Assert.Contains("auto&& __t0 = a > b;", cpp);
        Assert.Matches(@"if \(__t0\)\s*\{", cpp);
        Assert.Matches(@"auto&& __t1 = a \* b;", cpp);
        // inside the switch section: split, brace-wrapped, closed before break
        var switchPart = cpp[cpp.IndexOf("switch (a)")..];
        Assert.Matches(@"case 1:\s*(?:#line[^\n]*\n)?\s*\{[\s\S]*?auto&& __t\d+ = a \* b;[\s\S]*?x = __t\d+;\s*\}\s*break;", switchPart);
    }

    [Fact]
    public void Transpile_Tac_GotoLabelBody_SplitsWrapped()
    {
        // A body containing a plain goto/label no longer suppresses splitting
        // (docs/tac-ir.md residue item 4): each splitting statement brace-wraps
        // its temps, so the goto passes over complete blocks and never crosses an
        // auto&& initialization. The label itself stays outside the wrap.
        var result = _transpiler.Transpile("""
            [ByVal] public class W
            {
                static int F(int v) { return v + 1; }
                int x;
                public void M(int a, int b)
                {
                    if (a > 0) goto done;
                    x = F(a) * b;
                    done:
                    x = a + b;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("goto done;", cpp);
        // the skipped statement splits inside its own brace scope
        Assert.Matches(@"\{\s*(?:#line[^\n]*\n)?\s*auto&& __t\d+ = F\(a\);[\s\S]*?x = __t\d+;\s*\}", cpp);
        // the label sits at scope level; the labeled statement's temps wrap after it
        Assert.Matches(@"done:;\s*(?:#line[^\n]*\n)?\s*\{[\s\S]*?auto&& __t\d+ = a \+ b;[\s\S]*?x = __t\d+;\s*\}", cpp);
    }

    [Fact]
    public void Transpile_Tac_SwitchSectionThatDeclares_IsABlock()
    {
        // the sections share one C# scope, but a local only its own section names
        // is a block's: the braces are what lets the next case label pass over it
        var result = _transpiler.Transpile("""
            [ByVal] public class W
            {
                static int F(int v) { return v + 1; }
                int x;
                public void M(int a, int b)
                {
                    switch (a)
                    {
                        default:
                            break;
                        case 1:
                            int y = a * b;
                            x = y + F(a);
                            break;
                    }
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Matches(@"case 1:\s*\{[\s\S]*?auto&& (__t\d+) = a \* b;[\s\S]*?int y = \1;[\s\S]*?auto&& __t\d+ = F\(a\);[\s\S]*?break;\s*\}", cpp);
    }

    [Fact]
    public void Transpile_Tac_GotoCaseTarget_LabelOutsideWrap()
    {
        // goto case jumps to the synthesized __case_* label, emitted right after
        // the case label - outside any wrap - so the jump lands before the target
        // section's brace-wrapped temps and crosses no initialization.
        var result = _transpiler.Transpile("""
            [ByVal] public class W
            {
                static int F(int v) { return v + 1; }
                int x;
                public void M(int a)
                {
                    switch (a)
                    {
                        case 1:
                            x = F(a) * 2;
                            goto case 2;
                        case 2:
                            x = x + 1;
                            break;
                    }
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("goto __case_0_2;", cpp);
        // the target label directly follows its case label, before any brace
        Assert.Matches(@"case 2:\s*__case_0_2:;", cpp);
        // the source section's split statement closed its wrap before the goto
        Assert.Matches(@"\{[\s\S]*?auto&& __t\d+ = F\(a\);[\s\S]*?x = __t\d+;\s*\}\s*(?:#line[^\n]*\n)?\s*goto __case_0_2;", cpp);
    }

    [Fact]
    public void Transpile_Tac_CompoundAssignAndNestedCalls_Split()
    {
        // M1 coverage (docs/tac-ir.md): a compound-assignment RHS splits, and an
        // operand-position call into transpiled source hoists into its own temp -
        // every call is a distinct instruction for flow analysis.
        var result = _transpiler.Transpile("""
            [ByVal] public class W
            {
                uint n;
                static uint F(uint v) { return v + 1; }
                public void M(uint a)
                {
                    n += F(a) * 2;
                    n = F(F(a));
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // n += F(a) * 2  ->  t0 = F(a); t1 = t0 * 2; n += t1
        Assert.Matches(@"auto&& __t\d+ = F\(a\);", cpp);
        Assert.Matches(@"n \+= __t\d+;", cpp);
        // n = F(F(a))  ->  the inner call is its own instruction
        Assert.Matches(@"auto&& __t\d+ = F\(a\);[\s\S]*?n = F\(__t\d+\);", cpp);
    }

    [Theory]
    // in a choice a native callee keeps folded: its guard must still guard the call
    [InlineData("n = Native.Take(p != null ? new Item(p.Get() + 1) : d);", "native_take(p != NULL ? Item(p->Get() + 1) : d)")]
    // in an arm of a split choice: the fold cannot see an argument's temp
    [InlineData("d = c ? new Item(n + 1) : new Item(Next());", "d = c ? Item(n + 1) : Item(Next());")]
    // a `default` argument says its type and takes no parentheses
    [InlineData("d = new Item(default(S), n);", "d = Item((S){}, n);")]
    public void Transpile_Tac_CreationArguments_StayFoldedWhereTheyCannotSplit(string statement, string emitted)
    {
        var result = _transpiler.Transpile($$"""
            using MinuteOS.Attributes;
            public struct S { public int a; }
            [ByVal] public class Item { public int v; public Item(int v) { this.v = v; } public Item(S s, int v) { this.v = v; } public int Get() { return v; } }
            public static class Native { [CppName("native_take")] public static int Take(Item i) { return 0; } }
            [ByVal] public class W
            {
                static int n;
                static int Next() { return ++n; }
                public static void M(Item? p, Item d, bool c) { {{statement}} }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains(emitted, cpp);
    }

    [Fact]
    public void Transpile_Tac_DefaultValueArgument_TakesNoParentheses()
    {
        var result = _transpiler.Transpile("""
            public struct S { public int a; }
            [ByVal] public class W
            {
                static int n;
                static int Use(S s, int x) { return s.a + x; }
                public static void M() { n = Use(default(S), n); }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("n = Use({}, n);", cpp);
    }

    [Fact]
    public void Transpile_UnresolvedType_FailsHard()
    {
        // References a type that exists in no assembly - must fail, not guess.
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            [ByVal] public class Foo
            {
                public SomeUndefinedType Thing;
            }
            """, "Foo.cs"));

        Assert.Contains("did not compile", ex.Message);
        Assert.Contains("SomeUndefinedType", ex.Message);
    }

    [Fact]
    public void Transpile_UnsafeBlock_DissolvesToPlainScope()
    {
        // The dialect wraps pointer work in `unsafe {}` only because await
        // cannot share an unsafe context (docs/dialect.md "Async + pointers");
        // C++ is all unsafe, so the wrapper emits as the plain block it wraps.
        var result = _transpiler.Transpile("""
            [ByVal] public class Foo
            {
                public int M()
                {
                    int r = 1;
                    unsafe
                    {
                        int v = r + 1;
                        r = v;
                    }
                    return r;
                }
            }
            """, "Foo.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.DoesNotContain("unsafe", cpp);
        // the same braced sub-state shape a bare block prints
        Assert.Matches(@"\{\s*(?:#line[^\n]*\n\s*)*auto&& __t\d+ = r \+ 1;", cpp);
        Assert.Matches(@"int v = __t\d+;", cpp);
    }

    [Fact]
    public void Transpile_TryStatement_FailsHard()
    {
        // Rendering just the try block would silently drop the handlers.
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            [ByVal] public class Foo
            {
                public int M()
                {
                    try { return 1; }
                    catch { return 2; }
                }
            }
            """, "Foo.cs"));

        Assert.Contains("try/catch is not supported", ex.Message);
    }

    [Fact]
    public void Transpile_StaticVsInstanceAccess_ResolvedSemantically()
    {
        // A PascalCase *local* must use '.', not '::' - only a real type uses '::'.
        var result = _transpiler.Transpile("""
            public enum State { Idle, Active }
            [ByVal] public class Widget
            {
                public State Mode;
            }
            [ByVal] public class Foo
            {
                public State Check(Widget Widget) => Widget.Mode;
            }
            """, "Foo.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        // 'Widget' here is a parameter (instance), so member access is '.', not '::'
        Assert.Contains("Widget.Mode", header);
        Assert.DoesNotContain("Widget::Mode", header);
    }

    [Fact]
    public void Transpile_SimpleClass_GeneratesHeader()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class Foo
            {
                public int Bar;
            }
            """, "Foo.cs");

        Assert.Single(result.OutputFiles, f => f.RelativePath.EndsWith(".h"));
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("#pragma once", header);
        Assert.Contains("class Foo", header);
        Assert.Contains("int Bar;", header);
    }

    [Fact]
    public void Transpile_Enum_GeneratesEnumClass()
    {
        var result = _transpiler.Transpile("""
            public enum Color { Red, Green, Blue }
            """, "Color.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("enum class Color", header);
        Assert.Contains("Red,", header);
        Assert.Contains("Green,", header);
        Assert.Contains("Blue,", header);
    }

    [Fact]
    public void Transpile_FlagsEnum_IsAnEnumLikeAnyOther()
    {
        var result = _transpiler.Transpile("""
            using System;
            [Flags]
            public enum Permissions : uint
            {
                None = 0,
                Read = 1,
                Write = 2,
                Execute = 4,
            }
            """, "Permissions.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        // its operators are written out where they are used (Transpile_EnumArithmetic_RunsOnTheUnderlyingType)
        Assert.Contains("enum class Permissions : unsigned", header);
        Assert.DoesNotContain("DEFINE_FLAG_ENUM", header);
        Assert.DoesNotContain("enums.h", header);
    }

    [Theory]
    [InlineData("namespace N1 { public class C { public uint v; } } namespace N2 { public class W { static uint F(N1.C c) { return c.v; } } }",
        "static unsigned F(::N1::C* c)")]
    [InlineData("namespace N1 { public enum E { A, B } } public class W { static N1.E F() { return N1.E.B; } }", "static ::N1::E F() { return ::N1::E::B; }")]
    [InlineData("namespace N1.Deep { public struct S { public uint v; } public class W { static uint F(S s) { return s.v; } } }", "static unsigned F(::N1::Deep::S s)")]
    [InlineData("namespace N1 { public class Box<T> { public enum M { A, B } public M Get() { return M.B; } } }", "Box::M Get()")]
    [InlineData("public struct Pt { public int v; } public class W { static int F(Pt Pt) { Pt q = Pt; return q.v; } }", "::Pt q = Pt;")]
    public void Transpile_TypeInANamespace_IsNamedFromTheRoot(string program, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile(program, "G.cs").OutputFiles.Select(f => f.Content)));

    [Fact]
    public void Transpile_TypeAMemberIsNamedAfter_IsNamedFromTheRoot()
    {
        // inside Car the bare name is the member: C++ would read the type's name as the function's
        var header = _transpiler.Transpile("""
            [ByVal] public class Engine { public int rpm; }
            [ByVal] public class Car { Engine? e; public Engine? Engine => e; public int Rpm(Engine? other) { return other.rpm; } }
            [ByVal] public class Bike { Engine? e; public int Rpm() { return e.rpm; } }
            """, "G.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("::Engine* Engine() const", header);
        Assert.Contains("int Rpm(::Engine* other)", header);
        Assert.Contains("::Engine* e;", header);
    }

    [Fact]
    public void Transpile_AliasedType_IsNamedAsItsTypeWhereAMemberIsReached()
    {
        var cpp = string.Concat(_transpiler.Transpile("""
            using X = N1.C;
            namespace N1 { public class C { public const int K = 2; public static int F() { return 1; } } }
            public class W { static int G() { return X.F() + X.K; } }
            """, "G.cs").OutputFiles.Select(f => f.Content));
        Assert.Contains("return ::N1::C::F() + ::N1::C::K;", cpp);
    }

    [Fact]
    public void Transpile_NestedType_IsNamedInFullWhereAFrameUsesIt()
    {
        // a state function is a member of the frame, not of the class the name was written in
        var cpp = _transpiler.Transpile("""
            using System.Threading.Tasks;
            [ByVal] public class W
            {
                public enum Mode { Off, On }
                public async Task<Mode> Pick() { await Task.Yield(); return Mode.On; }
            }
            """, "G.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("W::Mode::On", cpp);
    }

    [Theory]
    [InlineData("static E Or(E a) { return a | E.X; }", "return (E)((uint8_t)a | (uint8_t)E::X);")]
    [InlineData("static bool Has(E a) { return (a & E.Y) != 0; }", "return (E)((uint8_t)a & (uint8_t)E::Y) != (E)0;")]
    [InlineData("static E Not(E a) { return ~a; }", "return (E)~(uint8_t)a;")]
    [InlineData("static E Up(E a) { return a + 1; }", "return (E)((uint8_t)a + 1);")]
    [InlineData("static int Gap(E a, E b) { return a - b; }", "return (uint8_t)((uint8_t)a - (uint8_t)b);")]
    [InlineData("static bool Same(E a, E b) { return a == b; }", "return a == b;")]
    [InlineData("static E Zero() { return 0; }", "return (E)0;")]
    [InlineData("static void Set() { e |= E.X; }", "e = (E)((uint8_t)e | (uint8_t)E::X);")]
    [InlineData("static void Clear() { e &= ~E.Y; }", "e = (E)((uint8_t)e & (uint8_t)(E)~(uint8_t)E::Y);")]
    [InlineData("static void Back() { e -= E.X; }", "e = (E)((uint8_t)e - (uint8_t)E::X);")]
    [InlineData("static E Q { get; set; } static void Prop() { Q |= E.Y; }", "Q((E)((uint8_t)Q() | (uint8_t)E::Y));")]
    [InlineData("static void Step() { e++; }", "e = (E)((uint8_t)e + 1);")]
    [InlineData("static void Arrow() => e++;", "{ e = (E)((uint8_t)e + 1); }")]
    [InlineData("static int Pick(E a) { switch (a) { case E.X | E.Y: return 3; case 0: return 0; } return 1; }", "switch ((uint8_t)(a))")]
    [InlineData("static int Pick(E a) { switch (a) { case E.X | E.Y: return 3; case 0: return 0; } return 1; }", "case (uint8_t)(E)((uint8_t)E::X | (uint8_t)E::Y):")]
    [InlineData("const bool C = true; static int Pick(E a) { switch (a) { case C ? E.X : E.Y: return 3; } return 1; }", "case (uint8_t)(C ? E::X : E::Y):")]
    [InlineData("static E Stepped() { return --e; }", "return e = (E)((uint8_t)e - 1);")]
    [InlineData("static void Far(W? w) { Get().at |= E.X; }", "__t0 = (E)((uint8_t)__t0 | (uint8_t)E::X);")]
    public void Transpile_EnumArithmetic_RunsOnTheUnderlyingType(string member, string emitted)
    {
        var files = _transpiler.Transpile("public enum E : byte { X = 1, Y = 2 } public class W { static E e; E at; static W? one; "
            + "static W? Get() { return one; } " + member + " }", "G.cs").OutputFiles;
        Assert.Contains(emitted, string.Concat(files.Select(f => f.Content)));
    }

    [Fact]
    public void Transpile_NativeEnum_IsWrittenAsTheProgramsOwn()
    {
        var cpp = string.Concat(_transpiler.Transpile("""
            using MinuteOS.Attributes;
            [CppName("NE")] public enum NE : byte { A = 1, B = 2 }
            public enum PE { X = 1, Y = 2 }
            [CppName("NBox")] public class NB { [CppName("mode")] public extern PE Mode { get; set; } }
            public class W
            {
                static NE ne;
                static NE Or(NE a, NE b) { ne |= a; return a | b; }
                static int Pick(NE a) { switch (a) { case NE.A: return 1; } return 0; }
                static void Up(NB? b) { b.Mode++; }
                static bool Zero(NE a) { return a == 0; }
            }
            """, "G.cs").OutputFiles.Select(f => f.Content));
        Assert.Contains("return a == (NE)0;", cpp);
        Assert.Contains("ne = (NE)((uint8_t)ne | (uint8_t)a);", cpp);
        Assert.Contains("= (NE)((uint8_t)a | (uint8_t)b);", cpp);
        Assert.Contains("switch ((uint8_t)(a))", cpp);
        Assert.Contains("case (uint8_t)NE::A:", cpp);
        // a native instance property is a field of the native object: an enum of the program steps through it
        Assert.Contains("b->mode = (PE)((int)b->mode + 1);", cpp);
    }

    [Fact]
    public void Transpile_EnumRegisterField_CrossesTheWordByACast()
    {
        // the field's value is positioned in the register's word, which an `enum class` neither shifts into nor comes out of
        var cpp = System.Text.RegularExpressions.Regex.Replace(string.Concat(_transpiler.Transpile("""
            using MinuteOS.Attributes;
            public enum E : byte { X = 1, Y = 2 }
            [CppName("NE")] public enum NE : byte { A = 1 }
            [CppName("uint32_t")] [RegisterFields("REG")] public struct Bits { public E Lo { get => 0; set { } } public uint Hi { get => 0; set { } } public NE Nat { get => 0; set { } } }
            [CppName("TIM_TypeDef")] public class Tim { public Bits R; }
            public class W
            {
                static Tim? t;
                static bool Clear() { t.R.Lo = 0; return t.R.Lo == 0; }
                static E Set(E v) { t.R.Lo = v; t.R = new() { Lo = E.X, Hi = 3 }; t.R = t.R with { Lo = E.Y }; return t.R.Lo; }
                static bool Native(NE v) { t.R.Nat = v; return t.R.Nat == 0; }
            }
            """, "G.cs").OutputFiles.Select(f => f.Content)), @"\s+", " ");
        Assert.Contains("MODMASK(t->R, REG_Lo_Msk, ((uint8_t)(E)0 << REG_Lo_Pos) & REG_Lo_Msk);", cpp);
        Assert.Contains("= (E)((t->R & REG_Lo_Msk) >> REG_Lo_Pos) == (E)0;", cpp);
        Assert.Contains("MODMASK(t->R, REG_Lo_Msk, ((uint8_t)v << REG_Lo_Pos) & REG_Lo_Msk);", cpp);
        Assert.Contains("->R = (((uint8_t)E::X << REG_Lo_Pos) & REG_Lo_Msk) | ((3 << REG_Hi_Pos) & REG_Hi_Msk);", cpp);
        Assert.Contains("REG_Lo_Msk, ((uint8_t)E::Y << REG_Lo_Pos) & REG_Lo_Msk);", cpp);
        Assert.Contains("return (E)((t->R & REG_Lo_Msk) >> REG_Lo_Pos);", cpp);
        Assert.Contains("MODMASK(t->R, REG_Nat_Msk, ((uint8_t)v << REG_Nat_Pos) & REG_Nat_Msk);", cpp);
        Assert.Contains("= (NE)((t->R & REG_Nat_Msk) >> REG_Nat_Pos) == (NE)0;", cpp);
    }

    [Theory]
    [InlineData("static uint A(uint v) { return t.R.Hi = v; }")]
    [InlineData("static void A(uint v) { t.R.Hi = t.R.Hi = v; }")]
    [InlineData("static void A(uint v) { uint x = t.R.Hi = v; }")]
    public void Transpile_RegisterFieldStoreUsedAsAValue_IsRefused(string member)
        => Assert.Contains("the value of a store to a register field is used", Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            "using MinuteOS.Attributes;\n[CppName(\"uint32_t\")] [RegisterFields(\"REG\")] public struct Bits { public uint Hi { get => 0; set { } } } "
            + "[CppName(\"TIM_TypeDef\")] public class Tim { public Bits R; } public class W { static Tim? t; " + member + " }", "G.cs")).Message);

    [Fact]
    public void Transpile_InterfaceMembers_AreDeclaredAsAnAbstractClassDeclaresThem()
    {
        var header = System.Text.RegularExpressions.Regex.Replace(_transpiler.Transpile("""
            using System.Threading.Tasks;
            public interface IThing
            {
                int V { get; set; }
                int Get(int a);
                int Twice(int a) => Get(a) * 2;
                Task<int> Later(int x);
                static abstract int Held();
                static int Help() => 2;
            }
            public class W { public interface INested { uint F(); } }
            """, "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content, @"\s+", " ");
        Assert.Contains("class IThing { public: virtual int V() const = 0; virtual void V(int value) = 0; virtual int Get(int a) = 0; "
            + "virtual int Twice(int a) { return Get(a) * 2; } virtual async_res_t Later(_drState __ret, void* __retf, int x) = 0; static int Help() { return 2; } };", header);
        Assert.Contains("class INested { public: virtual unsigned F() = 0; };", header);
    }

    [Fact]
    public void Transpile_PropertyThatIsReplaced_IsVirtual()
    {
        // C++ dispatches to what replaces a member only where the base says `virtual`
        var header = System.Text.RegularExpressions.Regex.Replace(_transpiler.Transpile("""
            public abstract class B { public abstract int P { get; } public virtual int Q { get; set; } public virtual int R => 1; }
            public class D : B { int q; public override int P => 7; public override int Q { get => q; set => q = value; } public override int R => 2; }
            """, "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content, @"\s+", " ");
        Assert.Contains("virtual int P() const = 0; virtual int Q() const { return _prop_Q; } virtual void Q(int value) { _prop_Q = value; } virtual int R() const { return 1; }", header);
        Assert.Contains("int P() const override { return 7; } int Q() const override { return q; } void Q(int value) override { q = value; } int R() const override { return 2; }", header);
        Assert.DoesNotContain("_prop_P", header);
    }

    [Theory]
    [InlineData("public interface IW { async Task<int> V(int a) { await Task.Yield(); return a; } }", "a task member with a body of its own")]
    [InlineData("public interface IW { static int n; }", "a static that needs storage")]
    [InlineData("public interface IW { static int Count { get; set; } }", "a static that needs storage")]
    [InlineData("public interface IW { class In { public int v; } }", "a class or a struct")]
    public void Transpile_InterfaceMemberThatNeedsAnImplementationFile_IsRefused(string source, string what)
    {
        var message = Assert.Throws<TranspileException>(() => _transpiler.Transpile("using System.Threading.Tasks;\n" + source, "W.cs")).Message;
        Assert.Contains("`IW` at W.cs: (1,", message);
        Assert.Contains(what, message);
    }

    [Theory]
    // a class below an implementer that names a member of the interface again, without implementing it
    [InlineData("public interface ID { int P => 1; } public class T1 : ID { } public class T2 : T1 { public int P => 9; }", "`ID.P`")]
    // a member no one outside sees
    [InlineData("public interface ID { int P => 1; } public class T3 : ID { int P => 7; public int Own() { return P; } }", "`ID.P`")]
    // an explicit implementation beside a base's virtual of the same name
    [InlineData("public interface IP { int V { get; } } public class B { public virtual int V => 1; } public class D : B, IP { int IP.V => 2; }", "`B.V`")]
    public void Transpile_PropertyCSharpKeepsApartFromAVirtualOneOfItsName_IsRefused(string source, string named)
        => Assert.Contains("has the name of " + named, Assert.Throws<TranspileException>(() => _transpiler.Transpile(source, "W.cs")).Message);

    [Theory]
    [InlineData("static IFoo Get(IFoo? k) { return k; }")]
    [InlineData("static int F(IFoo k) { return k.M(); }")]
    [InlineData("static IFoo? kept; static int F() { IFoo k = kept; return k.M(); }")]
    [InlineData("static int F(IFoo[] all) { return all[0].M(); }")]
    [InlineData("static int F(System.Span<IFoo> all) { return all[0].M(); }")]
    [InlineData("static unsafe int F(delegate*<IFoo, int> f, IFoo? k) { return f(k); }")]
    public void Transpile_InterfaceHeldByValue_IsRefused(string member)
    {
        var message = Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            "public interface IFoo { int M(); } public class Ref : IFoo { public int M() { return 1; } } public class W { " + member + " }", "W.cs")).Message;
        Assert.StartsWith("`IFoo` at W.cs: (0,", message);
        Assert.Contains("is an interface, which nothing holds by value: write `IFoo?`", message);
    }

    [Theory]
    // what names an interface and holds nothing: a cast's operand, a type argument a template points at, a native member's own types
    [InlineData("static int F(IFoo? k) { return ((Ref?)k).M(); }", "((Ref*)k)->M()")]
    [InlineData("static int G<T>(T? t) where T : class, IFoo { return t.M(); } static int F(IFoo? k) { return G<IFoo>(k); }", "G<IFoo>(k)")]
    [InlineData("[CppName(\"native_foo\")] static extern IFoo Get(); static int F() { return Get().M(); }", "native_foo().M()")]
    public void Transpile_InterfaceNamedWhereNothingIsHeld_IsLeftAlone(string member, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile("using MinuteOS.Attributes; "
            + "public interface IFoo { int M(); } public class Ref : IFoo { public int M() { return 1; } } public class W { " + member + " }", "W.cs").OutputFiles.Select(f => f.Content)));

    [Theory]
    [InlineData("static float F() { return 10000000f; }", "return 10000000.0f;")]
    [InlineData("static float F(float x) { return x * 2F + 1e3f + .5f; }", "x * 2.0f + 1000.0f + 0.5f")]
    [InlineData("static double F(double x) { return x * 1_000.5 + 1d + 1e20; }", "x * 1000.5 + 1.0 + 1E+20")]
    public void Transpile_RealLiteral_IsWrittenFromItsValue(string member, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile("public class W { " + member + " }", "W.cs").OutputFiles.Select(f => f.Content)));

    [Theory]
    // an array is a span: never null, and no two are told apart
    [InlineData("static int[] all; static int F() { return all == null ? 1 : 2; }", "`all == null` at W.cs: (0,", "asks whether an array is `null` or the same as another")]
    [InlineData("static int[] all; static void F() { all = null; }", "`null` at W.cs: (0,", "is given for an array, which is a span and never null")]
    [InlineData("static int F(int[] a, int[] b) { return (a ?? b).Length; }", "`a ?? b` at W.cs: (0,", "asks whether an array is `null`")]
    [InlineData("static int F(int[]? a) { return 0; }", "`int[]?` at W.cs: (0,", "is an array that may be `null`")]
    // a class handed over as words has no vtable
    [InlineData("[Packed] [ByVal] public unsafe class Hd { internal byte* p; public virtual int M() { return 1; } }", "`Hd` at W.cs: (0,", "is `[Packed]` and dispatches (`W.Hd.M()`)")]
    // what replaces a native's member goes by the native's name for it
    [InlineData("[CppName(\"Box\")] public class NB { [CppName(\"Size\")] public virtual extern int Sz(); } public class D : NB { public override int Sz() { return 3; } }", "`W.D.Sz()` at W.cs: (0,", "replaces `W.NB.Sz()`, which the native calls `Size`")]
    // an abstract class by value is no more than an interface by value
    [InlineData("[ByVal] public abstract class Sh { public abstract int Area(); } static int F(Sh s) { return s.Area(); }", "`Sh` at W.cs: (0,", "is an abstract class, which nothing holds by value: write `Sh?`")]
    // the constructor C# makes for a class that declares none has no call written to refuse
    [InlineData("[ByVal] public class B { public int w; public B(params int[] a) { w = 1; } } [ByVal] public class D : B { }", "`D` at W.cs: (0,", "declares no constructor, and the one C# makes for it constructs `B` with nothing")]
    [InlineData("[ByVal] public class B { public int w; B(int x = 0) { w = x; } public B(params int[] a) { w = 1; } } [ByVal] public class D : B { }", "`D` at W.cs: (0,", "declares no constructor, and the one C# makes for it constructs `B` with nothing")]
    // a type named through a class template given a type parameter
    [InlineData("public class G<T> { public class Node { public T v; } } public class H<U> { public G<U>.Node? at; }", "`G<U>.Node` at W.cs: (0,", "names `Node` through `W.G<U>`, whose arguments are type parameters here")]
    [InlineData("public class G<T> { public class In { public T t; } } public static T F<T>(G<T>.In x) { return x.t; }", "`G<T>.In` at W.cs: (0,", "names `In` through `W.G<T>`, whose arguments are type parameters here")]
    // `%` is for integers
    [InlineData("static double F(int n) { return n % 2d; }", "`n % 2d` at W.cs: (0,", "takes the remainder of a real")]
    [InlineData("static float F(float x) { x %= 2.5f; return x; }", "`x %= 2.5f` at W.cs: (0,", "takes the remainder of a real")]
    // a value has no object to point at
    [InlineData("static object F(uint x) { return x; }", "`x` at W.cs: (0,", "is a value taken as an `object`")]
    [InlineData("static int G(object o) { return 1; } static int F(string s) { return G(s); }", "`s` at W.cs: (0,", "is a value taken as an `object`")]
    [InlineData("[CppName(\"native_print\")] static int P([CppType(\"const char*\")] string f, params object[] a) => 0; static int F() { return P(\"%s\", (object)\"y\"); }", "`\"y\"` at W.cs: (0,", "is a value taken as an `object`")]
    [InlineData("static int F(object o) { return (int)o; }", "`(int)o` at W.cs: (0,", "takes a value out of an `object`")]
    // a native's stand-in is not declared, so an interface of the program has nothing to call through it
    [InlineData("public interface IP { [CppName(\"vee\")] int V(); }", "`W.IP.V()` at W.cs: (0,", "is a native's stand-in (`[CppName]`) in an interface the program declares")]
    public void Transpile_WhatCppHasNoFormOf_IsRefused(string member, string at, string what)
    {
        var message = Assert.Throws<TranspileException>(() => _transpiler.Transpile("using MinuteOS.Attributes; public class W { " + member + " }", "W.cs")).Message;
        Assert.StartsWith(at, message);
        Assert.Contains(what, message);
    }

    [Theory]
    // what a native takes as `object` is the argument as it stands; a pointer is an `object` anywhere
    [InlineData("[CppName(\"native_print\")] static int P([CppType(\"const char*\")] string f, params object[] a) => 0; static int F(uint x) { return P(\"%u %s\", x, \"y\"); }", "native_print(\"%u %s\", x, \"y\")")]
    [InlineData("public class K { } static object F(K? k) { return k; }", "return k;")]
    // what meets a native is its header's to say: a null for its array, a value into or out of its `object`, its array tested
    [InlineData("[CppName(\"native_table\")] static int Nu(int[]? a, int n) => 0; static int[] all; static int F(bool c) { return Nu(null, 0) + Nu(c ? all : null, 1); }", "native_table(c ? all : NULL, 1)")]
    [InlineData("[CppName(\"g_mode\")] static object Mode; static uint F(uint x) { Mode = x; return (uint)Mode; }", "g_mode = x;")]
    [InlineData("[CppName(\"g_tab\")] static int[] Tab => null; static bool F() { return Tab == null; }", "g_tab == NULL")]
    // an operator of the program is a call, whatever it takes
    [InlineData("public struct V { public int n; public static bool operator ==(V a, int[] b) { return a.n == b.Length; } public static bool operator !=(V a, int[] b) { return a.n != b.Length; } } static bool F(V v, int[] a) { return v == a; }", "op_Equality")]
    // a `[Packed]` class that only holds a type that dispatches, or is a reference, is not one that dispatches by value
    [InlineData("[Packed] [ByVal] public unsafe class Hd { internal byte* p; public interface IK { int F(); } } static Hd Get() { Hd h = default; return h; }", "Hd")]
    // a type the parameter is pinned to is what C++ holds
    [InlineData("[ByVal] public abstract class Sh { public abstract int Area(); } static int F([CppType(\"Sh&\")] Sh s) { return s.Area(); }", "Sh& s")]
    // a static or a constant of an interface is not called through it
    [InlineData("public interface IP { [CppName(\"native_use\")] static int Use(int a) => 0; int M(); } static int F(IP? p) { return p.M() + IP.Use(1); }", "native_use(1)")]
    [InlineData("static int[] all; static void F() { all = default; }", "all = {}")]
    public void Transpile_WhatIsNoBoxAndNoNull_IsLeftAlone(string member, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile("using MinuteOS.Attributes; public class W { " + member + " }", "W.cs").OutputFiles.Select(f => f.Content)));

    [Fact]
    public void Transpile_ReplacementCppChecksAgainstWhatItReplaces_IsWrittenSoThatItHolds()
    {
        // a narrower return needs its class defined first; an accessor replaced alone brings the other along
        var header = _transpiler.Transpile("public class B { public virtual B? Other => null; public virtual int Q { get; set; } } "
            + "public class D : B { E? e; public override E? Other => e; public override int Q { set { } } } public class E : B { }", "W.cs")
            .OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.True(header.IndexOf("class E : public B\n") < header.IndexOf("class D : public B\n"), header);
        Assert.Contains("using B::Q;", header);
        // the accessor a replacement does not declare is the nearest one's up the chain, for a store as for the name
        var chain = string.Concat(_transpiler.Transpile("public class B { public virtual int Q { get; set; } } public class M : B { public override int Q => 5; } "
            + "public class D : M { public override int Q { set { } } } public class W { static void F(M? m, D? d) { m.Q = 3; d.Q = 4; } }", "W.cs").OutputFiles.Select(f => f.Content));
        Assert.Contains("using B::Q;", chain);
        Assert.Contains("using M::Q;", chain);
        Assert.Contains("m->Q(3);", chain);
        Assert.Contains("d->Q(4);", chain);
    }

    // C++ initializes a class's own members, each once
    [Theory]
    [InlineData("public struct Q { public int x, y; [Constexpr] public Q(int a) { x = a; y = 2; y = a + 1; } }", "constexpr explicit Q(int a) : x(a), y(2)\n", "        y = __t0;\n")]
    [InlineData("[ByVal] public class B { public int x; } [ByVal] public class Q : B { public int y; [Constexpr] public Q(int a) { y = a; x = 1; } }", "constexpr explicit Q(int a) : y(a)\n", "        x = 1;\n")]
    [InlineData("[ByVal] public class Q { int a; public int b; [Constexpr] public Q(int x) { b = x; a = x + 1; } }", "constexpr explicit Q(int x) : b(x), a(x + 1)\n", "    {\n    }\n")]
    public void Transpile_ConstexprConstructor_InitializesItsOwnMembersOnce(string source, string initializers, string body)
    {
        var h = _transpiler.Transpile("using MinuteOS.Attributes; " + source, "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains(initializers, h);
        Assert.Contains(body, h);
    }

    [Fact]
    public void Transpile_ParenthesizedTarget_IsTheTarget()
    {
        var cpp = string.Concat(_transpiler.Transpile("using MinuteOS.Attributes; [ByVal] public class It { public int v; public int P { get { return v; } set { v = value; } } } "
            + "public class W { static int n; static void F(It? p, int x) { (p.P) = x; ((p.P)) += 2; (n)++; } }", "W.cs").OutputFiles.Select(f => f.Content));
        Assert.Contains("p->P(x);", cpp);
        Assert.Contains("p->P(p->P() + 2);", cpp);
        Assert.Contains("n++;", cpp);
        // C# judges the source as written
        Assert.Contains("CS1026", Assert.Throws<TranspileException>(() => _transpiler.Transpile("public class W { static int M(int x) { ++(x; return x; } }", "W.cs")).Message);
        Assert.Contains("CS0103", Assert.Throws<TranspileException>(() => _transpiler.Transpile("public class W { static int F() { return 1; } static void M() { (_) = F(); } }", "W.cs")).Message);
        // the parentheses leave spaces, so a location after them is the source's
        Assert.Contains("W.cs: (0,174)", Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            "using MinuteOS.Attributes; [ByVal] public class It { public int v; public int P { get { return v; } set { v = value; } } } "
            + "public class W { static void F(It? p) { (p.P) = 1; decimal d = 0; } }", "W.cs")).Message);
    }

    [Fact]
    public void Transpile_ClassThatListsWhatIsNoClassInCpp_DerivesFromTheRest()
        => Assert.Contains("class K : public IA\n", _transpiler.Transpile("using MinuteOS.Attributes; [Structural] public interface IS { } public interface IA { } "
            + "public class K : IS, IA, System.IDisposable, System.IEquatable<K> { public void Dispose() { } public bool Equals(K? o) { return true; } }", "W.cs")
            .OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content.Replace("\r", ""));

    [Fact]
    public void Transpile_InterfaceThatDerives_DerivesInCppFromWhatIsAClassThere()
        => Assert.Contains("class IB : public IA\n", _transpiler.Transpile("using MinuteOS.Attributes; [Structural] public interface IS { } "
            + "public interface IA { int M(); } public interface IB : IS, IA, System.IDisposable, System.IComparable<IB> { int X(); }", "W.cs")
            .OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content.Replace("\r", ""));

    [Fact]
    public void Transpile_IndexerThatIsReplaced_IsVirtual()
    {
        var header = System.Text.RegularExpressions.Regex.Replace(_transpiler.Transpile(
            "public class B { public virtual int this[int i] => i; } public class D : B { public override int this[int i] => i + 1; }", "W.cs")
            .OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content, @"\s+", " ");
        Assert.Contains("virtual int operator[](int i) const { return i; }", header);
        Assert.Contains("int operator[](int i) const override { return i + 1; }", header);
        Assert.Contains("virtual int operator[](int i) const = 0;", _transpiler.Transpile("public interface IP { int this[int i] { get; } }", "W.cs")
            .OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content);
    }

    [Theory]
    // a member a base class brings is no override of the interface's: a default body would win, a pure one leave the class abstract
    [InlineData("public interface IX { int F() => 2; } public class Bx { public int F() { return 1; } } public class Dx : Bx, IX { }", "`Dx` at W.cs: (0,", "leaves `IX.F` to `Bx.F()`")]
    [InlineData("public interface IX { int P { get; } } public class Bx { public int P => 1; } public class Dx : Bx, IX { }", "`Dx` at W.cs: (0,", "leaves `IX.P` to `Bx.P`")]
    // an interface a base implements is a base of the C++ class already
    [InlineData("public interface IE { int V { get; } } public class E1 : IE { public int V => 2; } public class E2 : E1, IE { }", "`E2` at W.cs: (0,", "derives from `IE` twice, through `E1` and `IE`")]
    [InlineData("public interface IA { int M(); } public interface IB : IA { } public class K : IA, IB { public int M() { return 3; } }", "`K` at W.cs: (0,", "derives from `IA` twice, through `IA` and `IB`")]
    [InlineData("public interface IA { int M(); } public interface IB : IA { } public interface IC : IA { } public interface ID : IB, IC { }", "`ID` at W.cs: (0,", "derives from `IA` twice, through `IB` and `IC`")]
    // a member with the signature of one its interface derives: C# has two, C++ one function
    [InlineData("public interface IA { int P => 1; } public interface IB : IA { new int P => 2; }", "`IB.P` at W.cs: (0,", "hides `IA.P`")]
    [InlineData("public interface IA { int this[int i] => 1; } public interface IB : IA { new int this[int i] => 2; }", "`IB.this[int]` at W.cs: (0,", "hides `IA.this[int]`")]
    [InlineData("public interface IA { int G(); } public interface IB : IA { new int G(); }", "`IB.G()` at W.cs: (0,", "hides `IA.G()`")]
    // what an interface derives from is the listing class's to implement as well
    [InlineData("public interface IA { int M(); } public interface IB : IA { } public class B { public int M() { return 1; } } public class D : B, IB { }", "`D` at W.cs: (0,", "leaves `IA.M` to `B.M()`")]
    // C++ has no virtual template, and finds a static of a type argument by name alone
    [InlineData("public interface IP { T Get<T>(T a); }", "`Get` at W.cs: (0,", "C++ has no virtual template")]
    [InlineData("public class B { public virtual T Get<T>(T a) { return a; } }", "`Get` at W.cs: (0,", "C++ has no virtual template")]
    [InlineData("public interface IZ { static virtual int Dv(int v) { return v; } }", "`IZ` at W.cs: (0,", "a `static virtual` member")]
    public void Transpile_InterfaceMappingCppDoesNotHave_IsRefused(string source, string at, string what)
    {
        var message = Assert.Throws<TranspileException>(() => _transpiler.Transpile(source, "W.cs")).Message;
        Assert.Contains(at, message);
        Assert.Contains(what, message);
    }

    [Fact]
    public void Transpile_OverrideOfWhatImplementsAnInterface_IsNoClash()
        => Assert.Contains("int V() const override { return 1; }", _transpiler.Transpile(
            "public interface IP { int V { get; } } public abstract class A : IP { public abstract int V { get; } } public class K : A { public override int V => 1; }", "W.cs")
            .OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content);

    [Theory]
    [InlineData("static async Task<int> G<T>(T a) { await Task.Yield(); return 1; }")]
    [InlineData("static Task G<T>(T a) { return Task.CompletedTask; }")]
    public void Transpile_GenericMethodThatReturnsATask_IsRefused(string member)
        => Assert.Contains("`G<T>` at W.cs: (1,", Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            "using System.Threading.Tasks;\npublic class W { " + member + " }", "W.cs")).Message);

    [Fact]
    public void Transpile_EnumStepOfARegisterField_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            using MinuteOS.Attributes;
            public enum E : byte { X = 1, Y = 2 }
            [CppName("uint32_t")] [RegisterFields("REG")] public struct Bits { public E Lo { get; set; } }
            public class W { static Bits r; static void Up() { r.Lo++; } }
            """, "G.cs"));
        Assert.Contains("'++' on register field 'Lo'", ex.Message);
    }

    [Theory]
    [InlineData("return e | await One();", "(E)((uint8_t)f.__x0 | (uint8_t)f.__x1)")]
    [InlineData("return ~await One();", "(E)~(uint8_t)f.__x0")]
    [InlineData("e |= await One(); return e;", "e = (E)((uint8_t)f.__x0 | (uint8_t)f.__x1);")]
    [InlineData("return (E)((await One()) - (await One()));", "auto&& __t0 = (uint8_t)((uint8_t)f.__x0 - (uint8_t)f.__x1);")]
    [InlineData("return (E)((await One()) - (await One()));", "auto&& __t1 = (E)__t0;")]
    public void Transpile_EnumArithmeticOnAnAwaitedValue_IsTheSameRule(string body, string emitted)
    {
        // the await decomposition brings the operands in frame slots; what the operator builds from them is not its to say
        var cpp = string.Concat(_transpiler.Transpile("using System.Threading.Tasks; public enum E : byte { X = 1, Y = 2 } public class W { static E e; "
            + "static async Task<E> One() { await Task.Yield(); return E.X; } static async Task<E> Go() { " + body + " } }", "G.cs").OutputFiles.Select(f => f.Content));
        Assert.Contains(emitted, cpp);
    }

    [Theory]
    [InlineData("static E Old() { return e++; }", "`e++` at G.cs: (0,", "steps an enum where its old value is used - step it in a statement of its own")]
    [InlineData("static E Far() { return Get().at |= E.X; }", "`Get().at |= E.X` at G.cs: (0,", "reads and stores an enum through `Get().at`, which cannot be evaluated twice - take the target into a local first")]
    [InlineData("static E Far() { return ++Get().at; }", "`++Get().at` at G.cs: (0,", "reads and stores an enum through `Get().at`, which cannot be evaluated twice - take the target into a local first")]
    [InlineData("static E Q { get; set; } static void Prop() { Q++; }", "`Q++` at G.cs: (0,", "steps an enum through a property - assign it the stepped value (`P = P + 1`)")]
    public void Transpile_EnumStoreThatCannotBeWrittenOut_FailsLoud(string member, string where, string why)
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("public enum E : byte { X = 1, Y = 2 } public class W { static E e; E at; "
            + "static W? one; static W? Get() { return one; } " + member + " }", "G.cs"));
        Assert.Contains(where, ex.Message);
        Assert.Contains(why, ex.Message);
    }

    [Fact]
    public void Transpile_Interface_GeneratesPureVirtualClass()
    {
        var result = _transpiler.Transpile("""
            public interface IFoo
            {
                void DoSomething();
                int GetValue();
            }
            """, "IFoo.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("class IFoo", header);
        Assert.Contains("virtual void DoSomething() = 0;", header);
        Assert.Contains("virtual int GetValue() = 0;", header);
    }

    [Fact]
    public void Transpile_Property_GeneratesAccessors()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class Foo
            {
                public int Value { get; set; }
            }
            """, "Foo.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("int Value() const", header);
        Assert.Contains("void Value(int value)", header);
    }

    [Fact]
    public void Transpile_ConstField_GeneratesConstexpr()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class Foo
            {
                private const int MaxSize = 256;
            }
            """, "Foo.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("static constexpr int MaxSize = 256;", header);
    }

    [Fact]
    public void Transpile_ByteArray_MapsToWritableSpan()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class Foo
            {
                public byte[] Data;
            }
            """, "Foo.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        // A C# array is a contiguous writable view -> the ported writable Span<T>.
        Assert.Contains("Span<uint8_t> Data;", header);
        Assert.Contains("#include <base/Span.h>", header);
    }

    [Fact]
    public void Transpile_EnumMemberAccess_UsesScopeResolution()
    {
        var result = _transpiler.Transpile("""
            public enum State { Idle, Active }
            [ByVal] public class Foo
            {
                public bool IsIdle => _state == State.Idle;
                private State _state;
            }
            """, "Foo.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("State::Idle", header);
    }

    [Fact]
    public void Transpile_AsyncMethod_HeaderPresentsDirectResumeAbi()
    {
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            [ByVal] public class Foo
            {
                public async Task<int> Leaf() { return 1; }
                public async Task<int> DoWork() { int x = await Leaf(); return x + 41; }  // framed
            }
            """, "Foo.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        // The direct-resume ABI: async_res_t M(_drState, void*, ...) - the caller's
        // resume state + frame as call linkage, no Task return type.
        Assert.Contains("async_res_t DoWork(_drState __ret, void* __retf);", header);
        // A framed method befriends its file-local frame struct so the static state
        // bodies reach private members; there is no step thunk and no body member.
        Assert.Contains("friend struct __frame_Foo_DoWork;", header);
        Assert.DoesNotContain("_DoWork_body", header);
        Assert.DoesNotContain("_DoWork_step", header);
        Assert.DoesNotContain("Task", header);
        Assert.Contains("#include <kernel/async.h>", header);
    }

    [Fact]
    public void Transpile_AsyncHeaderDeclaration_HasCallerFrameThenParams()
    {
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            [ByVal] public class Foo
            {
                public async Task<int> Read(int reg, int count) { return reg; }
            }
            """, "Foo.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("async_res_t Read(_drState __ret, void* __retf, int reg, int count);", header);
    }

    [Fact]
    public void Transpile_AsyncBody_EmitsFrameStateMachine()
    {
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            [ByVal] public class Probe
            {
                public async Task<int> ReadRegister(int reg) { return reg; }
                public async Task WriteByte(int value) { }

                public async Task<int> Measure(int a)
                {
                    int x = await ReadRegister(a);
                    await WriteByte(x);
                    return x;
                }
            }
            """, "Probe.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;

        // 'a' is used (await argument) and 'x' crosses the await, so both are framed -
        // and they share one slot: 'a' dies as the await call consumes it, 'x' is born
        // by the store after it (per-instruction intra-state interference). The frame
        // is an opaque record headed by the _DrLink call linkage - no AsyncFrame.
        Assert.Contains("_DrLink __dr; Probe* __self; int _a_x;", cpp);
        // Direct-resume entry takes the caller's linkage; it seeds the frame and
        // snapshots used parameters, then runs state 0.
        Assert.Contains("async_res_t Probe::Measure(_drState __ret, void* __retf, int a)", cpp);
        Assert.Contains("__f->__self = this;", cpp);
        Assert.Contains("__f->_a_x = a;", cpp);            // parameter snapshotted in the entry
        Assert.Contains("return __frame_Probe_Measure::s0(__f, {});", cpp);
        Assert.Contains("_drEnter(::MemPoolGet<__frame_Probe_Measure>(), __ret, __retf)", cpp);
        // Transpiled child: our resume state + frame ride the call as its linkage
        // (args once); the child's result arrives in registers as __in on resume.
        Assert.Contains("ReadRegister(&s1, __base, f._a_x)", cpp);
        Assert.Contains("f._a_x = (int)_ASYNC_RES_VALUE(__in);", cpp);
        // Completion frees via the statically-known pool and trampolines.
        Assert.Contains("return _drComplete(::MemPoolGet<__frame_Probe_Measure>(), __base, (intptr_t)(f._a_x));", cpp);
        Assert.DoesNotContain("AsyncSpec", cpp);
        Assert.DoesNotContain("_async_epilog", cpp);
        // No macros.
        Assert.DoesNotContain("async_def", cpp);
        Assert.DoesNotContain("async_return", cpp);
    }

    [Fact]
    public void Transpile_AsyncForLoopCounter_IsPlainLocalNotFramed()
    {
        // An await-free counter loop is single-state, so its counter never crosses
        // a suspension and must stay a plain typed local - not `f.<slot>`, which
        // would reference a nonexistent frame field (and there is no `f` at all in
        // a frameless async method).
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            [ByVal] public class W
            {
                public async Task<int> Leaf(int n) { return n; }
                public async Task<int> Framed(int n)
                {
                    int acc = 0;
                    for (int i = 0; i < 3; i++) { acc = acc + i; }
                    int r = await Leaf(n);
                    return acc + r;
                }
                public async Task<int> Frameless(int n)
                {
                    int acc = 0;
                    for (int i = 0; i < n; i++) { acc = acc + i; }
                    return acc;
                }
            }
            """, "W.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // both build the per-body IR, so both dissolve the for to the rewrite -
        // the counter stays a plain scoped local in each (framed and frameless
        // are both single-state for an await-free loop)
        Assert.Contains("int i = 0;", cpp);
        Assert.Contains("if (!(i < 3)) break;", cpp);   // framed method
        Assert.Contains("if (!(i < n)) break;", cpp);   // frameless method
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(cpp, @"for \(;; i\+\+\)").Count);
        Assert.DoesNotContain("f.i = 0", cpp);          // never force-framed
    }

    [Fact]
    public void Transpile_ArrowBodiedTailSuspend_IsFrameless()
    {
        // `=> await Intrinsic()` is a tail suspend just like `{ await Intrinsic(); }`
        // - no frame. Previously only the block form was recognized, so the
        // arrow form was needlessly framed.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class T
            {
                public async Task Wait() => await Async.DelayMs(5);
            }
            """, "T.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("return _drSuspend(__ret, __retf, _ASYNC_RES(::Timeout::__raw_value(::Timeout::Milliseconds(5)), AsyncResult::Delay));", cpp);
        Assert.DoesNotContain("__frame_T_Wait", cpp);   // no frame allocated
    }

    [Fact]
    public void Transpile_BlockWrappedTailSuspend_IsFrameless()
    {
        // The realization is derived from the IR's continuation structure, not
        // from the await's syntactic position: a trailing bare block adds scope,
        // not flow, so its tail suspend still has an empty continuation -
        // frameless, like the unwrapped spelling. An explicit `return;` after
        // the await is real flow (a source-mapped close), so that body keeps
        // its frame.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class T
            {
                public async Task A() { { await Async.DelayMs(5); } }
                public async Task B() { await Async.DelayMs(5); return; }
            }
            """, "T.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.DoesNotContain("__frame_T_A", cpp);
        Assert.Contains("return _drSuspend(__ret, __retf, _ASYNC_RES(::Timeout::__raw_value(::Timeout::Milliseconds(5)), AsyncResult::Delay));", cpp);
        Assert.Contains("__frame_T_B", cpp);   // the explicit return keeps the frame
    }

    [Fact]
    public void Transpile_FramelessBodies_BuildPerBodyIr()
    {
        // Frameless bodies build the IR too (docs/tac-ir.md), framing off: a
        // TailSuspend's leading statements dissolve before its tail suspend
        // terminator, and a Forward's control flow dissolves with each return
        // forwarding the task - no frame, no base-emitter path.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class T
            {
                int n;
                public async Task Wait() { n += 1; await Async.DelayMs(5); }
                public Task<int> Fwd(bool b) { if (b) return Task.FromResult(1); return Task.FromResult(2); }
            }
            """, "T.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // TailSuspend: the leading statement runs, then the tail suspend terminator
        Assert.Matches(@"n \+= 1;\s*return _drSuspend\(__ret, __retf, _ASYNC_RES\(::Timeout::__raw_value\(::Timeout::Milliseconds\(5\)\), AsyncResult::Delay\)\);", cpp);
        // Forward: the if dissolves, each return forwards the completed task
        Assert.Contains("if (b)", cpp);
        Assert.Contains("return _ASYNC_RES((intptr_t)(1), AsyncResult::Complete);", cpp);
        Assert.Contains("return _ASYNC_RES((intptr_t)(2), AsyncResult::Complete);", cpp);
        Assert.DoesNotContain("__frame_T_Wait", cpp);
        Assert.DoesNotContain("__frame_T_Fwd", cpp);
    }

    [Fact]
    public void Transpile_ExpressionLowering_EdgeCases()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class A { public int Count => 1; }
            [ByVal] public class B : A { public int Get() => base.Count; }
            [ByVal] public unsafe class Node { public Node? next; public int Value { get => Value; set { } } }
            [ByVal] public unsafe class C
            {
                public void WriteProp(Node? n) { n.Value = 3; }
                public int SpanLen(int[] a) => a.Length;
                [Constexpr] private static readonly int[] Table = { 1, 2, 3 };
                public int TableLen() => Table.Length;
            }
            """, "E.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // base.Property read keeps its getter parentheses
        Assert.Contains("return A::Count();", header);
        // property write through a T? pointer uses -> (read path already did)
        Assert.Contains("n->Value(3);", cpp);
        // .Length: the span's for an array that is one, the initializer's count for a table
        Assert.Contains("return (int)a.Length();", header);
        Assert.Contains("int TableLen() { return 3; }", header);
    }

    [Fact]
    public void Transpile_HeaderGeneration_EdgeCases()
    {
        var result = _transpiler.Transpile("""
            namespace n;
            [ByVal] public class Base { public int X; }
            [ByVal] public class Derived : n.Base { }
            [ByVal] public class Ring<T>
            {
                private T head = default!;
                public T Head { get { return head; } set { head = value; } }
                public static bool operator ==(Ring<T> a, Ring<T> b) { var r = true; return r; }
                public static bool operator !=(Ring<T> a, Ring<T> b) => !(a == b);
            }
            [ByVal] public class Box { public static int Count { get => _c; set { _c = value; } } private static int _c; }
            """, "N.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        // base clause goes through the type mapper - no raw dotted C# name
        Assert.Contains("class Derived : public ::n::Base", header);
        Assert.DoesNotContain("n.Base", header);
        // statement-bodied property + operator in a class template are defined inline
        // (a template member cannot be split to the .cpp)
        Assert.Contains("T Head() const", header);
        Assert.Contains("return head;", header);
        Assert.Contains("static bool op_Equality(::n::Ring<T> a, ::n::Ring<T> b)", header);
        // a static property's block-bodied setter keeps `static`
        Assert.Contains("static void Count(int value)", header);
    }

    [Fact]
    public void Transpile_StaticArrayTable_DeclaresInClassDefinesOutOfLine()
    {
        // A non-constexpr static array table declares `static T x[];` in-class
        // (incomplete array is legal on a static data member) and defines with its
        // initializer in the .cpp - where [Section]/[Used] placement can land.
        var result = _transpiler.Transpile("""
            [ByVal] public class T
            {
                static readonly int[] Table = { 1, 2, 3 };
                public int F() => Table[0];
            }
            """, "T.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("static int Table[];", header);
        Assert.Contains("int T::Table[] = { 1, 2, 3 };", cpp);
    }

    [Fact]
    public void Transpile_InstanceArrayTable_FailsHard()
    {
        // An instance array field with an initializer has no legal C++ lowering.
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            [ByVal] public class T
            {
                readonly int[] table = { 1, 2, 3 };
                public int F() => table[0];
            }
            """, "T.cs"));
        Assert.Contains("static", ex.Message);
    }

    [Fact]
    public void Transpile_CppNameField_IsNativeStubNotEmitted()
    {
        // GetDeclaredSymbol(FieldDeclarationSyntax) is null (the symbol lives on the
        // variable declarator), so IsNativeStub used to miss [CppName] fields and
        // emit a bogus member + out-of-line definition for a native global.
        var result = _transpiler.Transpile("""
            [ByVal] public class R
            {
                [CppName("::g_reg")] internal static uint Reg;
                public uint Read() => Reg;
            }
            """, "R.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.DoesNotContain("Reg;", header);        // no member declaration
        Assert.Contains("return ::g_reg;", header);   // usage maps to the native name
    }

    [Fact]
    public void Transpile_SingleReturnBody_InlinesIntoHeader()
    {
        // `{ return expr; }` is an arrow body in disguise: emit it inline in the
        // header (inlines into callers) rather than one out-of-line copy in the .cpp.
        // A void expression-statement body stays out-of-line (may use runtime helpers).
        var result = _transpiler.Transpile("""
            [ByVal] public class W
            {
                private int v;
                public int Get() { return v + 1; }        // single return -> header
                public void Set(int x) { v = x; }         // void statement -> .cpp
            }
            """, "W.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("int Get() { return v + 1; }", header);   // inlined
        Assert.DoesNotContain("W::Get", cpp);                     // not out-of-line
        Assert.Contains("void W::Set(int x)", cpp);               // still out-of-line
    }

    [Fact]
    public void Transpile_PatternSwitchLabel_FailsHard()
    {
        // A `case ... when` / pattern label has no C++ switch equivalent; silently
        // emitting `default:` would reroute control flow, so it must fail loud.
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            [ByVal] public class P
            {
                public int F(object o)
                {
                    switch (o) { case int x when x > 0: return 1; default: return 0; }
                }
            }
            """, "P.cs"));
        Assert.Contains("cannot be lowered to a C++ switch", ex.Message);
    }

    [Fact]
    public void Transpile_UsedParams_AreFramedAndSnapshottedInEntry()
    {
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            [ByVal] public class Probe
            {
                public async Task<int> ReadRegister(int reg) { return reg; }

                public async Task<int> Mix(int a, int b)
                {
                    int sum = a + b;                 // sum: a plain local, used only in state 0
                    int x = await ReadRegister(sum); // x crosses the await
                    return x;
                }
            }
            """, "Probe.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // The body runs in a separate function with no access to the entry's args, so
        // every used parameter is framed and snapshotted by the entry. 'sum' lives in a
        // single state, so it stays a plain C++ local computed from the framed params
        // (through the declaration initializer's TAC step).
        Assert.Contains("_DrLink __dr; Probe* __self; int _a_x; int b;", cpp);
        Assert.Contains("__f->_a_x = a;", cpp);
        Assert.Contains("__f->b = b;", cpp);
        Assert.Contains("auto&& __t0 = f._a_x + f.b;", cpp);
        Assert.Contains("int sum = __t0;", cpp);
    }

    [Fact]
    public void Transpile_SlotColoring_MergesNonOverlappingFramedVars()
    {
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            namespace probe;
            [ByVal] public class P
            {
                public async Task<int> R(int reg) { return reg; }
                public async Task<int> Seq(int a)
                {
                    int x = await R(a);
                    int use1 = x + 1;      // x dead after here
                    int y = await R(use1);
                    return y + 2;          // a is long dead; y reuses a's slot
                }
            }
            """, "P.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // per-instruction interference: 'a' dies as the first call consumes it, 'x' is
        // born by the store after it and dies computing use1, 'y' is born at the
        // second store. Three framed vars, disjoint live ranges -> ONE slot.
        Assert.Contains("_DrLink __dr; P* __self; int _a_x_y;", cpp);
        Assert.Contains("__f->_a_x_y = a;", cpp);               // 'a' seeded into the shared slot
        Assert.Contains("f._a_x_y = (int)__r.u.value;", cpp);        // 'x'/'y' reuse it
        Assert.Contains("auto&& __t1 = f._a_x_y + 2;", cpp);    // return reads 'y' from it (TAC temp)
        Assert.Contains("(intptr_t)(__t1)", cpp);
    }

    [Fact]
    public void Transpile_AwaitInForLoop_LowersToCfgStates()
    {
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            [ByVal] public class Probe
            {
                public async Task<int> ReadRegister(int reg) { return reg; }

                public async Task<int> Sum()
                {
                    int total = 0;
                    for (int i = 0; i < 4; i++)
                    {
                        int s = await ReadRegister(i);
                        total = total + s;
                    }
                    return total;
                }
            }
            """, "Probe.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // Counter, accumulator, and the awaited result all cross states -> framed.
        Assert.Contains("_DrLink __dr; Probe* __self; int total; int i; int s;", cpp);
        // The for-loop is lowered to a header/body/increment state machine, not a
        // C++ for-loop, with the counter initialized/tested/incremented in the frame.
        Assert.Contains("f.i = 0;", cpp);
        Assert.Contains("= f.i < 4;", cpp);   // loop-header condition TAC'd in its own state
        Assert.Contains("f.i++;", cpp);
        // The original C++ for-loop is gone, replaced by state transitions.
        Assert.DoesNotContain("for (int", cpp);
        Assert.DoesNotContain("for (f.i", cpp);
    }

    // A no-await async is frameless - covered by Transpile_NoSuspendAsync_IsFrameless.

    [Fact]
    public void Transpile_Struct_GeneratesStruct()
    {
        var result = _transpiler.Transpile("""
            public struct Point
            {
                public int X;
                public int Y;
            }
            """, "Point.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("struct Point", header);
        Assert.Contains("int X;", header);
        Assert.Contains("int Y;", header);
    }

    [Fact]
    public void Transpile_HeaderOnly_NoImplFile()
    {
        var transpiler = new TranspilerDriver(new TranspilerOptions { HeaderOnly = true });
        var result = transpiler.Transpile("""
            [ByVal] public class Foo
            {
                public void DoWork() { int x = 1; int y = 2; int z = 3; }
            }
            """, "Foo.cs");

        Assert.Single(result.OutputFiles);
        Assert.EndsWith(".h", result.OutputFiles[0].RelativePath);
    }

    [Fact]
    public void Transpile_CustomTypeMap_UsesOverride()
    {
        var typeMap = TypeMap.CreateDefault();
        typeMap.Primitives["string"] = "MyString";

        var transpiler = new TranspilerDriver(new TranspilerOptions { TypeMap = typeMap });
        var result = transpiler.Transpile("""
            [ByVal] public class Foo
            {
                public string Name;
            }
            """, "Foo.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("MyString Name;", header);
    }

    [Fact]
    public void Transpile_StringTheTypeMapMakesAnotherType_IsLeftToCpp()
    {
        var typeMap = TypeMap.CreateDefault();
        typeMap.Primitives["string"] = "const char*";
        Assert.Contains("const char* a = \"x\"; const char* b = \"M\"; const char* c = NULL; #line 1 \"W.cs\" auto&& __t0 = Len(K); #line 1 \"W.cs\" auto&& __t1 = Len(\"kq\");", System.Text.RegularExpressions.Regex.Replace(
            string.Concat(new TranspilerDriver(new TranspilerOptions { TypeMap = typeMap }).Transpile(
                "public static class W { const string K = \"k\"; static int Len(string s) { return 1; } static int M() { string a = \"x\"; string b = nameof(M); string c = null; return Len(K) + Len(K + \"q\"); } }", "W.cs")
                .OutputFiles.Select(f => f.Content)), @"\s+", " "));
    }

    [Fact]
    public void Transpile_CustomFunctionMap_NamesAFunctionOfTheArgumentsAndBringsItsHeader()
    {
        var typeMap = TypeMap.CreateDefault();
        typeMap.Functions["Dev.Send"] = "dev_send";
        typeMap.Functions["System.MathF.Max"] = "std::max";
        var result = new TranspilerDriver(new TranspilerOptions { TypeMap = typeMap }).Transpile(
            "public class Dev { public void Send(int v) { } } public static class W { static float M(Dev d, float x) { d.Send(3); return System.MathF.Max(x, 1.5f); } }", "W.cs");
        var text = string.Concat(result.OutputFiles.Select(f => f.Content));
        // a mapped method of the program's own is the function alone, as it was
        Assert.Contains("dev_send(3);", text);
        Assert.Contains("return std::max(x, 1.5f);", text);
        Assert.Contains("#include <algorithm>", text);
    }

    [Theory]
    // C# has the zero value of every struct; C++ only of one that can be made of nothing
    [InlineData("public struct X { public int v; public X(int a) { v = a; } }", "X() = default;", true)]
    [InlineData("public struct X { public int v; }", "X()", false)]
    [InlineData("public struct X { public int v; public X() { v = 1; } public X(int a) { v = a; } }", "= default", false)]
    [InlineData("public struct X { public int v; public X(int a = 2) { v = a; } }", "X() = default;", true)]
    [InlineData("public struct X { public int v; public X(int a = 2) { v = a; } }", "X() : X(", false)]
    [InlineData("public struct X { public int v = 4; public X(int a) { v = a; } }", "= default", false)]
    public void Transpile_StructWithConstructors_KeepsItsZeroValue(string source, string text, bool emitted)
        => Assert.Equal(emitted, _transpiler.Transpile(source, "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content.Contains(text));

    [Fact]
    public void Transpile_Namespace_EmitsRealNamespaceBlock()
    {
        var result = _transpiler.Transpile("""
            namespace kernel
            {
                [ByVal] public class Widget
                {
                    public int Value;
                    public int Compute(int a) { int x = a + 1; x = x + 1; x = x + 2; return x; }
                }
            }
            """, "Widget.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // A real namespace block, not a comment, so symbols land in kernel:: and link.
        Assert.Contains("namespace kernel", header);
        Assert.Contains("class Widget", header);
        Assert.DoesNotContain("// namespace", header);
        // The .cpp wraps definitions so Widget::Compute resolves to kernel::Widget::Compute.
        Assert.Contains("namespace kernel", cpp);
        Assert.Contains("int Widget::Compute(int a)", cpp);
    }

    [Fact]
    public void Transpile_DottedNamespace_UsesCpp17NestedForm()
    {
        var result = _transpiler.Transpile("""
            namespace a.b.c
            {
                [ByVal] public class Thing { public int Get(int n) { int x = n; return x; } }
            }
            """, "Thing.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("namespace a::b::c", header);
    }

    [Fact]
    public void Transpile_BaseConstructorInitializer_NamesTheBaseClass()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class Base { public Base(int x) { } }
            [ByVal] public class Derived : Base
            {
                private int _n;
                public Derived(int x, int n) : base(x) { _n = n; _n = _n + 1; _n = _n + 2; }
            }
            """, "Derived.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // C# base(x) becomes a real C++ member-initializer naming the base class.
        Assert.Contains("Derived::Derived(int x, int n) : Base(x)", cpp);
        Assert.DoesNotContain("/* base", cpp);
    }

    [Fact]
    public void Transpile_DelegatingConstructorInitializer_NamesTheClass()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class Widget
            {
                private int _n;
                public Widget() : this(0) { }
                public Widget(int n) { _n = n; _n = _n + 1; _n = _n + 2; }
            }
            """, "Widget.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        // The parameterless ctor has an empty body, so it inlines in the header; it
        // delegates to the (int) ctor by naming the class.
        Assert.Contains("Widget() : Widget(0)", header);
    }

    [Fact]
    public void Transpile_StatementBodies_GoToCppNotInlineComments()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class Box
            {
                private int _v;
                public Box() { _v = 0; }                       // statement-body ctor
                public void Clamp(int x) { if (x < 0) { _v = 0; } else { _v = x; } }
                public void Set(int x) => _v = x;              // expression-bodied setter
            }
            """, "Box.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;

        // Statement bodies are declared in the header and defined in the .cpp via the
        // full translator - never emitted as inline /* ... */ comment placeholders.
        Assert.DoesNotContain("/* _v", header);
        Assert.DoesNotContain("/* if", header);
        Assert.Contains("Box();", header);
        Assert.Contains("void Clamp(int x);", header);
        Assert.Contains("Box::Box()", cpp);
        Assert.Contains("_v = 0;", cpp);
        Assert.Contains("= x < 0;", cpp);   // condition TAC'd (docs/tac-ir.md)
        // Expression-bodied setter still inlines, with the assignment intact.
        Assert.Contains("void Set(int x) { _v = x; }", header);
    }

    [Fact]
    public void Transpile_Operators_AreStaticFunctionsOfTheirNames()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class Timeout
            {
                private uint value;
                public Timeout(uint v) { value = v; }
                public static bool operator ==(Timeout a, Timeout b) => a.value == b.value;
                public static bool operator !=(Timeout a, Timeout b) => a.value != b.value;
                public static bool operator <(Timeout a, Timeout b)
                {
                    if (a.value == 0) { return false; }
                    return a.value < b.value;
                }
                public static bool operator >(Timeout a, Timeout b) { return b < a; }
            }
            """, "Timeout.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;

        Assert.Contains("static bool op_Equality(Timeout a, Timeout b) { return a.value == b.value; }", header);
        Assert.Contains("static bool op_LessThan(Timeout a, Timeout b);", header);
        Assert.Contains("static bool op_GreaterThan(Timeout a, Timeout b) { return Timeout::op_LessThan(b, a); }", header);
        Assert.DoesNotContain("operator", header);
        Assert.Contains("bool Timeout::op_LessThan(Timeout a, Timeout b)", cpp);
        Assert.Matches(@"auto&& __t\d+ = a\.value < b\.value;", cpp);
    }

    [Fact]
    public void Transpile_GetOnlyAutoProperty_WrittenByItsConstructor_StoresToTheBackingField()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class Gauge
            {
                public int Level { get; }
                public Gauge(int level) { Level = level; this.Level += 1; Level++; }
            }
            """, "Gauge.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("_prop_Level = level;", cpp);
        Assert.Contains("_prop_Level += 1;", cpp);
        Assert.Contains("_prop_Level++;", cpp);
    }

    private const string Props = """
        using System;
        using MinuteOS.Attributes;
        [ByVal] public class Box { public int V; }
        [ByVal] public class N
        {
            public int V;
            public N? next;
            public static N? head;
            public Box? box;
            public Box plain;
            public int P { get { return V; } set { V = value; } }
            public N? Link { get; set; }
            public ref int R => ref box.V;
            public ref int this[int i] => ref box.V;
            public int this[uint i] { get => V; set { V = value; } }
            [CppName("raw")] public int Raw { get; set; }
            [CppName("peer")] public N? Peer { get; set; }
            [CppName("g_ticks")] public static int Ticks { get; set; }
            public static N? Make() { return null; }
        }

        """;

    private string PropsCpp(string members)
        => _transpiler.Transpile(Props + "[ByVal] public class W { " + members + " }", "W.cs")
            .OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;

    [Theory]
    [InlineData("p.R = 1;", "p->R() = 1;")]
    [InlineData("p.R += 2;", "p->R() += 2;")]
    [InlineData("p.R++;", "p->R()++;")]
    [InlineData("p[0] = 3;", "p->get_Item__int(0) = 3;")]
    [InlineData("p[0]++;", "p->get_Item__int(0)++;")]
    [InlineData("s[0] = 4;", "s[0] = 4;")]
    public void Transpile_WriteThroughARefTheGetterHandsOut_IsAPlainWrite(string statement, string emitted)
    {
        var cpp = PropsCpp("static void M(N? p, Span<int> s) { " + statement + " }");
        Assert.Contains(emitted, cpp);
    }

    [Theory]
    [InlineData("p.Raw++;", "p->raw++;")]
    [InlineData("N.Ticks++;", "g_ticks++;")]
    public void Transpile_NativePropertyStep_StepsTheNativeName(string statement, string emitted)
    {
        var cpp = PropsCpp("static void M(N? p) { " + statement + " }");
        Assert.Contains(emitted, cpp);
    }

    [Theory]
    [InlineData("p.next ??= q;", "p->next ? p->next : (p->next = q);")]
    [InlineData("p!.next ??= q;", "p->next ? p->next : (p->next = q);")]
    [InlineData("N.head ??= q;", "N::head ? N::head : (N::head = q);")]
    [InlineData("N? l = null; l ??= q; p.next = l;", "l ? l : (l = q);")]
    public void Transpile_CoalesceAssignment_TestsThenAssigns(string statement, string emitted)
    {
        var cpp = PropsCpp("static void M(N? p, N? q) { " + statement + " }");
        Assert.Contains(emitted, cpp);
    }

    [Theory]
    [InlineData("static void M(N? p) { p[1u] = 3; }", "an indexer has no setter here")]
    [InlineData("static void M(N? p) { p[1u]--; }", "an indexer has no setter here")]
    [InlineData("static void M(N? p) { p.P++; }", "write `p.P += 1`")]
    [InlineData("static void M(N? p) { --p.P; }", "write `p.P -= 1`")]
    public void Transpile_PropertyWrite_WithNoLowering_FailsLoud(string members, string expected)
    {
        var ex = Assert.Throws<TranspileException>(() => PropsCpp(members));
        Assert.Contains(expected, ex.Message);
    }

    [Theory]
    [InlineData("p.Link ??= q;")]          // a property
    [InlineData("p.plain ??= b;")]         // a by-value object
    [InlineData("N.Make().next ??= q;")]   // reached through a call
    public void Transpile_CoalesceAssignment_ToAnythingButPointerStorage_FailsLoud(string statement)
    {
        var ex = Assert.Throws<TranspileException>(() => PropsCpp("static void M(N? p, N? q, Box b) { " + statement + " }"));
        Assert.Contains("`??=` needs a pointer (T?) field, local or parameter, reached without a call", ex.Message);
    }

    [Theory]
    [InlineData("p.P += 1;", "p->P(p->P() + 1);")]
    [InlineData("p.Peer.P += 1;", "p->peer->P(p->peer->P() + 1);")]     // a duck-typed field is no getter
    [InlineData("a[i].P += 1;", "a[i].P(a[i].P() + 1);")]
    public void Transpile_CompoundPropertyWrite_PrintsItsReceiverTwice(string statement, string emitted)
    {
        Assert.Contains(emitted, PropsCpp("static unsafe void M(N? p, N* a, int i) { " + statement + " }"));
    }

    [Theory]
    [InlineData("N.Make().P += 1;")]     // a call
    [InlineData("p.Link.P += 1;")]       // a getter
    [InlineData("a[i++].P += 1;")]
    public void Transpile_CompoundPropertyWrite_ThroughAReceiverThatRunsCode_FailsLoud(string statement)
    {
        var ex = Assert.Throws<TranspileException>(() => PropsCpp("static unsafe void M(N? p, N* a, int i) { " + statement + " }"));
        Assert.Contains("its receiver would be evaluated twice", ex.Message);
    }

    [Fact]
    public void Transpile_Field_AGetterHandsOutByRef_IsMutable()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class Box { public int V; }
            [ByVal] public class N
            {
                public int own;
                public int bodied;
                public Box held;
                public Box? far;
                public int plain;
                public ref int Own => ref own;
                public ref int Bodied { get { plain++; return ref this.bodied; } }
                public int Plain { get { return plain; } set { ref int x = ref plain; x = value; } }
                public ref int this[int i] => ref held!.V;
                public ref int Far => ref far.V;
            }
            """, "N.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("mutable int own;", header);
        Assert.Contains("mutable int bodied;", header);
        Assert.Contains("mutable Box held;", header);
        // through a pointer it holds, or in a setter, nothing of the getter's own object is handed out
        Assert.Contains("    Box* far;", header);
        Assert.Contains("    int plain;", header);
        Assert.Contains("int& Own() const { return own; }", header);
    }

    [Fact]
    public void Transpile_ConstexprConstructor_HoistsAGetOnlyAutoPropertyStore_AfterTheFields()
    {
        var result = _transpiler.Transpile("""
            using MinuteOS.Attributes;
            [ByVal] public class K { public int raw; public int Value { get; } [Constexpr] public K(int v) { raw = v; Value = v; } }
            [ByVal] public class Early { public int raw; public int Value { get; } [Constexpr] public Early(int v) { Value = v; raw = v; } }
            [ByVal] public class Swapped { public int A { get; } [Constexpr] public int B { get; } [Constexpr] public Swapped(int v) { B = v; A = B + 1; } }
            """, "K.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("constexpr explicit K(int v) : raw(v), _prop_Value(v)", header);
        // the backing field is declared after `raw`: hoisted, `raw(v)` would run first
        Assert.Matches(@"constexpr explicit Early\(int v\) : _prop_Value\(v\)\s*\{[^}]*raw = v;", header);
        // and `_prop_A` before `_prop_B`, whatever order the statements are in
        Assert.Matches(@"constexpr explicit Swapped\(int v\) : _prop_B\(v\)\s*\{[^}]*_prop_A = ", header);
    }

    [Fact]
    public void Transpile_InitAccessor_IsASetter()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class Gauge
            {
                int raw;
                public int Level { get; init; }
                public int Scaled { get { return raw; } init { raw = value * 2; } }
                public Gauge(int level) { Level = level; Scaled = level; }
            }
            """, "Gauge.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("void Level(int value) { _prop_Level = value; }", header);
        Assert.Contains("void Gauge::Scaled(int value)", cpp);
        Assert.Contains("Level(level);", cpp);
    }

    [Theory]
    [InlineData("public class P(uint v) { public uint V => v; }", "primary constructor of `P` at G.cs: (0,14)-(0,22) is not supported")]
    [InlineData("public struct P(uint v) { public uint V => v; }", "primary constructor of `P` at G.cs: (0,15)-(0,23) is not supported")]
    [InlineData("public record R(uint v);", "member kind 'RecordDeclaration' is not supported at G.cs: (0,0)-(0,24)")]
    [InlineData("public delegate uint Fn(uint x);", "member kind 'DelegateDeclaration' is not supported at G.cs: (0,0)-(0,32)")]
    [InlineData("public class W { public record R(uint v); }", "member kind 'RecordDeclaration' is not supported at G.cs: (0,17)-(0,41)")]
    [InlineData("public interface I { delegate uint Fn(uint x); uint F(); }", "member kind 'DelegateDeclaration' is not supported at G.cs: (0,21)-(0,46)")]
    [InlineData("public class W { ~W() { } }", "member kind 'DestructorDeclaration' is not supported at G.cs: (0,17)-(0,25)")]
    [InlineData("public record class R(uint X); public record class R2(uint X, uint Y) : R(X);", "member kind 'RecordDeclaration' is not supported at G.cs: (0,0)-(0,30)")]
    [InlineData("public class P(uint v) { public uint V => v; } public class W { static uint F() { P p = new P(3); return p.V; } }", "primary constructor of `P` at G.cs: (0,14)-(0,22) is not supported")]
    public void Transpile_TypeFormWithNoLowering_FailsLoud(string source, string message)
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile(source, "G.cs"));
        Assert.Contains(message, ex.Message);
    }

    [Theory]
    [InlineData("MinuteOS.Timeout.Ticks(0)")]
    [InlineData("MinuteOS.Timeout.Ms(0u)")]
    [InlineData("MinuteOS.Timeout.Sec(K - K)")]
    [InlineData("MinuteOS.Timeout.Ticks((byte)0)")]
    [InlineData("MinuteOS.Timeout.Ticks(S)")]
    [InlineData("MinuteOS.Timeout.Ticks('\\0')")]
    public void Transpile_ConstantZeroTimeout_FailsLoud(string timeout)
    {
        var source = "public struct V { public static V operator +(V a, V b) => a; } public class W { const uint K = 2; const ushort S = 0; "
            + "static V G(V a) { return a + a; } static MinuteOS.Timeout F() { return " + timeout + "; } }";
        var at = source.IndexOf(timeout);
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile(source, "G.cs"));
        Assert.Contains($"`{timeout}` at G.cs: (0,{at})-(0,{at + timeout.Length}) is no timeout: zero encodes `Timeout.Infinite`", ex.Message);
    }

    [Theory]
    [InlineData("static void F() { Leaf(1); }", "Leaf(1)")]
    [InlineData("static async Task F() { Leaf(1); await Task.Yield(); }", "Leaf(1)")]
    [InlineData("static async Task F() => Leaf(1);", "Leaf(1)")]
    [InlineData("static async Task F() { _ = Leaf(1); await Task.Yield(); }", "Leaf(1)")]
    [InlineData("static void F() => Leaf(1);", "Leaf(1)")]
    [InlineData("static object F() { return Leaf(1); }", "Leaf(1)")]
    [InlineData("static async Task<int> F() { return await (Leaf(1)); }", "Leaf(1)")]
    [InlineData("static Task<int> F() { return Leaf(1).WaitAsync(System.TimeSpan.Zero); }", "Leaf(1)")]
    [InlineData("static int Take(System.Func<Task<int>> f) { return 1; } static Task<int> F() { Take(() => { return Leaf(1); }); return Leaf(2); }", "Leaf(1)")]
    [InlineData("static async Task<int> F() { return await Leaf(1).ConfigureAwait(false); }", "Leaf(1)")]
    [InlineData("static async Task F() { MinuteOS.Async.DelayTicks(5); await Task.Yield(); }", "MinuteOS.Async.DelayTicks(5)")]
    [InlineData("static uint w; static async Task F() { MinuteOS.Async.WaitMask(ref w, 1u, 1u); await Task.Yield(); }", "MinuteOS.Async.WaitMask(ref w, 1u, 1u)")]
    [InlineData("static async Task F() { Task.Yield(); await Leaf(1); }", "Task.Yield()")]
    public void Transpile_TaskNotAwaitedWhereCalled_FailsLoud(string member, string call)
    {
        var source = "using System.Threading.Tasks; public struct V { public static V operator +(V a, V b) => a; } [ByVal] public class W { "
            + "static V G(V a) { return a + a; } static async Task<int> Leaf(int a) { await Task.Yield(); return a; } " + member + " }";
        var at = source.LastIndexOf(call);
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile(source, "G.cs"));
        Assert.Contains($"`{call}` at G.cs: (0,{at})-(0,{at + call.Length}) is a task that is not awaited where it is called", ex.Message);
    }

    [Theory]
    [InlineData("static Task<int> F(bool c) { return c ? Leaf(1) : Leaf(2); }")]
    [InlineData("static Task<int> F() { return (Leaf(1)); }")]
    [InlineData("static Task F() => (Task)Leaf(1);")]
    // a member that only shares the completed task's name
    [InlineData("public class H<T> where T : Task { public T CompletedTask => default!; public static Task F(H<T> me) { return me.CompletedTask; } }")]
    public void Transpile_ReturnedTaskThatIsNoCall_KeepsTheForwardsRefusal(string member)
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("using System.Threading.Tasks; [ByVal] public class W { "
            + "static async Task<int> Leaf(int a) { await Task.Yield(); return a; } " + member + " }", "G.cs"));
        Assert.Contains("unsupported Task return at G.cs: (0,", ex.Message);
    }

    [Theory]
    [InlineData("static int F(int x) { return Run(() => x); }", "() => x", "x")]
    [InlineData("static int F() { int k = 1; return Run(() => k + 1); }", "() => k + 1", "k")]
    [InlineData("static int F() { int k = 1; return Run(() => k = 2); }", "() => k = 2", "k")]
    [InlineData("int fld; int F() { return Run(() => fld); }", "() => fld", "this")]
    [InlineData("int G() { return 1; } int F() { return Run(() => G()); }", "() => G()", "this")]
    [InlineData("int F() { return Run(() => this.GetHashCode()); }", "() => this.GetHashCode()", "this")]
    [InlineData("static int F(int x) { return Map(a => Run(() => a), 1); }", "() => a", "a")]
    [InlineData("static int F(int x) { return Map(a => Run(() => x), 1); }", "() => x", "x")]
    [InlineData("static int F() { const int K = 3; return Run(() => K + n); }", "() => K + n", "K")]
    public void Transpile_LambdaThatCaptures_FailsLoud(string member, string lambda, string captured)
    {
        var source = "public struct V { public static V operator +(V a, V b) => a; } [ByVal] public class W { static V Sum(V a) { return a + a; } "
            + "static int n; static int Run(System.Func<int> f) { return f(); } static int Map(System.Func<int, int> f, int v) { return f(v); } " + member + " }";
        var at = source.IndexOf(lambda);
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile(source, "G.cs"));
        Assert.Contains($"the lambda at G.cs: (0,{at})-(0,{at + lambda.Length}) captures `{captured}`: a lambda is a function here, not a closure - "
            + "nothing holds what it captures. Hand it what it needs as an argument, or write a static method (docs/dialect.md)", ex.Message);
    }

    [Theory]
    [InlineData("static int F() { return Run(() => n + 1); }", "return Run([]() { return n + 1; });")]
    [InlineData("static int F() { return Map(a => a + n, 2); }", "return Map([](auto a) { return a + n; }, 2);")]
    [InlineData("static int F() { return Map(static (int a) => a * 2, 2); }", "return Map([](int a) { return a * 2; }, 2);")]
    // its own parameter is by value: nothing the body runs can change it under an earlier operand
    [InlineData("static int Use(int a, int b) { return a + b; } static int Next() { return ++n; } static int F() { return Map(a => Use(a, Next()), 2); }",
        "return Map([](auto a) { return Use(a, Next()); }, 2);")]
    public void Transpile_LambdaThatCapturesNothing_IsAFunction(string member, string emitted)
        => Assert.Contains(emitted, _transpiler.Transpile("[ByVal] public class W { static int n; static int Run(System.Func<int> f) { return f(); } "
            + "static int Map(System.Func<int, int> f, int v) { return f(v); } " + member + " }", "G.cs")
            .OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content);

    [Theory]
    [InlineData("a => { return a; }")]
    [InlineData("(a) => { return a; }")]
    public void Transpile_BlockBodiedLambda_FailsLoud(string lambda)
    {
        var source = "[ByVal] public class W { static int F() { System.Func<int, int> f = " + lambda + "; return f(1); } }";
        var at = source.IndexOf(lambda);
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile(source, "G.cs"));
        Assert.Contains($"Only expression-bodied lambdas are supported at G.cs: (0,{at})-(0,{at + lambda.Length})", ex.Message);
    }

    [Theory]
    [InlineData("static async Task F() { var t = Task.CompletedTask; await Task.Yield(); }", "t", "t = Task.CompletedTask")]
    [InlineData("static async Task F() { var t = Leaf(1); await Task.Yield(); }", "t", "t = Leaf(1)")]
    [InlineData("static Task<int> P => Leaf(1);", "P", "static Task<int> P => Leaf(1);")]
    [InlineData("static void Each(System.Span<Task> all) { }", "all", "System.Span<Task> all")]
    [InlineData("static void Each(Task[] all) { foreach (var one in all) { } }", "all", "Task[] all")]
    [InlineData("public static explicit operator Task(W w) => Task.CompletedTask;", "operator", "public static explicit operator Task(W w) => Task.CompletedTask;")]
    [InlineData("static void F() { _ = Task.CompletedTask; }", "Task.CompletedTask", "Task.CompletedTask")]
    [InlineData("static bool F() { return Task.CompletedTask.IsCompleted; }", "Task.CompletedTask", "Task.CompletedTask")]
    [InlineData("static T Id<T>(T x) { return x; } static void F() { Id<Task?>(null); }", "Id<Task?>(null)", "Id<Task?>(null)")]
    [InlineData("static T Id<T>(T x) { return x; } static Task F() { return Id<Task>(null!); }", "Id<Task>(null!)", "Id<Task>(null!)")]
    [InlineData("static Task[] All() { return default; }", "All", "static Task[] All() { return default; }")]
    [InlineData("static unsafe void P(Task* p) { }", "p", "Task* p")]
    [InlineData("static Task<int>? kept;", "kept", "kept")]
    [InlineData("static Task[] all = new Task[2];", "all", "all = new Task[2]")]
    [InlineData("static void Take(Task<int> t) { }", "t", "Task<int> t")]
    [InlineData("static Task Idle => Task.CompletedTask;", "Idle", "static Task Idle => Task.CompletedTask;")]
    [InlineData("public static Task operator +(W a, int b) => Task.CompletedTask;", "operator", "public static Task operator +(W a, int b) => Task.CompletedTask;")]
    public void Transpile_HeldTask_FailsLoud(string member, string name, string where)
    {
        var source = "using System.Threading.Tasks; public struct V { public static V operator +(V a, V b) => a; } [ByVal] public class W { "
            + "static V G(V a) { return a + a; } static async Task<int> Leaf(int a) { await Task.Yield(); return a; } " + member + " }";
        var at = source.LastIndexOf(where);
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile(source, "G.cs"));
        Assert.Contains($"`{name}` at G.cs: (0,{at})-(0,{at + where.Length}) would hold a task: a task is no object, only a method returns one "
            + "(docs/async-lowering/README.md) - `await` the call where it is made", ex.Message);
    }

    [Theory]
    [InlineData("async Task Root() { await Task.Yield(); } void F() { KernelTask.Run(this, async () => { await Task.Yield(); }); }", "async () => { await Task.Yield(); }", "this")]
    [InlineData("async Task Root() { await Task.Yield(); } static void F(W a, W b) { KernelTask.Run(a, b.Root); }", "b.Root", "a")]
    [InlineData("async Task Root() { await Task.Yield(); } void F(W a) { KernelTask.Run(a, Root); }", "Root", "a")]
    [InlineData("async Task Root() { await Task.Yield(); } void F(W b) { KernelTask.Run(this, (System.Func<Task>)b.Root); }", "(System.Func<Task>)b.Root", "this")]
    [InlineData("static async Task Root() { await Task.Yield(); } static void F(W a) { KernelTask.Run(a, O.Root); } } public class O { public static async Task Root() { await Task.Yield(); }", "O.Root", "a")]
    public void Transpile_StartOfWhatIsNoMethodOfTheObject_FailsLoud(string members, string named, string obj)
    {
        var source = "using System.Threading.Tasks; using MinuteOS; public class W { " + members + " }";
        var at = source.LastIndexOf(named);
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile(source, "G.cs"));
        Assert.Contains($"`{named}` at G.cs: (0,{at})-(0,{at + named.Length}) is not a method of `{obj}`: `KernelTask.Run` starts a method of the object "
            + "it is given as a task - name that method (`KernelTask.Run(x, x.Method)`)", ex.Message);
    }

    [Theory]
    [InlineData("static W Pick() { return null!; } static void F() { KernelTask.Run(Pick(), Pick().Root); }", "Pick()")]
    [InlineData("static W Made => null!; static void F() { KernelTask.Run(Made, Made.Root); }", "Made")]
    [InlineData("W? peer; static W Pick() { return null!; } static void F() { KernelTask.Run(Pick().peer, Pick().peer!.Root); }", "Pick().peer")]
    [InlineData("static void F(T t) { KernelTask.Run((W)t, ((W)t).Root); } } public struct T { public static explicit operator W(T t) { return null!; }", "(W)t")]
    public void Transpile_StartOnAnObjectThatRunsCode_FailsLoud(string members, string obj)
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            "using System.Threading.Tasks; using MinuteOS; public class W { async Task Root() { await Task.Yield(); } " + members + " }", "G.cs"));
        Assert.Contains($"`{obj}` at G.cs: (0,", ex.Message);
        Assert.Contains("is reached for the object and again for its method in C#, and once by the spawn: it has to be a name", ex.Message);
    }

    [Fact]
    public void Transpile_StartOnAField_IsANameOfTheObject() => _transpiler.Transpile(
        "using System.Threading.Tasks; using MinuteOS; public class W { static readonly W kept = new W(); async Task Root() { await Task.Yield(); } "
        + "W? peer; static W Pick() { return kept; } static async Task Any() { await Task.Yield(); } "
        + "static void F(W a) { KernelTask.Run(kept, kept.Root); KernelTask.Run(W.kept, W.kept.Root); KernelTask.Run(a.peer, a.peer!.Root); KernelTask.Run(Pick(), Any); } }", "G.cs");

    [Theory]
    [InlineData("public struct Q { int v; [Constexpr] public int X => v; }", "constexpr int X() const { return v; }")]
    [InlineData("public class Q { [Constexpr] public int X { get; set; } }", "constexpr void X(int value) { _prop_X = value; }")]
    [InlineData("public class Q { [Constexpr] public virtual int X { get; set; } }", "    virtual int X() const { return _prop_X; }")]
    [InlineData("public class Q { [Constexpr] public static int X { get; set; } }", "    static int X() { return _prop_X; }")]
    public void Transpile_ConstexprProperty_MarksItsAccessors(string source, string expected)
        => Assert.Contains(expected, string.Concat(_transpiler.Transpile("using MinuteOS.Attributes; " + source, "Q.cs").OutputFiles.Select(f => f.Content)));

    [Fact]
    public void Transpile_RefField_IsBoundInAConstexprConstructor() => Assert.Contains("constexpr explicit RS(int& x) : f(x)", string.Concat(_transpiler.Transpile(
        "using MinuteOS.Attributes; public ref struct RS { public ref int f; [Constexpr] public RS(ref int x) { f = ref x; } }", "G.cs").OutputFiles.Select(o => o.Content)));

    [Fact]
    public void Transpile_AStructsMembers_AreDefinedAsAClasss()
    {
        var cpp = string.Concat(_transpiler.Transpile("using System.Threading.Tasks; using MinuteOS; public struct Sv { public int v; public static int count = 3; "
            + "public int Twice { get { int t = v * 2; return t; } } public Task Nap() { return Async.DelayTicks((uint)v); } }", "G.cs").OutputFiles.Select(o => o.Content));
        Assert.Contains("int Sv::count = 3;", cpp);
        Assert.Contains("int Sv::Twice() const\n{", cpp);
        Assert.Contains("async_res_t Sv::Nap(_drState __ret, void* __retf)\n{", cpp);
    }

    [Fact]
    public void Transpile_RefRebind_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            "[ByVal] public class W { static int F(int a, int b) { ref int r = ref a; r = ref b; return r; } }", "G.cs"));
        Assert.Contains("`r = ref b` at G.cs: (0,73)-(0,82) makes a `ref` name something else, and a C++ reference names one thing for good: declare another `ref` local", ex.Message);
    }

    [Theory]
    [InlineData("static void F(W? a) { KernelTask.Run(a, a!.Root); }")]
    [InlineData("static void F(W a) { KernelTask.Run((a), a.Root); }")]
    [InlineData("static void F(object o) { KernelTask.Run((W)o, ((W)o).Root); }")]
    [InlineData("static async Task Own() { await Task.Yield(); } static void F(W a) { KernelTask.Run(a, Own); }")]
    public void Transpile_StartOfAMethodOfTheObject_IsAccepted(string member)
        => _transpiler.Transpile("using System.Threading.Tasks; using MinuteOS; public class W { async Task Root() { await Task.Yield(); } " + member + " }", "G.cs");

    [Fact]
    public void Transpile_WorkerThatIsNotAsync_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            "using MinuteOS.Attributes; [ByVal] public class W { [Worker] void Spin() { } }", "G.cs"));
        Assert.Contains("`[Worker] Spin` at G.cs: (0,66)-(0,70) is not `async`: a worker is an `async` method run on a stack of its own "
            + "(docs/workers.md) - declare it `async`, or drop the attribute", ex.Message);
    }

    [Theory]
    [InlineData("static int F() { _ = Next(); return 1; }", "(void)Next();")]
    [InlineData("static int F() { int k = (_ = Next()) + 1; return k; }", "= Next() + 1;")]
    [InlineData("static void F() { _ = n + Next(); }", "auto __t0 = n;")]
    [InlineData("static async System.Threading.Tasks.Task F() { _ = await Leaf(); }", "{ __async_res_t __r { W::Leaf(&s1, __base) };")]
    [InlineData("static async System.Threading.Tasks.Task F() { _ = await Leaf() + 1; }", "(void)__t0;")]
    public void Transpile_Discard_IsItsRightSide(string member, string emitted)
    {
        var cpp = _transpiler.Transpile("[ByVal] public class W { static int n; static int Next() { return ++n; } "
            + "static async System.Threading.Tasks.Task<int> Leaf() { await System.Threading.Tasks.Task.Yield(); return 1; } " + member + " }", "G.cs")
            .OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains(emitted, cpp);
        Assert.DoesNotContain("_ =", cpp);
    }

    [Fact]
    public void Transpile_DiscardedOut_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            "[ByVal] public class W { static void O(out int x) { x = 1; } static void F() { O(out _); } }", "G.cs"));
        Assert.Contains("`out _` at G.cs: (0,81)-(0,86) discards what the callee must still write somewhere - declare a local and pass that", ex.Message);
    }

    [Fact]
    public void Transpile_AsyncMethodOfAStruct_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            "public struct Q { public int v; public async System.Threading.Tasks.Task<int> Go() { await System.Threading.Tasks.Task.Yield(); return v; } }", "G.cs"));
        Assert.Contains("`async Go` at G.cs: (0,78)-(0,80) is a method of a struct: C# runs it on a copy it keeps", ex.Message);
    }

    [Fact]
    public void Transpile_AsyncVoid_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            "[ByVal] public class W { async void V() { await System.Threading.Tasks.Task.Yield(); } }", "G.cs"));
        Assert.Contains("`async void V` at G.cs: (0,36)-(0,37) can be neither awaited nor started as a task - declare it `async Task`", ex.Message);
    }

    [Theory]
    [InlineData("static async Task<int> F() { return await Leaf(1) + await Leaf(2); }")]
    [InlineData("static Task<int> F() { return Leaf(1); }")]
    [InlineData("static Task<int> F() => Leaf(1);")]
    [InlineData("static Task F(bool c) { if (c) return MinuteOS.Async.DelayTicks(5); return Leaf(1); }")]
    [InlineData("void F() { KernelTask.Run(this, Root); } async Task Root() { await Leaf(1); }")]
    public void Transpile_TaskAwaitedForwardedOrStarted_IsAccepted(string member)
        => _transpiler.Transpile("using System.Threading.Tasks; using MinuteOS; [ByVal] public class W { "
            + "static async Task<int> Leaf(int a) { await Task.Yield(); return a; } " + member + " }", "G.cs");

    [Fact]
    public void Transpile_StaticConstructor_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            [ByVal] public class G { static int seed; static G() { seed = 3; } }
            """, "G.cs"));
        Assert.Contains("static constructor", ex.Message);
        Assert.Contains("[Init]", ex.Message);
    }

    [Theory]
    [InlineData("n = Pin(default(S), n);", "n = Pin({}, n);")]
    [InlineData("n = Pin(default, n);", "n = Pin({}, n);")]
    [InlineData("n = Id(Pin(default(S), n));", "= Pin({}, n);")]
    [InlineData("int k = 1; n = Pin(new(), k);", "n = Pin({}, k);")]
    [InlineData("int k = 1; n = Id(Pin(new(), k));", "= Pin({}, k);")]
    public void Transpile_DefaultValue_ForAPinnedParameter_IsNotCast(string statement, string emitted)
    {
        var result = _transpiler.Transpile($$"""
            using MinuteOS.Attributes;
            public struct S { public int a; }
            [ByVal] public class W
            {
                static int n;
                static int Pin([CppType("S")] S s, int x) { return x; }
                static int Id(int x) { return x; }
                static void M() { {{statement}} }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains(emitted, cpp);
    }

    private const string DefaultWorld = """
        public struct S { public int a; }
        public struct C { public int v; }
        public struct K { public int v; public K(int v) { this.v = v; } public static implicit operator K(C c) => new K(c.v + 273); }
        [ByVal] public class W
        {
            static int n;
            static W? peer;
            int f;
            static int Weigh(S s, int x) { return s.a + x; }
            static W ByValue() { return default; }
            static W? ByPointer() => default!;
            static int Given(int a = default, W? w = default) { return a; }

        """;

    [Theory]
    [InlineData("return default(int) + n;", "return (int){} + n;")]
    [InlineData("return n > 0 ? default : n;", "return n > 0 ? (int){} : n;")]
    [InlineData("return peer == default ? 1 : 2;", "return peer == (void*){} ? 1 : 2;")]
    [InlineData("var s = default(S); return s.a;", "auto s = (S){};")]
    [InlineData("if (default(bool)) return 1; return 2;", "if ((bool){})")]
    [InlineData("switch (n) { case default(int): return 1; } return 2;", "case (int){}:")]
    [InlineData("return (n > 0 ? new() : default(S)).a;", "return (n > 0 ? (S){} : (S){}).a;")]
    [InlineData("W gone = n > 0 ? default : new W(); return gone.f;", "W gone = n > 0 ? (W){} : W();")]
    [InlineData("peer = n > 0 ? default : peer; return 1;", "peer = n > 0 ? (W*){} : peer;")]
    [InlineData("return default(W?) == peer ? 1 : 0;", "(W*){} == peer")]
    [InlineData("return (default(W?))! == peer ? 1 : 0;", "(W*){} == peer")]
    [InlineData("C c = default; return (n > 0 ? default(C) : c).v;", "(n > 0 ? (C){} : c).v")]
    public void Transpile_DefaultValue_WhereNothingInitializes_SaysItsType(string statements, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile(
            DefaultWorld + "static int M() { " + statements + " }\n}", "W.cs").OutputFiles.Select(f => f.Content)));

    [Theory]
    [InlineData("W gone = default; return gone.f;", "W gone = {};")]
    [InlineData("W? none = (default)!; return none == peer ? 1 : 0;", "W* none = {};")]
    [InlineData("S s = new(); return s.a;", "S s = {};")]
    [InlineData("peer = default; return 1;", "peer = {};")]
    [InlineData("return Weigh(default, n);", "return Weigh({}, n);")]
    [InlineData("return (int)default;", "return (int){};")]
    [InlineData("return 1;", "static W ByValue() { return {}; }")]
    [InlineData("return 2;", "static W* ByPointer() { return {}; }")]
    [InlineData("return 3;", "static int Given(int a = {}, W* w = {})")]
    public void Transpile_DefaultValue_WhereCppInitializes_IsBraces(string statements, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile(
            DefaultWorld + "static int M() { " + statements + " }\n}", "W.cs").OutputFiles.Select(f => f.Content)));

    [Theory]
    [InlineData("return x >>> 2;")]
    [InlineData("x >>>= 2; return x;")]
    [InlineData("return a[^1];")]
    public void Transpile_OperatorCppLacks_FailsLoud(string statements)
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            "[ByVal] public class W { static int F(int x, int[] a) { " + statements + " } }", "W.cs"));
        Assert.Contains("C++ has no such operator", ex.Message);
    }

    [Fact]
    public void Transpile_SignOverTheSameSign_IsNotAStep()
    {
        var header = _transpiler.Transpile("""
            [ByVal] public class W { static int F(int x) { return - -x; } }
            """, "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("return -(-x);", header);
    }

    [Theory]
    [InlineData("static void M() { n = Sum([1, 2], 3); }", "`[1, 2]`")]
    [InlineData("static void M() { n = Sum(new[] { 1, n }, Next()); }", "`new[] { 1, n }`")]
    [InlineData("static void M() { n = Sum((ReadOnlySpan<int>)[1, 2], 3); }", "`[1, 2]`")]
    [InlineData("static void M() { int[] a = { 1, 2 }; n = a[0]; }", "`{ 1, 2 }`")]
    [InlineData("static void M() { n = (new int[] { 1, 2 })[0]; }", "`new int[] { 1, 2 }`")]
    [InlineData("static void M() { n = new W([1, 2]).v; }", "`[1, 2]`")]
    [InlineData("static void M() { n = Kept([0, 2], 3); }", "`[0, 2]`")]
    [InlineData("static void M() { n = Spanned([0, 2]); }", "`[0, 2]`")]
    [InlineData("static readonly int[][] jagged = { new[] { 1 } };", "`{ new[] { 1 } }`")]
    [InlineData("static readonly int[,] grid = { { 1, 2 } };", "`{ { 1, 2 } }`")]
    public void Transpile_ListOfValues_FailsLoudWhereNothingStoresIt(string member, string list)
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile($$"""
            using System;
            using MinuteOS.Attributes;
            [ByVal] public class W
            {
                static int n;
                int v;
                W(int[] a) { v = 1; }
                static int Next() { return ++n; }
                static int Sum(ReadOnlySpan<int> a, int b) { return b; }
                [ExternC] static int Kept(ReadOnlySpan<int> a, int b) { return b; }
                [CppName("spanned")] static int Spanned(ReadOnlySpan<int> a) => 0;
                {{member}}
            }
            """, "W.cs"));
        Assert.Contains(list + " at W.cs: (", ex.Message);
        Assert.Contains("a list of values is an array C# makes, which has no storage here", ex.Message);
    }

    [Theory]
    [InlineData("n = Sum([], 3);", "n = Sum({}, 3);")]
    [InlineData("n = Sum([], Next());", "n = Sum({}, __t0);")]
    [InlineData("n = Sum(new int[] { }, 3);", "n = Sum({}, 3);")]
    [InlineData("n = Sum(n > 0 ? [] : none, 3);", "n = Sum(n > 0 ? (ReadOnlySpan<int>){} : none(), 3);")]
    [InlineData("n = Take([0, 2, 7], 3);", "n = take({ 0, 2, 7 }, 3);")]
    [InlineData("n = Take(([0, 2, 7])!, 3);", "n = take({ 0, 2, 7 }, 3);")]
    [InlineData("n = Take(new byte[] { 1, 2 }, Next());", "n = take({ 1, 2 }, Next());")]
    [InlineData("n = Take([], 3);", "n = take({  }, 3);")]
    [InlineData("n = Nest([[1, 2], []]);", "n = nest({ { 1, 2 }, {  } });")]
    [InlineData("held.request = [1, 2];", "held->request = { 1, 2 };")]
    [InlineData("held.Request = [1, 2];", "held->Request({ 1, 2 });")]
    [InlineData("pair = new byte[] { 1, 2 };", "pair = { 1, 2 };")]
    [InlineData("n = Shape<Hold>(held, 1);", "return t->Take(1, k);")]
    [InlineData("n = new W([]).v;", "n = W((Span<int>){}).v;")]
    [InlineData("n = Print(\"x\", 1, n);", "n = printf(\"x\", 1, n);")]
    [InlineData("n = Print(\"x\");", "n = printf(\"x\");")]
    [InlineData("n = tab[1] + sized[0] + made[0] + wrapped[0];",
        "int W::tab[] = { 1, 2 };\n\nint W::sized[] = { 3 };\n\nint W::made[] = { 4, 5 };\n\nint W::wrapped[] = { 6 };")]
    public void Transpile_ListOfValues_IsBracesWhereCppSaysWhatTheyMean(string statement, string emitted)
    {
        var unit = _transpiler.Transpile($$"""
            using System;
            using MinuteOS.Attributes;
            [CppName("Hold")] public class Hold : IShape { public byte[] request; public extern byte[] Request { get; set; } public extern int Take(params int[] r); }
            [CppName("Pair")] public struct Pair { public static extern implicit operator Pair(byte[] of); }
            [Structural] public interface IShape { int Take(params int[] r); }
            [ByVal] public class W
            {
                static int n;
                int v;
                W(int[] a) { v = 1; }
                W(int a, int b) { v = 2; }
                static Hold? held;
                static Pair pair;
                [CppName("gq")] static byte[] Named { get; set; } = [1, 2];
                static int Shape<T>(T? t, int k) where T : class, IShape { return t.Take(1, k); }
                static ReadOnlySpan<int> none => default;
                static readonly int[] tab = [1, 2];
                static readonly int[] sized = { 3 };
                static readonly int[] made = new int[] { 4, 5 };
                static readonly int[] wrapped = (new[] { 6 })!;
                static int Next() { return ++n; }
                static int Sum(ReadOnlySpan<int> a, int b) { return b; }
                [CppName("take")] static int Take(byte[] request, int b) => 0;
                [CppName("nest")] static int Nest(byte[][] request) => Many(1, 2);
                [CppName("printf")] static int Print([CppType("const char*")] string format, params int[] values) => 0;
                static int Many(params int[] a) { return 0; }
                static void M() { {{statement}} }
            }
            """, "W.cs").OutputFiles.Select(f => f.Content).Aggregate(string.Concat);
        Assert.Contains(emitted, unit);
    }

    [Theory]
    [InlineData("static void M() { n = Many(1, 2); }", "`Many(1, 2)`")]
    [InlineData("static void M() { n = Many(); }", "`Many()`")]
    [InlineData("static void M() { n = Spanned(1); }", "`Spanned(1)`")]
    [InlineData("public class D : W { public D() { } }", "`public D() { }`")]
    public void Transpile_ParamsGivenItsElements_FailsLoud(string member, string call)
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile($$"""
            using System;
            public class W
            {
                static int n;
                int v;
                public W(params int[] a) { v = 1; }
                static int Many(params int[] a) { return 0; }
                static int Spanned(params ReadOnlySpan<int> a) { return 0; }
                {{member}}
            }
            """, "W.cs"));
        Assert.Contains(call + " at W.cs: (", ex.Message);
        Assert.Contains("gives a `params` parameter its elements one by one", ex.Message);
    }

    [Fact]
    public void Transpile_StackAllocWithItsElements_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            public unsafe class W { static int M() { int* a = stackalloc int[2] { 1, 2 }; return a[0]; } }
            """, "W.cs"));
        Assert.Contains("`{ 1, 2 }` at W.cs: (", ex.Message);
        Assert.Contains("the local array is declared without its elements", ex.Message);
    }

    [Theory]
    [InlineData("return Take([0, 2, 7], await Leaf(x));", "`[0, 2, 7]`")]
    [InlineData("return Take([], await Leaf(x));", "`[]`")]
    public void Transpile_ListAheadOfAnAwait_FailsLoud(string statement, string list)
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile($$"""
            using System.Threading.Tasks;
            using MinuteOS.Attributes;
            public class W
            {
                [CppName("take")] static int Take(byte[] request, int b) => 0;
                static async Task<int> Leaf(int x) { await Task.Yield(); return x; }
                static async Task<int> M(int x) { {{statement}} }
            }
            """, "W.cs"));
        Assert.Contains(list + " at W.cs: (", ex.Message);
        Assert.Contains("is evaluated ahead of an await, and a list of values has no storage to wait in", ex.Message);
    }

    [Fact]
    public void Transpile_EmptyListAheadOfAnAwait_WaitsAsWhatTakesIt()
    {
        var unit = _transpiler.Transpile("""
            using System;
            using System.Threading.Tasks;
            public class W
            {
                static int Sum(ReadOnlySpan<int> a, int b) { return b; }
                static async Task<int> Leaf(int x) { await Task.Yield(); return x; }
                static async Task<int> M(int x) { return Sum([], await Leaf(x)); }
            }
            """, "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("ReadOnlySpan<int> __x0;", unit);
        Assert.Contains("f.__x0 = {};", unit);
    }

    [Theory]
    // C# takes the count modulo the width of what it shifts
    [InlineData("static int M(int x, int c) { return x << c; }", "return x << (c & 31);")]
    [InlineData("static long M(long x, int c) { return x >> c; }", "return x >> (c & 63);")]
    [InlineData("static int M(byte x, int c) { return x << c; }", "return x << (c & 31);")]
    [InlineData("static void M(int x, int c) { x <<= c; }", "x <<= c & 31;")]
    // a constant count is its remainder, written out only where it differs
    [InlineData("static uint M(uint x) { return x << 3 | x >> 35; }", "return (x << 3) | (x >> 3);")]
    [InlineData("static long M(long x) { return x << 40 | x >> 70; }", "return (x << 40) | (x >> 6);")]
    // a named count past the width keeps its name
    [InlineData("const int K = 40; static int M(int x) { return x << K; }", "return x << (K & 31);")]
    // a compound store shifts what its target converts to
    [InlineData("static void M(Wide w, int c) { w <<= c; }", "w <<= c & 63;")]
    [InlineData("static void M(Wide w, int c) { w >>= 40; }", "w >>= 40;")]
    // C++17 has no constant for a negative shifted left
    [InlineData("const int K = -1 << 3; static long M() { return K + (-1L << 40); }", "static constexpr int K = (-8);")]
    [InlineData("static long M(int x) { return -1L << 40; }", "return (-1099511627776LL);")]
    public void Transpile_ShiftCount_IsMaskedAsCSharpMasksIt(string member, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile("""
            using MinuteOS.Attributes;
            [CppName("int64_t")] public struct Wide { public static implicit operator long(Wide v) => 0; public static implicit operator Wide(long v) => default; }
            [ByVal] public class C {
            """ + member + " }", "C.cs").OutputFiles.Select(f => f.Content)));

    [Theory]
    // an `int` beside a `uint` is a `long` in C#, where C++ would make both unsigned: one operand says so
    [InlineData("static long M(int a, uint b) { return a + b; }", "return (int64_t)a + b;")]
    [InlineData("static bool M(int a, uint b) { return a < b; }", "return (int64_t)a < b;")]
    [InlineData("static long M(uint b) { return -b; }", "return -(int64_t)b;")]
    [InlineData("static long M(uint b) { return b + (-1); }", "return (int64_t)b + -1;")]
    [InlineData("static long M(int a, uint b) { long r = a + b + Next(); return r; }", "auto&& __t0 = (int64_t)a + b;")]
    [InlineData("static async Task<int> M(int x) { uint u = 1; long w = x + u + await Leaf(x); return (int)w; }", "auto&& __t0 = (int64_t)f._x___x1 + u;")]
    // both arms of a conditional go to the type its target names
    [InlineData("static long M(int a, uint b, bool c) { return c ? a : b; }", "return c ? (int64_t)a : b;")]
    [InlineData("static double M(int a, uint b, bool c) { return c ? a : b; }", "return c ? (double)a : b;")]
    [InlineData("static long M(int a, uint b, bool c) { long r = (c ? a : b) + Next(); return r; }", "(c ? (int64_t)a : b) + __t2;")]
    [InlineData("static long M(uint b, bool c) { long r = c ? Next() + Next() : b; return r; }", "auto&& __t4 = (int64_t)__t3;")]
    [InlineData("static long M(uint b) { return -(b + 1); }", "return -(int64_t)(b + 1);")]
    // in a frame the choice waits as the type it was made in
    [InlineData("static async Task<int> M(int x, bool c) { uint u = 1; long w = c ? await Leaf(x) : u; return (int)w; }", "int64_t __x0;")]
    // where C++ promotes as C# does, nothing is said
    [InlineData("static long M(int a, long l) { return a + l; }", "return a + l;")]
    [InlineData("static int M(short s, ushort t) { return s + t; }", "return s + t;")]
    [InlineData("static uint M(uint b) { return b - 1; }", "return b - 1;")]
    [InlineData("static long M(int a, long l, bool c) { return c ? a : l; }", "return c ? a : l;")]
    // a decimal literal past `int` is a `uint`
    [InlineData("static long M() { var x = 2147483648; return x + x; }", "auto x = 2147483648u;")]
    [InlineData("static long M() { var y = 0b1000_0000_0000_0000_0000_0000_0000_0000; return y - (2147483649); }", "auto y = 0b10000000000000000000000000000000;")]
    [InlineData("static long M() { var y = 0b1000_0000_0000_0000_0000_0000_0000_0000; return y - (2147483649); }", "auto&& __t0 = y - 2147483649u;")]
    // negated, a literal one past the largest `int` or `long` is the smallest, which C++ has no literal for
    [InlineData("static long M() { var x = -2147483648; return x + -0x80000000 + -9223372036854775808; }", "auto x = (-2147483647 - 1);")]
    [InlineData("static long M() { var x = -2147483648; return x + -0x80000000 + -9223372036854775808; }", "auto&& __t1 = __t0 + (-9223372036854775807LL - 1);")]
    [InlineData("static long M() { return -2147483649 + -(2147483648); }", "return -(int64_t)2147483649u + -(int64_t)2147483648u;")]
    [InlineData("static long M() { var x = 0x80000000; var y = 4294967296; return x + y; }", "auto x = 0x80000000;")]
    public void Transpile_NumericConversion_IsToldWhereCppWouldMakeAnother(string member, string emitted)
        => Assert.Contains(emitted, _transpiler.Transpile($$"""
            using System.Threading.Tasks;
            public class W
            {
                static int n;
                static int Next() { return ++n; }
                static async Task<int> Leaf(int x) { await Task.Yield(); return x; }
                {{member}}
            }
            """, "W.cs").OutputFiles.Select(f => f.Content).Aggregate(string.Concat));

    [Theory]
    [InlineData("static int M() { return Sum(tbl) + All(tbl); }", "auto&& __t0 = Sum(Span<int>(tbl, 3));")]
    [InlineData("static int M() { return Sum(tbl) + All(tbl); }", "auto&& __t1 = All(Span<int>(tbl, 3));")]
    [InlineData("static int M() { ReadOnlySpan<int> a = tbl; var b = tbl!; return a[0] + b[1]; }", "ReadOnlySpan<int> a = Span<int>(tbl, 3);")]
    [InlineData("static int M() { ReadOnlySpan<int> a = tbl; var b = tbl!; return a[0] + b[1]; }", "auto b = Span<int>(tbl, 3);")]
    // constant storage is only ever read
    [InlineData("static int M() { return Sum(fixedTbl) + fixedTbl.Length; }", "auto&& __t0 = Sum(ReadOnlySpan<int>(fixedTbl, 2));")]
    [InlineData("static int M() { return Sum(fixedTbl) + fixedTbl.Length; }", "auto&& __t1 = __t0 + 2;")]
    // indexed, measured or walked it is the C array, and a native parameter takes it as its declaration reads it
    [InlineData("static int M() { int k = tbl[1]; foreach (var x in tbl) k += x; return k; }", "for (auto x : tbl)")]
    [InlineData("static int M() { return Native(tbl, tbl.Length); }", "return native_sum(tbl, 3);")]
    [InlineData("static int M() { return Sum(W.tbl) + W.wrapped.Length + made.Length + brackets.Length; }", "auto&& __t0 = Sum(Span<int>(W::tbl, 3));")]
    [InlineData("static int M() { return Sum(W.tbl) + W.wrapped.Length + made.Length + brackets.Length; }", "auto&& __t1 = __t0 + 2;")]
    [InlineData("static int M() { return Sum(W.tbl) + W.wrapped.Length + made.Length + brackets.Length; }", "auto&& __t2 = __t1 + 4;")]
    [InlineData("static int M() { return Sum(W.tbl) + W.wrapped.Length + made.Length + brackets.Length; }", "auto&& __t3 = __t2 + 1;")]
    [InlineData("static int M() { return Native(tbl!, 3) + Native((tbl), 3); }", "auto&& __t1 = __t0 + native_sum(tbl, 3);")]
    [InlineData("static int M(bool c) { return Sum(c ? tbl : wrapped) + tbl.Head(); }", "Sum(c ? Span<int>(tbl, 3) : Span<int>(wrapped, 2))")]
    [InlineData("static int M(bool c) { return Sum(c ? tbl : wrapped) + tbl.Head(); }", "Ext::Head(Span<int>(tbl, 3))")]
    // an array's length, and a string's, is an `int` in C# and a `size_t` on the span
    [InlineData("static bool M(int[] a, string s, int x) { return a.Length - x < 0 || s.Length - x < 0; }", "(int)a.Length() - x < 0 || (int)s.Length() - x < 0")]
    [InlineData("static bool M(int x) { return x - sizeof(int) < 0; }", "return x - (int)sizeof(int) < 0;")]
    public void Transpile_TableTakenAsAValue_IsTheSpanOfItsElements(string member, string emitted)
        => Assert.Contains(emitted, _transpiler.Transpile($$"""
            using System;
            using MinuteOS.Attributes;
            public class W
            {
                static readonly int[] tbl = { 1, 2, 3 };
                static readonly int[] wrapped = (new int[] { 1, 2 })!;
                static readonly int[] made = new[] { 1, 2, 3, 4 };
                static readonly int[] brackets = [1];
                [Constexpr] static readonly int[] fixedTbl = { 1, 2 };
                static int Sum(ReadOnlySpan<int> a) { return a[0]; }
                static int All(int[] a) { return a.Length; }
                [CppName("native_sum")] static int Native(int[] a, int n) => 0;
                {{member}}
            }
            public static class Ext { public static int Head(this int[] a) { return a[0]; } }
            """, "W.cs").OutputFiles.Select(f => f.Content).Aggregate(string.Concat));

    [Fact]
    public void Transpile_ConstantTableHandedToWhatCouldWriteIt_FailsLoud()
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            using MinuteOS.Attributes;
            public class W { [Constexpr] static readonly int[] fixedTbl = { 1, 2 }; static int All(int[] a) { return a[0]; } static int M() { return All(fixedTbl); } }
            """, "W.cs"));
        Assert.Contains("`fixedTbl` at W.cs: (", ex.Message);
        Assert.Contains("is a `[Constexpr]` table, constant storage, handed to what could write it", ex.Message);
    }

    [Theory]
    [InlineData("static int M(int x) { return Three(a: x, b: 2) + Three(x, b: Next(), c: 4); }", "auto&& __t0 = Three(x, 2);", "Three(x, __t1, 4)")]
    [InlineData("static async Task<int> M(int x) { return Three(a: x, b: 2, c: await Leaf(x)) + Three(x, await Leaf(x)); }",
        "f.__x3 = W::Three(f.___x0___x4, f.__x1, f.__x2);", "auto&& __t0 = W::Three(f.___x0___x4, f._x___x5);")]
    public void Transpile_NamedAndOptionalArguments_StandWhereTheirParametersDo(string member, string first, string second)
    {
        var unit = _transpiler.Transpile($$"""
            using System.Threading.Tasks;
            public class W
            {
                static int n;
                static int Next() { return ++n; }
                static int Three(int a, int b, int c = 3) { return a + b + c; }
                static async Task<int> Leaf(int x) { await Task.Yield(); return x; }
                {{member}}
            }
            """, "W.cs").OutputFiles.Select(f => f.Content).Aggregate(string.Concat);
        Assert.Contains(first, unit);
        Assert.Contains(second, unit);
    }

    [Theory]
    [InlineData("return (n + 1) * (2);", "return (n + 1) * 2;")]
    [InlineData("return (int)(-n) + (a).v;", "return (int)-n + a->v;")]
    [InlineData("return (c) ? (n) : (1);", "return c ? n : 1;")]
    [InlineData("return Pin((reg), (n));", "return Pin((uint8_t)reg, n);")]
    [InlineData("return ((c ? a : b) ?? a).v;", "return ((c ? a : b) ?: a)->v;")]
    [InlineData("return (int)(a ?? b).v;", "return (int)(a ?: b)->v;")]
    // an assignment as a whole condition keeps a pair of its own
    [InlineData("bool d = false; while (d = c) { c = false; } return d ? 1 : 0;", "while ((d = c))")]
    [InlineData("bool d = false; if ((d = c)) { return 1; } return d ? 1 : 0;", "if ((d = c))")]
    // a macro would end its argument at a template's comma; a string's or a list's is no end
    [InlineData("Check(Pick<int, uint>(n, 1u) == 0); return 0;", "ASSERT((Pick<int, unsigned>(n, 1u) == 0));")]
    [InlineData("Say(\"a, b\"); return 0;", "SAY(\"a, b\");")]
    [InlineData("return ((n)) - (n - 1);", "return n - (n - 1);")]
    [InlineData("return (c ? a : b).v;", "return (c ? a : b)->v;")]
    [InlineData("return (a ?? b).v;", "return (a ?: b)->v;")]
    [InlineData("return (a ?? b ?? a).v;", "return (a ?: b ?: a)->v;")]
    [InlineData("return (a ?? b) == a ? 1 : 2;", "return (a ?: b) == a ? 1 : 2;")]
    [InlineData("a.P += c ? 1 : 2; return 0;", "a->P(a->P() + (c ? 1 : 2));")]
    [InlineData("int x = 0; n = (x = 5) + Next(); return x;", "= (x = 5) + __t0;")]
    [InlineData("return sizeof(int) * n;", "return (int)sizeof(int) * n;")]
    // a register view built from its fields is their `|`
    [InlineData("return Pin(new Bits { Lo = 1, Hi = 2 }, 3);",
        "Pin((uint8_t)(((1 << REG_Lo_Pos) & REG_Lo_Msk) | ((2 << REG_Hi_Pos) & REG_Hi_Msk)), 3)")]
    [InlineData("return Pin(new Bits(), 3);", "Pin((uint8_t)0, 3)")]
    // a compound property write puts its value under the operator
    [InlineData("for (int i = 0; i < 1; i++, a.P -= n - 1) { } return 0;", "a->P(a->P() - (n - 1))")]
    [InlineData("for (int i = 0; i < 1; i++, a.U *= reg.Lo) { } return 0;", "a->U(a->U() * ((reg & REG_Lo_Msk) >> REG_Lo_Pos))")]
    public void Transpile_OperandsKeepTheirGrouping(string statements, string emitted)
    {
        var result = _transpiler.Transpile($$"""
            using MinuteOS.Attributes;
            [ByVal] public class Item { public int v; public int P { get { return v; } set { v = value; } } public uint U { get { return 0; } set { } } }
            [RegisterFields("REG")] public struct Bits { public uint Lo { get; set; } public uint Hi { get; set; } }
            [ByVal] public class W
            {
                static Bits reg;
                static int n;
                static int Next() { return ++n; }
                static int Pin([CppType("uint8_t")] Bits s, int x) { return x; }
                static T Pick<T, U>(T a, U b) { return a; }
                [CppName("ASSERT")] static void Check(bool b) { }
                [CppName("SAY")] static void Say([CppType("const char*")] string s) { }
                static unsafe int M(bool c, Item? a, Item? b) { {{statements}} }
            }
            """, "W.cs");
        var text = string.Concat(result.OutputFiles.Select(f => f.Content));
        Assert.Contains(emitted, text);
    }

    [Fact]
    public void Transpile_NativeNamedMember_ThroughACSharpPointer_UsesArrow()
    {
        var result = _transpiler.Transpile("""
            using MinuteOS.Attributes;
            public struct Reg { [CppName("fld")] public uint Fld; }
            public static unsafe class W { public static uint Read(Reg* p) { return p->Fld; } }
            """, "W.cs");
        Assert.Contains("return p->fld;", string.Concat(result.OutputFiles.Select(f => f.Content)));
    }

    [Fact]
    public void Transpile_AutoProperty_DeclaresDistinctBackingField()
    {
        var result = _transpiler.Transpile("""
            namespace kernel
            {
                [ByVal] public class Gauge
                {
                    public uint Level { get; set; }
                    public int Offset { get; } = 5;
                    private uint _level;   // must not collide with Level's backing field
                }
            }
            """, "Gauge.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        // The backing field is declared (previously it was referenced but never declared)
        // with a distinctive name that does not collide with idiomatic _camelCase fields.
        Assert.Contains("unsigned _prop_Level;", header);
        Assert.Contains("int _prop_Offset = 5;", header);   // initializer preserved
        Assert.Contains("unsigned Level() const { return _prop_Level; }", header);
        Assert.Contains("void Level(unsigned value) { _prop_Level = value; }", header);
        Assert.Contains("unsigned _level;", header);          // explicit field survives, distinct
    }

    [Fact]
    public void Transpile_ConstructorThatTakesAnything_ConvertsNothingByItself()
    {
        var header = _transpiler.Transpile("""
            [ByVal] public class Box
            {
                public int v;
                public Box() { v = 0; }
                public Box(bool on) { v = on ? 1 : 0; }
                public Box(int a, int b) { v = a + b; }
            }
            [ByVal] public class Opt { public int v; public Opt(bool on = false) { v = on ? 1 : 0; } }
            [ByVal] public class Some { public int v; public Some(bool on, int n = 0) { v = n; } }
            """, "Box.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;

        // a `Box*` is a `bool` to C++, and `{1, 2}` a `Box`
        Assert.Contains("    explicit Box(bool on);", header);
        Assert.Contains("    explicit Box(int a, int b);", header);
        Assert.Contains("    explicit Some(bool on, int n = 0);", header);
        Assert.Contains("    Box();", header);
        // `{}` is an object where one is declared, by a default that converts nothing
        Assert.Contains("    Opt() : Opt(ctor__bool()) { }", header);
        Assert.Contains("    explicit Opt(ctor__bool, bool on = false);", header);
    }

    [Fact]
    public void Transpile_ConstexprField_AndExplicitCtor()
    {
        var result = _transpiler.Transpile("""
            namespace kernel
            {
                public struct InfiniteTimeout { [Constexpr] public InfiniteTimeout() { } }
                [ByVal] public class Timeout
                {
                    private uint value;
                    [Constexpr] public Timeout(InfiniteTimeout infinite) { value = 0; }
                    [Constexpr] public static readonly InfiniteTimeout Infinite = new InfiniteTimeout();
                }
            }
            """, "Timeout.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        // [Constexpr] on a non-primitive static field -> a static constexpr token.
        Assert.Contains("static constexpr ::kernel::InfiniteTimeout Infinite = ::kernel::InfiniteTimeout();", header);
        // C# has no conversion here, so C++ gets none either.
        Assert.Contains("constexpr explicit Timeout(::kernel::InfiniteTimeout infinite) : value(0)", header);
    }

    [Fact]
    public void Transpile_TaskReturningForwarder_ForwardsFrameless()
    {
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            namespace kernel;
            [ByVal] public class Device
            {
                public async Task<int> ReadImpl(int reg) { return reg; }
                public Task<int> Read(int reg) => ReadImpl(reg);       // not async - forwards
                public Task Poll(int a) { return ReadImpl(a); }        // not async - forwards
                public Task<int> Zero() => Task.FromResult(0);         // completed-task factory
            }
            """, "Device.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // A bare Task-returning method gets the async ABI and forwards frameless: the
        // caller frame is passed straight through to the awaited child.
        Assert.Contains("async_res_t Read(_drState __ret, void* __retf, int reg);", header);
        Assert.DoesNotContain("/* async */", header);
        Assert.Contains("return ReadImpl(__ret, __retf, reg);", cpp);
        Assert.Contains("return ReadImpl(__ret, __retf, a);", cpp);
        Assert.Contains("return _ASYNC_RES((intptr_t)(0), AsyncResult::Complete);", cpp);   // Task.FromResult
        Assert.DoesNotContain("_Read_body", header);   // frameless: no state machine
    }

    [Fact]
    public void Transpile_AwaitAsyncOnceNative_CallsWithOwnFrameAndNeverRecalls()
    {
        // An async_once native (AsyncFrame& ABI) is marked [AsyncOnce] by the
        // reference generator; the metadata attribute drives the lowering.
        var dll = CompileStub("hw1", """
            using System.Threading.Tasks;
            namespace MinuteOS.Attributes { [System.AttributeUsage(System.AttributeTargets.Method)] public sealed class AsyncOnceAttribute : System.Attribute { } }
            namespace hw { public class Radio {
                [MinuteOS.Attributes.AsyncOnce] public Task<int> WaitReady(int mask) => default!;
            } }
            """);
        var options = new TranspilerOptions();
        options.ReferencePaths.Add(dll);
        var result = new TranspilerDriver(options).Transpile("""
            using System.Threading.Tasks;
            namespace app;
            [ByVal] public class Driver
            {
                private hw.Radio radio;
                public async Task<int> Use() { int v = await radio.WaitReady(0xFF); return v; }
                public Task<int> Fwd() => radio.WaitReady(1);   // frameless caller passthrough
            }
            """, "Driver.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // A frameless intrinsic call (the wait goes straight to the TCB); we register
        // as the suspension leaf, and on resume the outcome arrives in __in - the
        // once function is never re-called.
        Assert.Contains("radio.WaitReady(0xFF)", cpp);
        Assert.Matches(@"return _drSuspend\(&s\d+, __base, __r\.p\);", cpp);
        Assert.Contains("f.v = (int)_ASYNC_RES_VALUE(__in);", cpp);
        // A bare Task forwarder to an async_once has no frame: its linkage is the resume.
        Assert.Contains("return _drSuspend(__ret, __retf, radio.WaitReady(1));", cpp);
    }

    [Fact]
    public void Transpile_ForwardToNativeAsync_IsFramed()
    {
        // A "native" async child that lives in metadata (a reference assembly), so it is
        // not transpiled - forwarding to it needs a frame for the callee slot.
        var dll = CompileStub("hw", """
            using System.Threading.Tasks;
            namespace hw { public class Radio { public async Task<int> ReadAsync(int reg) => reg; } }
            """);
        var options = new TranspilerOptions();
        options.ReferencePaths.Add(dll);
        var ex = Assert.Throws<TranspileException>(() => new TranspilerDriver(options).Transpile("""
            using System.Threading.Tasks;
            namespace dev;
            [ByVal] public class Device
            {
                private hw.Radio radio;
                public Task<int> Read(int reg) => radio.ReadAsync(reg);   // forward to native
            }
            """, "Device.cs"));
        // v2 has no native async ABI: a metadata (non-transpiled, non-intrinsic)
        // awaitable is a hole in the whole program - rejected loudly.
        Assert.Contains("native async ABI", ex.Message);
    }

    // Compiles a source string to a temp assembly so tests can reference a "native"
    // (metadata) type that the transpiler will not itself transpile.
    private static string CompileStub(string name, string source)
    {
        var comp = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(name + System.Guid.NewGuid().ToString("N"),
            new[] { Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source) },
            MinuteOS.Transpiler.ReferenceResolver.Resolve(null),
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), comp.AssemblyName + ".dll");
        using (var fs = System.IO.File.Create(path))
        {
            var res = comp.Emit(fs);
            Assert.True(res.Success, string.Join("\n", res.Diagnostics));
        }
        return path;
    }

    [Fact]
    public void Transpile_NoSuspendAsync_IsFrameless()
    {
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            namespace kernel;
            [ByVal] public class Foo
            {
                public async Task<int> Echo(int x) { return x; }
            }
            """, "Foo.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // No await -> no frame, no state machine, no step thunk: the entry returns inline.
        Assert.Contains("async_res_t Echo(_drState __ret, void* __retf, int x);", header);
        Assert.DoesNotContain("_Echo_body", header);
        Assert.DoesNotContain("_Echo_step", header);
        Assert.Contains("return _ASYNC_RES((intptr_t)(x), AsyncResult::Complete);", cpp);
        Assert.DoesNotContain("MemPoolGet", cpp);
    }

    [Fact]
    public void Transpile_TailSuspendAsync_IsFrameless()
    {
        var main = new SourceFile("Timer.cs", """
            using System.Threading.Tasks;
            using static MinuteOS.Async;
            namespace kernel;
            [ByVal] public class Timer
            {
                private uint t;
                public uint NextTime() { t += 1; return t; }
                public async Task Next() { await DelayUntil(NextTime()); }
            }
            """);
        var result = new TranspilerDriver(new TranspilerOptions()).Transpile(new[] { main });

        var header = result[0].OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result[0].OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // A single tail suspend-intrinsic await needs no frame: nothing runs after
        // it, so the method's linkage is the resume it registers.
        Assert.DoesNotContain("_Next_body", header);
        Assert.Contains("async_res_t Timer::Next(_drState __ret, void* __retf)", cpp);
        Assert.Contains("return _drSuspend(__ret, __retf, _ASYNC_RES(::Timeout::__raw_value(::Timeout::Absolute(NextTime())), AsyncResult::Delay));", cpp);
    }

    [Fact]
    public void Transpile_CppName_MapsMembersAndTypesToNativeNames()
    {
        var deps = new SourceFile("Deps.cs", """
            namespace kernel;
            [CppName("mono_t")] public struct MonoT { }
            public static class Mono {
                [CppName("MONO_CLOCKS")] public static uint Clocks { get; }
                [CppName("MonoFromMilliseconds")] public static uint FromMs(uint ms) => 0;
            }
            """);
        var main = new SourceFile("Wakeup.cs", """
            namespace kernel;
            using static kernel.Mono;
            [ByVal] public class Wakeup
            {
                private MonoT stamp;
                private uint t;
                public void Reset() { t = Clocks; }
                public uint Delay(uint ms) { return FromMs(ms); }
            }
            """);
        var result = new TranspilerDriver(new TranspilerOptions()).Transpile(new[] { main, deps });

        var header = result[0].OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result[0].OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("mono_t stamp;", header);          // [CppName] type
        Assert.Contains("t = MONO_CLOCKS;", cpp);          // [CppName] property -> bare macro
        Assert.Contains("return MonoFromMilliseconds(ms);", header);  // [CppName] method (single-return -> header)
    }

    [Fact]
    public void Transpile_CppNameGenericType_KeepsTypeArguments()
    {
        // A [CppName] stub over a native template (System.Span<T>) must carry its
        // type arguments into the emitted spelling - the pinned name is the template
        // head, not the whole type. Bare `ReadOnlySpan` would be a different C++ type.
        var deps = new SourceFile("Span.cs", """
            using MinuteOS.Attributes;
            namespace System {
                [CppName("ReadOnlySpan"), Include("base/Span.h")]
                public unsafe class ReadOnlySpan<T> { public nuint Length => 0; }
            }
            """);
        var main = new SourceFile("Use.cs", """
            using System;
            [ByVal] public class Use { public ReadOnlySpan<byte> Data; }
            """);
        var result = new TranspilerDriver(new TranspilerOptions()).Transpile(new[] { main, deps });

        var header = result[0].OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("ReadOnlySpan<uint8_t> Data;", header);
        Assert.Contains("#include <base/Span.h>", header);
    }

    [Fact]
    public void Transpile_ThisMemberShadowedByParameter_KeepsThisArrow()
    {
        var result = _transpiler.Transpile("""
            namespace kernel;
            [ByVal] public class Wakeup
            {
                private uint fraction, period;
                public Wakeup(uint fraction, uint period)
                {
                    this.fraction = fraction;
                    this.period = period;
                    fraction = fraction + 0;   // no shadow reference here (bare param arithmetic)
                }
            }
            """, "Wakeup.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // this.field = param must keep this-> so it does not become a self-assign.
        Assert.Contains("this->fraction = fraction;", cpp);
        Assert.Contains("this->period = period;", cpp);
    }

    [Fact]
    public void Transpile_OperatorAttribute_EmitsCppOnlyOperator()
    {
        var result = _transpiler.Transpile("""
            namespace kernel
            {
                [ByVal] public class Timeout
                {
                    private uint value;
                    public Timeout(uint v) { value = v; }
                    [Operator("||")] public static Timeout Or(Timeout a, Timeout b)
                    {
                        if (a.value == 0) { return b; }
                        return a;
                    }
                }
            }
            """, "Timeout.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // A static method marked [Operator("||")] becomes a friend operator|| that C#
        // itself cannot declare; the method name (Or) does not appear.
        Assert.Contains("friend ::kernel::Timeout operator||(::kernel::Timeout a, ::kernel::Timeout b);", header);
        Assert.Contains("::kernel::Timeout operator||(::kernel::Timeout a, ::kernel::Timeout b)", cpp);
        Assert.DoesNotContain("::Or(", cpp);
    }

    [Fact]
    public void Transpile_ExternC_EmitsFlatSymbolWithBuiltinGuard()
    {
        var result = _transpiler.Transpile("""
            public static unsafe class Libc
            {
                [ExternC] public static void* memset(void* d, int c, [CppType("size_t")] uint n)
                {
                    byte* p = (byte*)d;
                    while (n-- != 0) { *p++ = (byte)c; }
                    return d;
                }
                [ExternC] public static void __aeabi_memclr(void* d, [CppType("size_t")] uint n)
                {
                    memset(d, 0, n);
                }
            }
            """, "Libc.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // Declared free at namespace scope, not as a member; defined with the C#
        // identifier as the flat C symbol, builtin recognition disabled (the
        // definition may BE the builtin the optimizer would call from inside it).
        Assert.Contains("extern \"C\" void* memset(void* d, int c, size_t n);", header);
        Assert.DoesNotContain("static void* memset", header);
        Assert.Contains("#define __minute_externc extern \"C\" __attribute__((no_builtin))", cpp);
        Assert.Contains("__minute_externc void* memset(void* d, int c, size_t n)", cpp);
        Assert.Contains("__minute_externc void __aeabi_memclr(void* d, size_t n)", cpp);
        // A C# call to an [ExternC] method drops the class qualifier (the
        // [CppType] pin casts the argument).
        Assert.Contains("memset(d, 0, (size_t)n);", cpp);
        Assert.DoesNotContain("Libc::", cpp);
    }

    [Fact]
    public void Transpile_ExternC_InstanceMethod_Throws()
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            [ByVal] public class Bad
            {
                [ExternC] public void puts() { }
            }
            """, "Bad.cs"));
        Assert.Contains("must be static", ex.Message);
    }

    [Fact]
    public void Transpile_FriendAttribute_EmitsFriendDeclaration()
    {
        var result = _transpiler.Transpile("""
            namespace kernel
            {
                [ByVal] public class Scheduler { }
                [Friend(typeof(Scheduler))]
                [ByVal] public class Timeout
                {
                    private uint value;
                    public Timeout(uint v) { value = v; }
                }
            }
            """, "Timeout.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("friend class kernel::Scheduler;", header);
    }

    [Fact]
    public void Transpile_GenericMethod_EmitsTemplateInHeader()
    {
        var result = _transpiler.Transpile("""
            namespace kernel
            {
                [ByVal] public class Util
                {
                    public static T Id<T>(T v) => v;
                    public U Pick<T, U>(T cond, U a, U b) { return a; }
                }
            }
            """, "Util.cs");

        var files = result.OutputFiles;
        var header = files.First(f => f.RelativePath.EndsWith(".h")).Content;
        // A generic method becomes a template, defined inline in the header.
        Assert.Contains("template<typename T> static T Id(T v) { return v; }", header);
        Assert.Contains("template<typename T, typename U> U Pick(T cond, U a, U b)", header);
        // It is header-only - no .cpp definition is produced.
        Assert.DoesNotContain(files, f => f.RelativePath.EndsWith(".cpp"));
    }

    [Fact]
    public void Transpile_GenericInterface_IsAClassTemplate()
    {
        var header = _transpiler.Transpile("""
            public interface IA<T> { T A(); }
            public interface IB<T> : IA<T> { T B(); T C() { return A(); } }
            public class K : IB<int> { public int A() { return 1; } public int B() { return 2; } }
            public class W { public static int U(IB<int>? d) { return d.C(); } }
            """, "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("template<typename T> class IA;\ntemplate<typename T> class IB;\n", header);
        Assert.Contains("template<typename T> class IB : public IA<T>\n", header);
        // a base that depends on a type parameter is not where C++ looks a name up
        Assert.Contains("        return this->A();\n", header);
        Assert.Contains("class K : public IB<int>\n", header);
        Assert.Contains("static int U(IB<int>* d)", header);
    }

    [Fact]
    public void Transpile_TypeNestedInAGenericClass_IsNamedThroughItsArguments()
    {
        var header = _transpiler.Transpile("""
            namespace N1 { public class Box<T> { public class In { public T v; public static int K() { return 1; } } } }
            public class G<T> { public interface IN { T Get(); } public static T Use(IN? i) { return i.Get(); } }
            public class W { static int F(G<int>.IN? i, N1.Box<long>.In? b) { return G<int>.Use(i) + N1.Box<int>.In.K(); } }
            """, "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("static T Use(G::IN* i)", header);
        Assert.Contains("static int F(G<int>::IN* i, ::N1::Box<int64_t>::In* b)\n", header);
        Assert.Contains(" = ::N1::Box<int>::In::K();\n", header);
        Assert.Contains("G<int>::Use(i)", header);
    }

    [Fact]
    public void Transpile_ExtensionBlockWithTypeParameters_IsRefused()
    {
        var message = Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            "public static class X { extension<T>(T t) { public T Same() { return t; } } } public class W { public static uint F(uint x) { return x.Same(); } }", "W.cs")).Message;
        Assert.Contains("`extension<T>` at W.cs: (0,24)-(0,33) is an extension block with type parameters, which the C++ functions of its members do not declare", message);
    }

    [Fact]
    public void Transpile_GenericClass_EmitsClassTemplateAllInline()
    {
        var result = _transpiler.Transpile("""
            namespace kernel
            {
                [ByVal] public class Box<T>
                {
                    private T _value;
                    public Box(T v) { _value = v; }
                    public T Get() { return _value; }
                }
            }
            """, "Box.cs");

        var files = result.OutputFiles;
        var header = files.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("template<typename T> class Box", header);
        Assert.Contains("T _value;", header);
        // All members are defined inline in the header; the class produces no .cpp.
        Assert.Contains("T Get()", header);
        Assert.DoesNotContain(files, f => f.RelativePath.EndsWith(".cpp"));
    }

    [Fact]
    public void Transpile_OperatorBody_QualifiesStaticMemberReferences()
    {
        var result = _transpiler.Transpile("""
            namespace kernel
            {
                [ByVal] public class Timeout
                {
                    private uint value;
                    public Timeout(uint v) { value = v; }
                    public static uint Raw(Timeout t) { return t.value; }
                    [Operator("==")] public static bool Same(Timeout a, Timeout b) { uint x = Raw(a); return x == Raw(b); }
                }
            }
            """, "Timeout.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // A friend operator is a free function, so a bare static-member reference is
        // qualified with its type (member lookup does not apply there).
        Assert.Contains("unsigned x = kernel::Timeout::Raw(a);", cpp);
        Assert.Contains("auto&& __t0 = kernel::Timeout::Raw(b);", cpp);
    }

    [Fact]
    public void Transpile_SuspendIntrinsics_LowerToDirectSchedulerWait()
    {
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using static MinuteOS.Async;
            namespace kernel
            {
                [ByVal] public class Worker
                {
                    public async Task<int> Run(uint ms)
                    {
                        int n = 0;
                        await DelayMs(ms);
                        n = n + 1;
                        await Yield();
                        return n;
                    }
                }
            }
            """, "Worker.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // A delay/sleep/yield await is lowered to a direct scheduler suspend (a leaf
        // suspend via _drSuspend), not a child call - with the configured AsyncResult
        // kind and the awaited argument as the value.
        Assert.Contains("return _drSuspend(&s1, __base, _ASYNC_RES(::Timeout::__raw_value(::Timeout::Milliseconds(f.ms)), AsyncResult::Delay));", cpp);
        Assert.Contains("return _drSuspend(&s2, __base, _ASYNC_RES(0, AsyncResult::Sleep));", cpp);
    }

    [Fact]
    public void Transpile_PropertyAccess_BecomesGetterSetterCalls()
    {
        var result = _transpiler.Transpile("""
            namespace kernel
            {
                [ByVal] public class Gauge
                {
                    public uint Level { get; set; }
                    public static uint Base => 0;
                    public void Step() { Level = Level + Base; Level += 1; }
                    public uint Read() { uint x = Level; return x; }
                }
            }
            """, "Gauge.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // Reads become getter calls; writes become setter calls; static property too.
        Assert.Contains("auto&& __t0 = Level() + Base();", cpp);   // Level = Level + Base (TAC temp)
        Assert.Contains("Level(__t0);", cpp);
        Assert.Contains("Level(Level() + 1);", cpp);        // Level += 1
        Assert.Contains("unsigned x = Level();", cpp);      // read in a local init
    }

    [Fact]
    public void Transpile_ConstMethod_EmitsConstQualifier()
    {
        var result = _transpiler.Transpile("""
            namespace kernel
            {
                [ByVal] public class Gauge
                {
                    public uint Level { get; set; }
                    [Const] public bool IsEmpty() { uint x = Level; return x == 0; }
                }
            }
            """, "Gauge.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // [Const] -> a const member function on both the declaration and definition.
        Assert.Contains("bool IsEmpty() const;", header);
        Assert.Contains("bool Gauge::IsEmpty() const", cpp);
    }

    [Fact]
    public void Transpile_ConstexprAndInline_EmitFullBodyInHeader()
    {
        var result = _transpiler.Transpile("""
            using System.Runtime.CompilerServices;
            namespace kernel
            {
                [ByVal] public class Timeout
                {
                    private uint value;
                    [Constexpr] public bool IsInfinite() => value == 0;
                    [Constexpr] public static uint Clamp(uint v)
                    {
                        if (v > 100) { return 100; }
                        return v;
                    }
                    [MethodImpl(MethodImplOptions.AggressiveInlining)]
                    public uint Hot() { uint x = value; return x; }
                    public uint Cold() { uint x = value; return x; }   // unmarked -> .cpp
                }
            }
            """, "Timeout.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;

        // Marked members carry the marker and live (with their full body) in the header.
        Assert.Contains("constexpr bool IsInfinite() { return value == 0; }", header);
        Assert.Contains("static constexpr unsigned Clamp(unsigned v)", header);
        Assert.Contains("= v > 100;", header);                    // statement body rendered in header (condition TAC'd)
        Assert.Contains("__attribute__((always_inline, artificial)) inline unsigned Hot()", header);
        // The attribute marker is consumed, not emitted as C++.
        Assert.DoesNotContain("Constexpr", header);
        Assert.DoesNotContain("MethodImpl", header);
        // Unmarked statement bodies still go to the .cpp; marked ones do not.
        Assert.Contains("unsigned Timeout::Cold()", cpp);
        Assert.DoesNotContain("Clamp", cpp);
        Assert.DoesNotContain("Hot", cpp);
    }

    [Fact]
    public void Transpile_ConstexprConstructor_HoistsAssignmentsToInitList()
    {
        var result = _transpiler.Transpile("""
            namespace kernel
            {
                [ByVal] public class Timeout
                {
                    private uint value;
                    [Constexpr] public Timeout(uint v) { value = v; }
                }
            }
            """, "Timeout.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        // A C++17 constexpr ctor must use a member-init list, not body assignment.
        Assert.Contains("constexpr explicit Timeout(unsigned v) : value(v)", header);
    }

    [Fact]
    public void Transpile_ConstexprCtor_HoistsLeadingRunAndPrintsRemainderFromIr()
    {
        // Only the LEADING field-assignment run may hoist (an init-list entry
        // runs before the body); the remainder prints from the built IR with
        // the hoisted statements skipped.
        var result = _transpiler.Transpile("""
            namespace app
            {
                [ByVal] public class Mask
                {
                    private uint mask;
                    private uint bits;
                    [Constexpr] public Mask(uint m, bool wide)
                    {
                        mask = m;
                        if (wide) bits = 32; else bits = 16;
                    }
                }
            }
            """, "Mask.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("constexpr explicit Mask(unsigned m, bool wide) : mask(m)", header);
        Assert.Contains("if (wide)", header);
        Assert.Contains("bits = 32;", header);
        Assert.DoesNotContain("mask = m;", header);
    }

    [Fact]
    public void Transpile_LineDirectives_MapDiagnosticsToCsSource()
    {
        var result = new TranspilerDriver(new TranspilerOptions()).Transpile(new[] { new SourceFile("src/Gauge.cs", """
            namespace app;
            [ByVal] public class Gauge
            {
                private uint _v;
                public uint Read(uint a)
                {
                    uint x = a + 1;
                    return x + _v;
                }
                public async System.Threading.Tasks.Task<uint> Wait(uint a)
                {
                    uint x = await Compute(a);
                    return x + 1;
                }
                public async System.Threading.Tasks.Task<uint> Compute(uint v) { return v; }
            }
            """) });

        var cpp = result[0].OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // The definition points at the C# declaration; each statement at its own line.
        Assert.Contains("#line 5 \"src/Gauge.cs\"", cpp);   // Read decl
        Assert.Contains("#line 7 \"src/Gauge.cs\"", cpp);   // uint x = a + 1;
        Assert.Contains("#line 8 \"src/Gauge.cs\"", cpp);   // return x + _v;
        Assert.Contains("#line 12 \"src/Gauge.cs\"", cpp);  // the await, inside the state machine
    }

    [Fact]
    public void Transpile_LineDirectives_CanBeDisabled()
    {
        var options = new TranspilerOptions { LineDirectives = false };
        var result = new TranspilerDriver(options).Transpile("""
            namespace app;
            [ByVal] public class Gauge
            {
                private uint _v;
                public uint Read(uint a) { uint x = a + 1; x = x + 2; return x + _v; }
            }
            """, "Gauge.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.DoesNotContain("#line", cpp);
    }

    [Fact]
    public void Transpile_UnsafeDialect_PointersNullablesAndConversionOps()
    {
        // The systems dialect from the RingBuffer port: unsafe pointers, the
        // T? = T* reference contract, sizeof, internal visibility, [ConstPointer],
        // conversion operators, and forward declarations.
        var result = _transpiler.Transpile("""
            namespace ported;
            [ByVal] public unsafe class Pool
            {
                internal byte* data;
                internal byte* end;
                [Constexpr] internal static nuint Align(nuint size) => (size + (nuint)sizeof(nint) - 1) & ~((nuint)sizeof(nint) - 1);
                internal static bool Write([ConstPointer] void* src, nuint len, ref byte* p, Pool? pool)
                {
                    if (pool == null) { return false; }
                    byte* q = p;
                    if (q + len > pool.end) { q = pool.data; }
                    var h = new Handle(pool, q);
                    p = q + len;
                    return h;
                }
            }
            [ByVal] public unsafe class Handle
            {
                internal Pool? pool;
                internal byte* p;
                internal Handle(Pool? pool, byte* p) { this.pool = pool; this.p = p; }
                public static implicit operator bool(Handle h) => h.pool != null;
            }
            """, "Pool.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;

        Assert.Contains("class Pool;", header);                      // forward declarations
        Assert.Contains("class Handle;", header);
        Assert.Contains("uint8_t* data;", header);                   // unsafe pointer field
        Assert.Contains("sizeof(intptr_t)", header);                 // sizeof + nint
        Assert.Contains("size_t Align(size_t size)", header);        // nuint -> size_t
        Assert.Contains("static bool op_Implicit__Handle_bool(::ported::Handle h) { return h.pool != NULL; }", header);  // conversion op
        // internal members land in the public section
        Assert.Contains("static bool Write(const void* src, size_t len, uint8_t*& p, ::ported::Pool* pool);", header);
        // T? = T*: null compare, -> access, pointer locals stay value-typed via var rules
        Assert.Contains("= pool == NULL;", cpp);   // condition TAC'd
        Assert.Contains("pool->end", cpp);
        Assert.Contains("auto h = ::ported::Handle(pool, q);", cpp);           // value construction, no new
    }

    [Fact]
    public void Transpile_PackedReturn_GeneratesImplWrapperSplit()
    {
        var result = _transpiler.Transpile("""
            namespace ported;
            [Packed]
            [ByVal] public unsafe class Handle
            {
                internal Pool? pool;
                internal byte* p;
                [Constexpr] internal Handle(Pool? pool, byte* p) { this.pool = pool; this.p = p; }
            }
            [ByVal] public unsafe class Pool
            {
                internal byte* data;
                internal Handle Get(nuint offset)
                {
                    if (data == null) { return default; }
                    return new Handle(this, data + offset);
                }
            }
            """, "Pool.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;

        // The hand-written minuteOS pattern, autogenerated: an in-class declaration,
        // a private impl returning Packed<T, N> (explicit size - works on the
        // incomplete type), and the unpack wrapper deferred to the end of the
        // namespace where T is complete.
        Assert.Contains("__attribute__((always_inline, artificial)) inline ::ported::Handle Get(size_t offset);", header);
        Assert.Contains("__minute_packed2 _Get_impl(size_t offset);", header);
        Assert.Contains("__attribute__((always_inline, artificial)) inline ::ported::Handle Pool::Get(size_t offset) "
            + "{ union { __minute_packed2 w; ::ported::Handle v; } __u = { _Get_impl(offset) }; return __u.v; }", header);
        // the self-contained register-return helpers ride in the header - no
        // support-header include
        Assert.Contains("#ifndef MINUTE_PACKED2", header);
        Assert.DoesNotContain("base/Packed.h", header);
        // The impl packs every return - field-decomposed via __minute_pack2, which
        // composes the words in registers (copying through memory spills to stack).
        Assert.Contains("__minute_packed2 Pool::_Get_impl(size_t offset)", cpp);
        Assert.Contains("return __minute_pack2(0, 0);", cpp);
        Assert.Contains("{ auto&& __v = ::ported::Handle(this, data + offset); return __minute_pack2((uintptr_t)__v.pool, (uintptr_t)__v.p); }", cpp);
    }

    [Fact]
    public void Transpile_UnsupportedPackedWidth_FailsHardWithLocation()
    {
        // Only a 2-word packed return is emittable; a wider one fails loud, and
        // the rejection names the source location, not just the method name.
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            namespace ported;
            [Packed(3)]
            [ByVal] public unsafe class Wide
            {
                internal byte* a;
                internal byte* b;
                internal byte* c;
            }
            [ByVal] public unsafe class Pool
            {
                internal Wide Get() { return default; }
            }
            """, "Pool.cs"));

        Assert.Contains("only 2-word packed returns are supported", ex.Message);
        Assert.Contains("Pool.cs:", ex.Message);   // fail-loud carries the source location
    }

    [Fact]
    public void Transpile_ExtensionBlock_LowersMembersToStaticHolder()
    {
        // A C# 14 extension block lowers each member to a static holder method/getter
        // with the block receiver prepended; `x.M(a)`/`x.P` lower to `Holder::M(x, a)`
        // / `Holder::P(x)`. Classic `this`-parameter extensions lower the same way.
        var result = _transpiler.Transpile("""
            public static class Ext
            {
                extension(int x)
                {
                    public int Dbl() => x + x;
                    public bool IsZero => x == 0;
                }
            }
            public static class Use { public static int Go(int n) => n.Dbl() + (n.IsZero ? 1 : 0); }
            """, "Ext.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("static int Dbl(int x) { return x + x; }", header);       // method, receiver prepended
        Assert.Contains("static bool IsZero(int x) { return x == 0; }", header);  // property -> static getter
        Assert.Contains("static int Go(int n) { return Ext::Dbl(n) + (Ext::IsZero(n) ? 1 : 0); }", header);
    }

    [Fact]
    public void Transpile_ExtensionCall_PullsHolderHeader()
    {
        // The extension call references only the member, so include tracking must
        // pull the header declaring its holder (not just plain type references).
        var ext = new SourceFile("Ext.cs",
            "public static class Ext { extension(int x) { public int Dbl() => x + x; } }");
        var use = new SourceFile("app/Use.cs",
            "public static class Use { public static int Go(int n) => n.Dbl(); }");
        var result = _transpiler.Transpile(new[] { ext, use });

        var useHeader = result[1].OutputFiles.First(f => f.RelativePath.EndsWith("Use.h")).Content;
        Assert.Contains("#include <Ext.h>", useHeader);
    }

    [Fact]
    public void Transpile_BclTaskStatics_MapToSuspendIntrinsics()
    {
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            namespace app;
            [ByVal] public class Blinker
            {
                public async Task Run()
                {
                    await Task.Delay(500);
                    await Task.Yield();
                }
            }
            """, "Blinker.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // The BCL spellings lower to the same scheduler suspends as MinuteOS.Async.
        Assert.Contains("_ASYNC_RES(::Timeout::__raw_value(::Timeout::Milliseconds(500)), AsyncResult::Delay)", cpp);
        Assert.Contains("_ASYNC_RES(0, AsyncResult::Sleep)", cpp);
    }

    [Fact]
    public void Transpile_MaskedWaits_ShippedSurface()
    {
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using static MinuteOS.Async;
            namespace app;
            [ByVal] public class Device
            {
                private uint status;
                public async Task<bool> WaitReady()
                {
                    bool ok = await WaitMask(ref status, 0xFFu, 5u);
                    return ok;
                }
                public Task<bool> Acquire() => AcquireMask(ref status, 1u);   // frameless forward
            }
            """, "Device.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // A masked wait is a frameless async_once intrinsic: the subscription goes
        // straight to the TCB, we register as the leaf, and the outcome arrives in
        // registers - __r inline, __in on resume (the Timeout parameter defaults in C++).
        Assert.Contains("WaitMask(__self->status, 0xFFu, 5u)", cpp);
        Assert.Matches(@"return _drSuspend\(&s\d+, __base, __r\.p\);", cpp);
        Assert.Contains("f.ok = (bool)_ASYNC_RES_VALUE(__in);", cpp);
        // A bare Task forwarder to an async_once has no frame: its linkage is the resume.
        Assert.Contains("return _drSuspend(__ret, __retf, AcquireMask(status, 1u));", cpp);
    }

    [Fact]
    public void Transpile_TimeoutWaits_UseNativeTimeoutFactories()
    {
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using static MinuteOS.Async;
            namespace app;
            [ByVal] public class Device
            {
                private uint status;
                public async Task<bool> WaitReady()
                {
                    return await WaitMask(ref status, 0xFFu, 5u, MinuteOS.Timeout.Ms(2));
                }
                public Task<bool> Grab() => AcquireMask(ref status, 1u, MinuteOS.Timeout.Infinite);
            }
            """, "Device.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // The Timeout stub maps to the native constexpr factories.
        Assert.Contains("WaitMask(__self->status, 0xFFu, 5u, ::Timeout::Milliseconds(2))", cpp);
        Assert.Contains("return _drSuspend(__ret, __retf, AcquireMask(status, 1u, ::Timeout::Infinite()));", cpp);
    }

    [Fact]
    public void Transpile_MathFunctions_MapToTheBaseHelpers()
    {
        var result = _transpiler.Transpile("""
            namespace app;
            [ByVal] public class Calc
            {
                public int Fit(int v, int lo, int hi)
                {
                    int m = System.Math.Min(v, hi);
                    m = System.Math.Max(m, lo);
                    return System.Math.Clamp(m, lo, hi);
                }
            }
            """, "Calc.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("int m = ::_min<int>(v, hi);", cpp);
        Assert.Contains("m = ::_max<int>(m, lo);", cpp);
        Assert.Contains("return ::_clamp<int>(m, lo, hi);", cpp);
    }

    [Theory]
    // C# chose the overload, and C++ is told which
    [InlineData("static long M(int a, long b) { return System.Math.Max(a, b); }", "return ::_max<int64_t>(a, b);")]
    [InlineData("static int M(ulong v) { return System.Numerics.BitOperations.LeadingZeroCount(v); }", "return ::_clz<uint64_t>(v);")]
    [InlineData("static float M(float x) { return System.MathF.Sqrt(x); }", "return __builtin_sqrtf(x);")]
    [InlineData("static uint M(float f) { return System.BitConverter.SingleToUInt32Bits(f); }", "return ::_bits<uint32_t, float>(f);")]
    // a mapped method of an instance is a function of it
    [InlineData("[System.Flags] public enum F { A = 1, B = 2 } static bool M(F f) { return f.HasFlag(F.A | F.B); }", "return ::_has(f, ")]
    public void Transpile_MappedLibraryCall_IsTheFunctionTheMapNames(string member, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile("public static class W { " + member + " }", "W.cs").OutputFiles.Select(f => f.Content)));

    [Theory]
    [InlineData("static uint M() { return uint.MaxValue; }", "return 4294967295u;")]
    [InlineData("static int M(int a = int.MinValue) { return a; }", "int a = (-2147483647 - 1)")]
    [InlineData("static double M() { return System.Math.PI; }", "return 3.141592653589793;")]
    [InlineData("static double M() { return PI; }", "return 3.141592653589793;")]
    public void Transpile_LibraryConstant_IsItsValue(string member, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile("using static System.Math;\npublic static class W { " + member + " }", "W.cs").OutputFiles.Select(f => f.Content)));

    [Fact]
    public void Transpile_LibraryInterfaceMember_IsWhateverImplementsIt()
        => Assert.Contains("::_at(a)->Dispose();", string.Concat(_transpiler.Transpile("public struct K : System.IDisposable { public int v; public void Dispose() { v = 0; } } "
            + "public static class W { static void C<T>(ref T a) where T : System.IDisposable { a.Dispose(); } static void M(K a) { C(ref a); } }", "W.cs").OutputFiles.Select(f => f.Content)));

    [Theory]
    [InlineData("static int M(int x) { return x.GetHashCode(); }", "`x.GetHashCode()` at W.cs: (0,53)-(0,68) uses `int.GetHashCode`, which is the .NET library's")]
    [InlineData("static int M() { return System.Environment.TickCount; }", "uses `System.Environment.TickCount`, which is the .NET library's")]
    [InlineData("static uint M(uint x) { return System.Numerics.BitOperations.RotateLeft(x, 3); }", "uses `System.Numerics.BitOperations.RotateLeft`, which is the .NET library's")]
    [InlineData("static bool M(float x) { return float.IsNaN(x); }", "uses `float.IsNaN`, which is the .NET library's")]
    [InlineData("static string M() { return string.Empty; }", "uses `string.Empty`, which is the .NET library's")]
    [InlineData("static unsafe delegate*<int, int> M() { return &System.Math.Abs; }", "uses `System.Math.Abs`, which is the .NET library's")]
    [InlineData("static int M(System.Tuple<System.Func<int>> t) { return t.Item1(); }", "is of `System.Tuple<System.Func<int>>`, a type of the .NET library")]
    [InlineData("static int M() { return char.MaxValue; }", "`char.MaxValue` at W.cs: (0,48)-(0,61) is no single byte")]
    // a type the map gives no C++ type, wherever one would be written for it
    [InlineData("static decimal M(decimal a) { return a; }", "`decimal` at W.cs: (0,31)-(0,38) is of `decimal`, a type of the .NET library")]
    [InlineData("static void M(System.IDisposable[] all) { }", "`System.IDisposable[]` at W.cs: (0,38)-(0,58) is of `System.IDisposable`, a type of the .NET library")]
    [InlineData("static int M() { return (int)System.DayOfWeek.Friday; }", "`System.DayOfWeek.Friday` at W.cs: (0,53)-(0,76) is of `System.DayOfWeek`, a type of the .NET library")]
    [InlineData("static int M() { var g = new System.Guid(); return 0; }", "`new System.Guid()` at W.cs: (0,49)-(0,66) is of `System.Guid`, a type of the .NET library")]
    public void Transpile_LibraryMemberNothingStandsFor_IsRefused(string member, string refusal)
        => Assert.Contains(refusal, Assert.Throws<TranspileException>(() => _transpiler.Transpile("public static class W { " + member + " }", "W.cs")).Message);

    [Fact]
    public void Transpile_StaticGetter_IsNotConst()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class Clock
            {
                public static uint Now => 0;   // static getter: must not be const
                public uint Value => _v;        // instance getter: const
                private uint _v;
            }
            """, "Clock.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        // A static member function cannot be const (invalid C++).
        Assert.Contains("static unsigned Now() { return 0; }", header);
        Assert.DoesNotContain("Now() const", header);
        // Instance getters stay const.
        Assert.Contains("unsigned Value() const { return _v; }", header);
    }

    [Fact]
    public void Transpile_ArrayFieldWithInitializer_EmitsCStyleArrayAndCountof()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class Table
            {
                [Constexpr] private static readonly uint[] Data = { 1, 2, 3 };
                public uint First() => Data[0];
                public bool InRange(uint i) => i < Data.Length;
            }
            """, "Table.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("static constexpr unsigned Data[] = { 1, 2, 3 };", header);
        // a `uint` beside the `int` a length is: C# compares them as `long`
        Assert.Contains("return (int64_t)i < 3;", header);
    }

    [Fact]
    public void Transpile_NestedStruct_IsEmitted()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class Outer
            {
                public struct Inner
                {
                    public int x;
                }
                public Inner Get() => default;
            }
            """, "Outer.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("struct Inner", header);
    }

    [Fact]
    public void Transpile_ConstexprOperator_KeepsConstexpr()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class V
            {
                private uint raw;
                [Constexpr] public static bool operator ==(V a, V b) => a.raw == b.raw;
                [Constexpr] public static bool operator !=(V a, V b) => a.raw != b.raw;
            }
            """, "V.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("static constexpr bool op_Equality(V a, V b) { return a.raw == b.raw; }", header);
    }

    [Fact]
    public void Transpile_Indexer_BecomesOperatorBrackets_OrANamedGetterWhereItsClassSeesAnother()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public unsafe class Buf
            {
                private byte* p;
                [Constexpr] public byte this[nuint index] => p[index];
                [Constexpr] public ref byte this[int index] => ref p[index];
            }
            [ByVal] public unsafe class One { private byte* p; [Constexpr] public ref byte this[int index] => ref p[index]; }
            """, "Buf.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        // ref return maps to a C++ reference (writable element)
        Assert.Contains("constexpr uint8_t& operator[](int index) const { return p[index]; }", header);
        Assert.Contains("constexpr uint8_t get_Item__nuint(size_t index) const { return p[index]; }", header);
        Assert.Contains("constexpr uint8_t& get_Item__int(int index) const { return p[index]; }", header);
    }

    [Fact]
    public void Transpile_BaseCallAndStandaloneThis_TranslateToCpp()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class A
            {
                public A Left(uint n) { return this; }
            }
            [ByVal] public class B : A
            {
                public new B Left(uint n) => From(base.Left(n));
                private static B From(A a) => new B();
            }
            """, "AB.cs");

        // every method here is single-return/arrow, so all inline in the header (no .cpp)
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("B Left__uint_in_B(unsigned n) { return From(A::Left__uint(n)); }", header);
        // standalone `this` with a non-pointer target is the object
        Assert.Contains("return (*this);", header);
    }

    [Fact]
    public void Transpile_UnsafeAndPtrIntrinsics_EmitCasts()
    {
        var result = _transpiler.Transpile("""
            using System.Runtime.CompilerServices;
            using MinuteOS;
            [ByVal] public unsafe class Entry
            {
                internal Entry? next;
            }
            [ByVal] public unsafe class Pool
            {
                private Entry? free;
                public void Free(void* mem)
                {
                    Unsafe.Write(mem, free);
                    free = Ptr.Cast<Entry>(mem);
                }
                public void* Alloc()
                {
                    var res = free;
                    Unsafe.As<Entry?, Pool?>(ref res!.next) = this;
                    return Ptr.Of(res);
                }
                public nuint* Watch() => (nuint*)Unsafe.AsPointer(ref free);
                public Entry? Second(void* mem, nuint* at)
                {
                    nuint n = Unsafe.Read<nuint>(at + 1) + 1;
                    return n == 0 ? null : Ptr.Cast<Entry>(mem).next;
                }
                public Pool? Built(void* mem, int a, int b) { return Ptr.Construct<Pool, int, int>(mem, a, b); }
                public Pool(int a, int b) { }
                public Pool() { }
                public Entry? Reached(void* mem, bool c)
                {
                    Entry? a = Unsafe.As<Entry?, Pool?>(ref free)!.free;
                    Entry? b = Unsafe.Read<Pool>(mem).free;
                    Entry? made = Ptr.Construct<Entry>(mem).next;
                    return (byte*)Ptr.Of(c ? a : b) == null ? made : a;
                }
            }
            """, "Pool.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("*(Entry**)mem = free;", cpp);
        Assert.Contains("free = (Entry*)mem;", cpp);
        // union punning through Unsafe.As, with `this` staying a pointer
        Assert.Contains("(Pool*&)res->next = this;", cpp);
        Assert.Contains("return res;", cpp);
        Assert.Contains("(size_t*)&free", header);
        Assert.Contains("= *(size_t*)(at + 1) + 1;", cpp);
        Assert.Contains("((Entry*)mem)->next", cpp);
        Assert.Contains("Entry* a = ((Pool*&)free)->free;", cpp);
        Assert.Contains("Entry* b = (*(Pool*)mem).free;", cpp);
        Assert.Contains("Entry* made = (new (mem) Entry())->next;", cpp);
        Assert.Contains("return new (mem) Pool(a, b);", header);
        Assert.Contains("(uint8_t*)(c ? a : b) == NULL", cpp);
    }

    [Fact]
    public void Transpile_DoWhile_IsEmitted()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public unsafe class Zero
            {
                public static void Run(nint* p, nint* e)
                {
                    do
                    {
                        *p++ = 0;
                    } while (p < e);
                }
            }
            """, "Zero.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("do", cpp);
        Assert.Contains("while (p < e);", cpp);
    }

    [Fact]
    public void Transpile_UnsupportedStatement_FailsHard()
    {
        Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            [ByVal] public class Bad
            {
                public void Run()
                {
                    lock (this) { }
                }
            }
            """, "Bad.cs"));
    }

    [Fact]
    public void Transpile_StructuralConstraint_DuckTypesTemplate()
    {
        var result = _transpiler.Transpile("""
            using System.Runtime.CompilerServices;
            [Structural]
            public interface ILinked<T> where T : class
            {
                [CppName("next")] ref T? NextRef { get; }
            }
            [ByVal] public unsafe class List<T> where T : class, ILinked<T>
            {
                private T? first;
                public T? Push(T? element)
                {
                    element!.NextRef = first;
                    first = element;
                    return element;
                }
                public bool Contains(T? element)
                {
                    for (var e = first; e != null; e = e.NextRef)
                        if (e == element) return true;
                    return false;
                }
            }
            """, "List.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        // the [Structural] interface is C#-only; the template duck-types its members
        Assert.DoesNotContain("ILinked", header);
        Assert.Contains("template<typename T> class List", header);
        Assert.Contains("element->next = first;", header);
        // header bodies print from the per-body IR like .cpp ones (the one
        // path), so the dissolved for prints the M3 rewrite shape
        Assert.Contains("for (;; e = e->next)", header);
        Assert.Contains("if (!(e != NULL)) break;", header);
        // class-constrained T? is T*
        Assert.Contains("T* Push(T* element)", header);
    }

    [Fact]
    public void Transpile_NestedTypeInGenericClass_UsesPlainName()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public unsafe class List<T>
            {
                [ByVal] internal class Node
                {
                    internal Node? next;
                    internal T element;
                }
                private Node? first;
                public ref T First() => ref first!.element;
            }
            public unsafe struct Pair<T> where T : unmanaged
            {
                private T* a;
                public T* A() => a;
            }
            """, "List.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        // no Node<> - inside the template the nested type is its plain name
        Assert.Contains("Node* next;", header);
        Assert.DoesNotContain("Node<>", header);
        // ref returns are C++ references
        Assert.Contains("T& First()", header);
        Assert.Contains("return first->element;", header);
        // struct templates get the template prefix
        Assert.Contains("template<typename T> struct Pair", header);
    }

    [Fact]
    public void Transpile_StaticField_GetsOutOfLineDefinition()
    {
        var result = _transpiler.Transpile("""
            namespace k;
            [ByVal] public class Table
            {
                internal static Table? active;
                public void Touch() { active = this; }
            }
            """, "Table.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("static ::k::Table* active;", header);
        Assert.Contains("Table* Table::active;", cpp);
    }

    [Fact]
    public void Transpile_FixedBuffer_EmitsEmbeddedArray()
    {
        var result = _transpiler.Transpile("""
            public unsafe struct Mat
            {
                public fixed float raw[9];
                public float Trace() => raw[0] + raw[4] + raw[8];
            }
            """, "Mat.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("float raw[9];", header);
        Assert.Contains("return raw[0] + raw[4] + raw[8];", header);
    }

    [Fact]
    public void Transpile_FunctionPointersVarargsGotoCase_EmitCFormsExactly()
    {
        var result = _transpiler.Transpile("""
            using MinuteOS;
            public static unsafe class Engine
            {
                public static void Sink(void* context, byte ch) { }
                public static int Run(delegate*<void*, byte, void> output, void* context, byte* fmt, VaList va)
                {
                    if (output == null)
                        output = &Sink;
                    long big = 1L;
                    ulong half = 1uL << 3;
                    byte* buf = stackalloc byte[16];
                    switch ((char)*fmt)
                    {
                    case 'a':
                        output(context, (byte)'.');
                        goto case 'b';
                    case 'b':
                        output(context, Va.Arg<byte>(ref va));
                        break;
                    case 's':
                        buf = Va.Ptr<byte>(ref va);
                        break;
                    }
                    return (int)(big + (long)half);
                }
            }
            """, "Engine.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // function pointer type splices the parameter name
        Assert.Contains("void (*output)(void*, uint8_t)", header);
        Assert.Contains("void (*output)(void*, uint8_t)", cpp);
        Assert.Contains("va_list va", header);
        // address-of a sink assigns the pointer
        Assert.Contains("output = &Sink;", cpp);
        // varargs consumption
        Assert.Contains("va_arg(va, uint8_t)", cpp);
        Assert.Contains("va_arg(va, uint8_t*)", cpp);
        // goto case emits a real label at the target
        Assert.Contains("goto __case_0_98;", cpp);
        Assert.Contains("__case_0_98:;", cpp);
        // C# long/ulong literal suffixes widen (C++ long can be 32-bit)
        Assert.Contains("1LL", cpp);
        Assert.Contains("1ULL", cpp);
        // stackalloc is a local array, and the pointer a variable beside it where it is written to
        Assert.Contains("uint8_t __at_buf[16]; uint8_t* buf = __at_buf;", cpp);
    }

    [Fact]
    public void Transpile_CrossFileReference_IncludesGeneratedHeader()
    {
        var results = _transpiler.Transpile(new[]
        {
            new SourceFile("base/A.cs", "namespace p; [ByVal] public class A { public const int X = 1; }"),
            new SourceFile("base/B.cs", "namespace p; [ByVal] public class B { public int Y() => A.X; }"),
        });

        var headerB = results[1].OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("#include <base/A.h>", headerB);
    }

    [Fact]
    public void Transpile_RootNamespace_IsIncludePathRoot()
    {
        var transpiler = new TranspilerDriver(new TranspilerOptions { RootNamespace = "ported" });
        var results = transpiler.Transpile(new[]
        {
            new SourceFile("base/A.cs", "namespace p; [ByVal] public class A { public const int X = 1; }"),
            new SourceFile("base/B.cs", """
                namespace p;
                [ByVal] public class B
                {
                    public int Y() { int r = A.X; return r; }
                }
                """),
        });

        // Outputs land under the root namespace and reference each other through it.
        Assert.Equal("ported/base/A.h", results[0].OutputFiles[0].RelativePath.Replace('\\', '/'));
        var headerB = results[1].OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("#include <ported/base/A.h>", headerB);
        var cppB = results[1].OutputFiles.First(f => f.RelativePath.EndsWith(".cpp"));
        Assert.Equal("ported/base/B.cpp", cppB.RelativePath.Replace('\\', '/'));
        Assert.Contains("#include <ported/base/B.h>", cppB.Content);
    }

    [Fact]
    public void Transpile_KernelTaskRun_EmitsSynchronousSpawn()
    {
        // KernelTask.Run spawns via the _drTaskRun macro, which names the member
        // directly (obj->method(Root(), args...)) so the call binds synchronously
        // on the caller's stack - no per-signature method-pointer bridge.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class T
            {
                public async Task Pump(uint n) { await Async.DelayMs(n); }
                public void Start(uint n) { KernelTask.Run(this, Pump, n); }
                static uint Twice(uint n) { return n * 2; }
                public void Later(uint n) { KernelTask.Run(this, Pump, Twice(Twice(n))); }
            }
            """, "T.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("_drTaskRun(this, Pump, n)", cpp);
        // the macro evaluates its arguments where it puts them: nothing is hoisted ahead of it
        Assert.Contains("_drTaskRun(this, Pump, Twice(Twice(n)));", cpp);
        Assert.DoesNotContain("__t0", cpp);
        Assert.DoesNotContain("&T::Pump", cpp);       // no method-pointer form
        Assert.DoesNotContain("_drTaskBridge", cpp);
    }

    [Fact]
    public void Transpile_Peripheral_EmitsAccessorMacroOverNativeRegisterBlock()
    {
        // A memory-mapped peripheral: a value class over a native CMSIS register
        // block ([CppName] stub, inherited volatile register writes) plus the
        // [Peripheral] accessor macro that binds it to a fixed base address.
        var result = _transpiler.Transpile("""
            using MinuteOS.Attributes;
            [CppName("RTC_TypeDef")]
            public class RtcRegs { public uint WPR; }
            [Peripheral("RTC", "RTC_BASE")]
            [ByVal] public class _RTC : RtcRegs
            {
                [Inline] public void Unlock() { WPR = 0xCA; WPR = 0x53; }
            }
            """, "RTC.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("class _RTC : public RTC_TypeDef", header);   // native block is the base
        Assert.Contains("WPR = 0xCA;", header);                        // inherited register write
        Assert.Contains("#undef RTC", header);
        Assert.Contains("#define RTC\tCM_PERIPHERAL(_RTC, RTC_BASE)", header);
        Assert.DoesNotContain("class RtcRegs", header);                // [CppName] stub not emitted
    }

    [Fact]
    public void Transpile_ExtensionPeripheral_SynthesizesSubclassView()
    {
        // A [Peripheral] static class of extension methods on the CMSIS register block
        // lowers to the `_NAME : REG_TypeDef` subclass-view idiom: the extension
        // methods become members with their `this` receiver rendered as C++ `this`,
        // preceded by the accessor macro. No hand-written underscore type.
        var result = _transpiler.Transpile("""
            using MinuteOS.Attributes;
            [CppName("RTC_TypeDef")] public class RTC_TypeDef { public uint WPR; }
            [Peripheral("RTC", "RTC_BASE")]
            public static class Rtc
            {
                [Inline] public static void Unlock(this RTC_TypeDef self) { self.WPR = 0xCA; self.WPR = 0x53; }
                [Inline] public static void Lock(this RTC_TypeDef self) { self.WPR = 0; }
            }
            """, "RTC.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("#define RTC\tCM_PERIPHERAL(_RTC, RTC_BASE)", header);
        Assert.Contains("class _RTC : public RTC_TypeDef", header);
        Assert.Contains("__attribute__((always_inline, artificial)) inline void Unlock()", header);   // receiver dropped from params
        Assert.Contains("this->WPR = 0xCA;", header);              // receiver -> this
        Assert.DoesNotContain("class Rtc", header);                // the holder is not emitted
        Assert.DoesNotContain("self", header);                     // receiver fully lowered
    }

    [Fact]
    public void Transpile_IndexedPeripheral_OneTypeManyAccessors()
    {
        // An indexed peripheral (I2C1/I2C2/I2C3) repeats [Peripheral] per instance:
        // one synthesized subclass (named after the register block), one accessor each.
        var result = _transpiler.Transpile("""
            using MinuteOS.Attributes;
            [CppName("I2C_TypeDef")] public class I2C_TypeDef { public uint CR1; }
            [Peripheral("I2C1", "I2C1_BASE")]
            [Peripheral("I2C2", "I2C2_BASE")]
            [Peripheral("I2C3", "I2C3_BASE")]
            public static class I2c
            {
                [Inline] public static void Disable(this I2C_TypeDef self) { self.CR1 = 0; }
            }
            """, "I2C.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("class _I2C : public I2C_TypeDef", header);           // one type, from the block
        Assert.Contains("#define I2C1\tCM_PERIPHERAL(_I2C, I2C1_BASE)", header);
        Assert.Contains("#define I2C2\tCM_PERIPHERAL(_I2C, I2C2_BASE)", header);
        Assert.Contains("#define I2C3\tCM_PERIPHERAL(_I2C, I2C3_BASE)", header);
    }

    [Fact]
    public void Transpile_IndexedDriverReferenceType_ManyAccessorsOneNameableClass()
    {
        // The minuteOS linchpin: a nameable driver reference type (value class over
        // the block) that every numbered accessor points at, so a driver can hold any
        // instance by reference and use it at runtime. Repeat [Peripheral] on a value
        // class -> one class, one accessor each, all casting to it.
        var result = _transpiler.Transpile("""
            using MinuteOS.Attributes;
            [CppName("TIM_TypeDef")] public class TIM_TypeDef { public uint CR1; }
            [Peripheral("TIM1", "TIM1_BASE")]
            [Peripheral("TIM2", "TIM2_BASE")]
            [ByVal] public class TIM : TIM_TypeDef
            {
                [Inline] public void Enable() { CR1 |= 1; }
            }
            """, "TIM.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("class TIM : public TIM_TypeDef", header);        // the nameable reference type
        Assert.Contains("#define TIM1\tCM_PERIPHERAL(TIM, TIM1_BASE)", header);
        Assert.Contains("#define TIM2\tCM_PERIPHERAL(TIM, TIM2_BASE)", header);   // both cast to the one class
    }

    [Fact]
    public void Transpile_PartialClassMerge_ComposesGeneratedAndHandBehaviour()
    {
        // Composing a generated driver partial (base clause + accessor + generated
        // method) with a hand-written partial (behaviour) onto ONE emitted class.
        var result = _transpiler.Transpile("""
            using MinuteOS.Attributes;
            [CppName("TIM_TypeDef")] public class TIM_TypeDef { public uint CR1; public uint CNT; }
            // "generated" partial: the reference type + accessor + generated method
            [Peripheral("TIM1", "TIM1_BASE")]
            [ByVal] public partial class TIM : TIM_TypeDef { [Inline] public void EnableClock() { CR1 |= 1; } }
            // hand-written partial: behaviour
            [ByVal] public partial class TIM { [Inline] public uint Count() { return CNT; } }
            """, "TIM.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        // one class, both members present, one accessor
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(header, @"class TIM : public TIM_TypeDef"));
        Assert.Contains("void EnableClock()", header);   // from the generated partial
        Assert.Contains("unsigned Count()", header);      // from the hand partial
        Assert.Contains("#define TIM1\tCM_PERIPHERAL(TIM, TIM1_BASE)", header);
    }

    [Fact]
    public void Transpile_ChannelSubView_FoldingSwitchAndCrossFileMerge()
    {
        // A timer channel is a value view {register block + 1-based channel number};
        // register selection is a switch on the number (folds to one arm for a constant
        // channel). CH() lives in the channel file but merges into the driver partial
        // (the base-clause file, in another file), so that header must pull in the
        // channel's header for the by-value return type to be complete.
        var results = _transpiler.Transpile(new[]
        {
            new SourceFile("cmsis/TIM.g.cs",
                "using MinuteOS.Attributes; [CppName(\"TIM_TypeDef\")] public class TIM_TypeDef { public uint CCR1; public uint CCR2; }"),
            new SourceFile("TIMChannel.cs", """
                using MinuteOS.Attributes;
                public unsafe struct TimChannel
                {
                    readonly TIM_TypeDef? regs; readonly uint n;
                    [Inline] public TimChannel(TIM_TypeDef? regs, uint n) { this.regs = regs; this.n = n; }
                    [Inline] public void CompareValue(uint v)
                    {
                        switch (n) { case 1: regs.CCR1 = v; break; default: regs.CCR2 = v; break; }
                    }
                }
                [ByVal] public unsafe partial class TIM
                {
                    [Inline] public TimChannel CH(uint n) { return new TimChannel(this, n); }
                    [Inline] public TimChannel CH1() { return CH(1); }
                }
                """),
            new SourceFile("TIM.driver.g.cs", """
                using MinuteOS.Attributes;
                [Peripheral("TIM1", "TIM1_BASE")]
                [ByVal] public unsafe partial class TIM : TIM_TypeDef { }
                """),
        });

        var channel = results.First(r => r.OutputFiles.Any(f => f.RelativePath.Contains("TIMChannel")))
            .OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("switch (n)", channel);
        Assert.Contains("regs->CCR1 = v", channel);   // the switch selects the register by channel

        // CH merged into the driver class (the base-clause file), which now includes the
        // channel header so the by-value TimChannel return type is complete there.
        var driver = results.First(r => r.OutputFiles.Any(f => f.RelativePath.Contains("TIM.driver")))
            .OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("class TIM : public TIM_TypeDef", driver);
        Assert.Contains("TimChannel CH1()", driver);
        Assert.Contains("#include <TIMChannel.h>", driver);
    }

    [Fact]
    public void Transpile_ChannelDmaTable_FoldingRequestPerTimerAndChannel()
    {
        // The per-(timer, channel) DMA table: a generated partial on the channel value
        // type, keyed on the timer base + channel number, returning ClaimChannel({...}).
        // The {dma, ch, map} request is a braced init list; a constant timer+channel
        // folds the nested if/switch to one ClaimChannel call.
        var result = _transpiler.Transpile("""
            using MinuteOS;
            using MinuteOS.Attributes;
            [CppName("TIM_TypeDef")] public class TIM_TypeDef { public uint CCR1; }
            [CppName("DMAChannel")] public class DMAChannel { }
            public static class D { [CppName("DMA::ClaimChannel")] public static DMAChannel? ClaimChannel(byte[] s) => null; }
            [ByVal] public unsafe partial class TimChannel
            {
                readonly TIM_TypeDef? regs; readonly uint n;
                [CppName("TIM1_BASE")] static nuint TIM1_BASE => 0;
                [Inline] public DMAChannel? Dma()
                {
                    nuint b = (nuint)Ptr.Of(regs);
                    if (b == TIM1_BASE) { switch (n) { case 1: return D.ClaimChannel([0, 2, 7]); } }
                    return null;
                }
            }
            """, "TIMChannel.dma.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("switch (n)", header);
        // the {dma, ch, map} request emits as a braced init list into the real ClaimChannel
        Assert.Contains("return DMA::ClaimChannel({ 0, 2, 7 });", header);
    }

    [Fact]
    public void Transpile_InitCollection_GeneratesOrderedWholeProgramInitUnit()
    {
        // [Init] methods are collected across the whole compilation into one
        // generated minuteos_init() of direct calls - ascending [Init(order)], ties
        // by qualified name. The transpiler-freedom replacement for linker-section
        // function registries. Emitted only when something registers.
        var results = _transpiler.Transpile(new[]
        {
            new SourceFile("Board.cs", """
                using MinuteOS.Attributes;
                public static class Board
                {
                    [Init(-10)] public static void Early() { }
                    [Init] public static void Mid() { }
                }
                """),
            new SourceFile("App.cs", """
                using MinuteOS.Attributes;
                public static class App { [Init(10)] public static void Late() { } }
                """),
        });

        var init = results[^1].OutputFiles.First(f => f.RelativePath.EndsWith("__init.g.cpp")).Content;
        Assert.Contains("#include <Board.h>", init);
        Assert.Contains("#include <App.h>", init);
        var early = init.IndexOf("Board::Early();");
        var mid = init.IndexOf("Board::Mid();");
        var late = init.IndexOf("App::Late();");
        Assert.True(0 < early && early < mid && mid < late);   // deterministic order
        // the companion header declares the entry the startup binds to
        Assert.Contains("extern \"C\" void minuteos_init();",
            results[^1].OutputFiles.First(f => f.RelativePath.EndsWith("__init.g.h")).Content);

        // no [Init] anywhere -> no generated unit (single-file transpiles unaffected)
        var none = _transpiler.Transpile("[ByVal] public class P { }", "P.cs");
        Assert.DoesNotContain(none.OutputFiles, f => f.RelativePath.Contains("__init"));
    }

    [Fact]
    public void Transpile_ConditionAwait_LowersAsBranch()
    {
        // `while (await X(...))` / `for (...; await X(...); ...)`: the awaited value
        // is consumed directly as the loop branch (no temp), and the false arm is
        // the loop exit. Works in the default switch emission.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                uint sig; uint n;
                public async Task M()
                {
                    while (await Async.WaitMask(ref sig, ~0u, 1u, Timeout.Ticks(100)))
                    {
                        await Async.DelayTicks(5);
                        n += 1;
                    }
                    for (uint i = 0; await Async.WaitMaskNot(ref sig, ~0u, i); i++) { n += i; }
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // inline-completion branch and resume-path branch both present
        Assert.Contains("if (__r.u.value) { [[clang::musttail, gnu::musttail]] return s", cpp);
        Assert.Contains("if (_ASYNC_RES_VALUE(__in)) { [[clang::musttail, gnu::musttail]] return s", cpp);
    }

    [Fact]
    public void Transpile_AwaitExpressionDecomposition_ShortCircuitBecomesStates()
    {
        // Multiple awaits inside one expression: awaits hoist into synthesized frame
        // temps (__xN), comparisons combine the temps, and ||/&& lower to branch
        // states so the right side's awaits run only when the left doesn't decide.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                uint n;
                async Task<uint> X() { await Async.DelayTicks(1); return 1; }
                async Task<uint> Y() { await Async.DelayTicks(1); return 2; }
                async Task<bool> Z() { await Async.DelayTicks(1); return true; }
                async Task<bool> Q() { await Async.DelayTicks(1); return false; }
                public async Task M()
                {
                    for (; await X() < await Y() || await Z() && await Q(); ) { n += 1; }
                    uint v = await X() + await Y();
                    n = v;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("__x", cpp);                                   // synthesized frame temps
        // every awaited value lands in a synthesized temp (inline from __r, resumed
        // from __in - results ride registers, there is no frame scratch to park in)
        Assert.Matches(@"auto&& __t\d+ = f\.\w*__x\d+ < f\.\w*__x\d+;", cpp);
        Assert.Matches(@"= f\.\w*__x\d+ \+ f\.\w*__x\d+;", cpp);
        // the || branch: left result true skips the right side's states entirely
        Assert.Matches(@"if \(f\.\w*__x\d+\) \{ \[\[clang::musttail, gnu::musttail\]\] return s\d+\(__base, __in\); \} else \{ \[\[clang::musttail, gnu::musttail\]\] return s\d+\(__base, __in\); \}", cpp);
        // The `||` result temp is branched on (the loop condition) AND assigned from
        // the `&&` result temp, so the two must not share a slot: a self-assignment
        // `f.X = (f.X)` is the signature of a liveness analysis that missed the branch
        // read and wrongly coalesced them.
        Assert.DoesNotMatch(@"(f\.\w+) = \(\1\);", cpp);
    }

    [Fact]
    public void Transpile_AwaitExpressionDecomposition_SameTypedSiblingsKeepDistinctSlots()
    {
        // Sibling awaited arguments of the same type live simultaneously in the final
        // call and must NOT share a frame slot. The read of each temp happens where the
        // assembled call is emitted (the last state), not where its own await resolved -
        // recording it in the resolve state gave the temps disjoint ranges, coalesced
        // them, and passed the second value for both arguments.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                async Task<uint> A() { await Async.DelayTicks(1); return 1; }
                async Task<uint> B() { await Async.DelayTicks(1); return 2; }
                async Task<uint> C() { await Async.DelayTicks(1); return 3; }
                static void Sink3(uint a, uint b, uint c) { }
                public async Task M() => Sink3(await A(), await B(), await C());
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // Each awaited argument lives in its own temp through the final call. The
        // call must reference three distinct temp slots, never the same one twice -
        // the signature of the sibling-coalesce corruption.
        var call = System.Text.RegularExpressions.Regex.Match(cpp, @"Sink3\(([^;]*?)\);");
        Assert.True(call.Success, "Sink3 call not found");
        var temps = System.Text.RegularExpressions.Regex.Matches(call.Groups[1].Value, @"f\.\w*__x\d+");
        Assert.Equal(3, temps.Count);
        Assert.Equal(3, temps.Select(t => t.Value).Distinct().Count());
    }

    [Fact]
    public void Transpile_FramedLocals_SameNameInDisjointScopes_DoNotCollide()
    {
        // Two locals both named `x` in disjoint sibling scopes are distinct symbols;
        // keying the frame analysis on the bare name conflated them and crashed the
        // vars->symbol map. Each gets its own disambiguated raw slot (and may coalesce
        // since the scopes don't overlap) - the transpile must not throw.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                async Task<int> A() { await Async.DelayTicks(1); return 1; }
                static void Use(int v) { }
                public async Task M()
                {
                    { int x = await A(); Use(x); await A(); Use(x); }
                    { int x = await A(); Use(x); await A(); Use(x); }
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("__frame_W_M", cpp);   // framed without crashing
    }

    [Fact]
    public void Transpile_AwaitInForIncrementor_IsRejected()
    {
        // The initializer/incrementor are emitted inline (not state-lowered), so an
        // await there would reach the sync translator as raw `await(...)` macro text -
        // reject with a clear diagnostic instead of emitting non-compiling C++.
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                async Task<int> Next(int i) { await Async.DelayTicks(1); return i + 1; }
                static void Use(int i) { }
                public async Task M()
                {
                    for (int i = 0; i < 3; i = await Next(i)) { Use(i); }
                }
            }
            """, "W.cs"));
        Assert.Contains("for-loop", ex.Message);
    }

    private const string ResultWorld = """
        using System.Threading.Tasks;
        using MinuteOS;
        public enum Mode : byte { Off, On }
        [ByVal] public class Base { public uint a; }
        [ByVal] public class Derived : Base { public virtual uint V() { return 1; } }
        [ByVal] public class W
        {
            static uint n;
            W? peer; Derived? derived; Mode mode; object? any;
            async Task<W?> Make() { await Async.DelayTicks(1); return peer; }
            async Task<Mode> Pick() { await Async.DelayTicks(1); return Mode.On; }
            async Task<object?> Any() { await Async.DelayTicks(1); return any; }
            async Task<uint> R() { await Async.DelayTicks(1); return 1; }

        """;

    [Theory]
    [InlineData("peer = await Make();", "__self->peer = (W*)__r.u.value; }", "__self->peer = (W*)_ASYNC_RES_VALUE(__in);")]
    [InlineData("W? p = await Make(); peer = p;", "f.p = (W*)__r.u.value; }", "f.p = (W*)_ASYNC_RES_VALUE(__in);")]
    [InlineData("if (await Make() != null) n = 1;", "f.__x0 = (W*)__r.u.value; }", "f.__x0 = (W*)_ASYNC_RES_VALUE(__in);")]
    [InlineData("mode = await Pick();", "__self->mode = (Mode)__r.u.value; }", "__self->mode = (Mode)_ASYNC_RES_VALUE(__in);")]
    [InlineData("any = await Any();", "__self->any = (void*)__r.u.value; }", "__self->any = (void*)_ASYNC_RES_VALUE(__in);")]
    [InlineData("uint mine = 0; mine += await R(); n = mine;", "f.mine += (unsigned)__r.u.value; }", "f.mine += (unsigned)_ASYNC_RES_VALUE(__in);")]
    public void Transpile_AwaitedResult_IsReadAsItsType(string statement, string inline, string resumed)
    {
        var cpp = _transpiler.Transpile(ResultWorld + "public async Task M() { " + statement + " }\n}", "W.cs")
            .OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains(inline, cpp);
        Assert.Contains(resumed, cpp);
    }

    [Theory]
    [InlineData("async Task<Base?> Up() { await Async.DelayTicks(1); return derived; }")]
    [InlineData("async Task<Derived?> D() { await Async.DelayTicks(1); return derived; } async Task<Base?> Up() { return await D(); }")]
    public void Transpile_PointerConvertedAtAnAsyncReturn_FailsLoud(string members)
        => Assert.Contains("which cannot convert a pointer",
            Assert.Throws<TranspileException>(() => _transpiler.Transpile(ResultWorld + members + "\n}", "W.cs")).Message);

    [Theory]
    [InlineData("async Task<uint> Z() { await Async.DelayTicks(1); return default; }", "(intptr_t)((unsigned){})")]
    [InlineData("async Task<W?> Z() { await Async.DelayTicks(1); return default; }", "(intptr_t)((W*){})")]
    [InlineData("async Task<W?> Z() { await Async.DelayTicks(1); return this; }", "(intptr_t)(__self)")]
    [InlineData("async Task<uint> Z() { return default; }", "(intptr_t)((unsigned){})")]
    [InlineData("async Task<uint> Z() => default;", "(intptr_t)((unsigned){})")]
    [InlineData("async System.Threading.Tasks.Task<W?> Z() { await Async.DelayTicks(1); return default; }", "(intptr_t)((W*){})")]
    [InlineData("Maker<W?> Z() { return default; }", "Z() { return {}; }")]
    public void Transpile_AsyncReturn_IsItsTasksResult(string member, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile(ResultWorld + member + "\n}\npublic struct Maker<T> { }", "W.cs")
            .OutputFiles.Select(f => f.Content)));

    [Theory]
    [InlineData("async Task<long> Wide() { await Async.DelayTicks(1); return 1; }", "`long`")]
    [InlineData("async Task<ulong> Wide() { return 1; }", "`ulong`")]
    [InlineData("async Task<float> Wide() { await Async.DelayTicks(1); return 1; }", "`float`")]
    [InlineData("async Task<double> Wide() { await Async.DelayTicks(1); return 1; }", "`double`")]
    [InlineData("async Task<Pair> Wide() { await Async.DelayTicks(1); return default; }", "`Pair`")]
    [InlineData("async Task<Base> Wide() { await Async.DelayTicks(1); return new Base(); }", "`Base`")]
    [InlineData("async Task<Big> Wide() { await Async.DelayTicks(1); return Big.A; }", "`Big`")]
    [InlineData("async Task<uint[]> Wide() { await Async.DelayTicks(1); return default; }", "`uint[]`")]
    [InlineData("async Task<string?> Wide() { await Async.DelayTicks(1); return null; }", "`string?`")]
    [InlineData("public class H<T> { public async Task<T> Wide(T a) { await Async.DelayTicks(1); return a; } }", "`T`")]
    [InlineData("public class H<T> { public async Task<T?> Wide(T? a) { await Async.DelayTicks(1); return a; } }", "`T?`")]
    [InlineData("Task<long> Wide() { return Task.FromResult(1L); }", "`long`")]
    [InlineData("[Worker] async Task<long> Wide() { await Async.DelayTicks(1); return 1; }", "`long`")]
    [InlineData("async Task Reads() { long v = await radio.Wait(1); n = (uint)v; }", "`radio.Wait(1)`")]
    [InlineData("async Task Throws() { await Async.DelayTicks(1); throw new Fault(big); }", "`big`")]
    public void Transpile_ValueWiderThanTheResultWord_FailsLoud(string member, string named)
    {
        var message = Assert.Throws<TranspileException>(() => _transpiler.Transpile(ResultWorld + member + """

            Radio? radio; long big;
            }
            public struct Pair { public int a; public int b; }
            public enum Big : long { A }
            [CppName("Radio")] public class Radio { [AsyncOnce] public extern Task<long> Wait(int ms); }
            [Exception] [ByVal] public class Fault : System.Exception { public Fault(long code) { } }
            """, "W.cs")).Message;
        Assert.Contains("through the async result word", message);
        Assert.Contains(named, message);
        Assert.Contains("W.cs: (", message);
    }

    [Theory]
    [InlineData("bool")]
    [InlineData("char")]
    [InlineData("sbyte")]
    [InlineData("ushort")]
    [InlineData("nint")]
    [InlineData("nuint")]
    [InlineData("Mode")]
    [InlineData("object")]
    [InlineData("W?")]
    public void Transpile_ResultOfOneWord_IsAccepted(string type)
        => _transpiler.Transpile(ResultWorld + $"async Task<{type}> One() {{ await Async.DelayTicks(1); return default; }}\n}}", "W.cs");

    [Fact]
    public void Transpile_UnsupportedAwait_KeepsItsOwnRefusal()
        => Assert.Contains("awaiting a native method", Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            ResultWorld + "async Task M() { long v = await Task.FromResult(5L); n = (uint)v; }\n}", "W.cs")).Message);

    [Fact]
    public void Transpile_FinalAwaitInExpression_LandsInTempOnBothPaths()
    {
        // An awaited value inside an expression lands in a synthesized temp on BOTH
        // completion paths - inline from __r, resumed from __in. (Results ride
        // registers; there is no frame scratch word to park a "final" await in.)
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                Task<int> Gsync() => Task.FromResult(41);
                static void Use(int v) { }
                public async Task M()
                {
                    int y = await Gsync() + 1;
                    Use(y);
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("f.__x0 = (int)__r.u.value; }", cpp);
        Assert.Contains("f.__x0 = (int)_ASYNC_RES_VALUE(__in);", cpp);
        Assert.Contains("auto&& __t0 = f.__x0 + 1;", cpp);
        Assert.Contains("int y = __t0;", cpp);
    }

    [Fact]
    public void Transpile_ComplexLvalueAwaitStore_KeepsIndexLiveAcrossAwait()
    {
        // `arr[i] = await F()` reads `i` as the index in the store, emitted after the
        // await. That read must be recorded or `i`'s slot is considered free across the
        // await and coalesces with a same-typed value live there - corrupting the index.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                int[] arr;
                async Task<int> F() { await Async.DelayTicks(1); return 5; }
                static int Sync() => 9;
                static void Use(int v) { }
                public async Task M(int i)
                {
                    int k = Sync();
                    arr[i] = await F();
                    Use(k);
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // i and k must occupy distinct slots (no shared `_i_k` merge).
        Assert.DoesNotContain("_i_k", cpp);
        Assert.Matches(@"int i; int k;|int k; int i;", cpp);
    }

    [Fact]
    public void Transpile_SplitAsyncStates_StatesAreFrameFunctions()
    {
        // Each state is a static member of the (befriended) frame struct with the
        // _drState shape, transitions are tail calls forwarding __in, and there is
        // no step thunk and no AsyncSpec.
        var transpiler = new TranspilerDriver(new TranspilerOptions
        {
            AsyncRuntimeInclude = "kernel2/async_transpiled.h",
            AsyncAbiInclude = "kernel2/abi.h",
        });
        var result = transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                uint sig; uint total;
                uint Step() { return 2; }
                public async Task M()
                {
                    while (await Async.WaitMask(ref sig, ~0u, 1u, Timeout.Ticks(50)))
                    {
                        await Async.DelayTicks(5);
                        total += Step();
                    }
                }
            }
            """, "W.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("friend struct __frame_W_M;", header);            // states reach privates
        Assert.DoesNotContain("_M_step", header);                          // no thunk declared
        Assert.Contains("static async_res_t s0(void* __base, async_res_t __in);", cpp);
        Assert.Contains("async_res_t __frame_W_M::s0(void* __base, [[maybe_unused]] async_res_t __in)", cpp);
        Assert.Matches(@"return s\d+\(__base, __in\);", cpp);              // tail-call transitions
        Assert.Contains("__self->sig", cpp);                               // implicit this via __self
        Assert.Contains("__self->total += __self->Step();", cpp);          // instance method call too
        Assert.DoesNotContain("AsyncSpec", cpp);                           // no spec statics at all
        Assert.DoesNotContain("switch (__state)", cpp);
    }

    [Fact]
    public void Transpile_AsyncRuntimeIncludes_AreConfigurable()
    {
        // A C#-first tree (minuteos2) supplies its own async ABI floor: the runtime
        // include (emitted .cpp) and the ABI include (emitted headers) both follow
        // options; the defaults stay 1.x-interop (kernel/async_transpiled.h, kernel/async.h).
        var transpiler = new TranspilerDriver(new TranspilerOptions
        {
            AsyncRuntimeInclude = "kernel2/async_transpiled.h",
            AsyncAbiInclude = "kernel2/abi.h",
        });
        var result = transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                public async Task M() { await Async.DelayTicks(5); }
            }
            """, "W.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("#include <kernel2/abi.h>", header);
        Assert.DoesNotContain("kernel/async.h", header);
        Assert.Contains("#include <kernel2/async_transpiled.h>", cpp);
        Assert.DoesNotContain("kernel/async_transpiled.h", cpp.Replace("kernel2/async_transpiled.h", ""));
    }

    [Fact]
    public void Transpile_HandlerCollection_GeneratesFullVectorTable()
    {
        // [Handler(slot)] methods across the program become one generated flash
        // vector table: initial SP, direct entries at their slots, default-handler
        // fill between. Slot 1 (reset) is mandatory; duplicate slots fail hard.
        var results = _transpiler.Transpile(new[]
        {
            new SourceFile("Startup.cs", """
                using MinuteOS.Attributes;
                public static class Startup { [Handler(1)] public static void Reset() { for (;;) { } } }
                """),
            new SourceFile("App.cs", """
                using MinuteOS.Attributes;
                public static class App { [Handler(15)] public static void Tick() { } }
                """),
        });

        var vectors = results[^1].OutputFiles.First(f => f.RelativePath.EndsWith("__vectors.g.cpp")).Content;
        Assert.Contains("(void*)&__stack_end,", vectors);
        Assert.Contains("(void*)&Startup::Reset,   // 1", vectors);
        Assert.Contains("(void*)&App::Tick,   // 15", vectors);
        Assert.Equal(13, System.Text.RegularExpressions.Regex.Matches(vectors, @"minuteos_default_handler,").Count); // slots 2..14
        Assert.Contains("section(\".isr_vector\")", vectors);

        // no reset handler -> hard failure, not a silently unbootable image
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            "using MinuteOS.Attributes; public static class A { [Handler(15)] public static void T() { } }", "A.cs"));
        Assert.Contains("reset", ex.Message);
    }

    [Fact]
    public void Transpile_VolatileField_PassesThrough()
    {
        // C# volatile carries MMIO/ISR-shared access semantics straight to C++ -
        // on instance fields (C#-defined register blocks) and static definitions.
        var result = _transpiler.Transpile("""
            [ByVal] public class Regs { public volatile uint CTRL; }
            public static class P { static volatile uint ticks; public static uint T() { return ticks; } }
            """, "V.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("volatile unsigned CTRL;", header);
        Assert.Contains("static volatile unsigned ticks;", header);
        Assert.Contains("volatile unsigned P::ticks;", cpp);
    }

    [Fact]
    public void Transpile_PlacementAttributes_SectionUsedWeakOnDefinitions()
    {
        // [Section]/[Used]/[Weak] land on the .cpp *definition* (where GCC wants
        // them); the in-class declaration stays clean. A non-constexpr static array
        // with an initializer declares `static T x[];` in-class and defines out of
        // line - the vector-table shape.
        var result = _transpiler.Transpile("""
            using MinuteOS.Attributes;
            public static unsafe class Startup
            {
                [Used] public static void ResetHandler() { for (;;) { } }
                static int faults;
                [Weak] public static void NmiHandler() { faults += 1; }
                [Used, Section(".isr_vector")]
                static readonly void*[] Vectors = { (void*)(delegate*<void>)&ResetHandler };
            }
            """, "Startup.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("static void* Vectors[];", header);          // clean in-class declaration
        Assert.DoesNotContain("attribute", header);
        Assert.Contains("__attribute__((used, section(\".isr_vector\"))) void* Startup::Vectors[] = { (void*)(void (*)())&ResetHandler };", cpp);
        Assert.Contains("__attribute__((used)) void Startup::ResetHandler()", cpp);
        Assert.Contains("__attribute__((weak)) void Startup::NmiHandler()", cpp);
    }

    // A non-GNU backend spelling attributes differently, to prove the emitter
    // asks the backend rather than hardcoding GNU syntax.
    private sealed class FakeBackend : CppBackend
    {
        public override string Name => "fake";
        public override string AlwaysInline => "FORCEINLINE ";
        public override string MustTail => "MUSTTAIL";
        public override string Placement(bool used, bool weak, string? section)
            => used || weak || section != null ? "/*place*/ " : "";
    }

    [Fact]
    public void Transpile_Backend_ControlsAttributeSpelling()
    {
        var opts = new TranspilerOptions { Backend = new FakeBackend() };
        var result = new TranspilerDriver(opts).Transpile("""
            using MinuteOS.Attributes;
            public static unsafe class S
            {
                [Inline] public static int Hot() { int x = 1; return x; }
                [Used] public static void R() { for (;;) { } }
            }
            """, "S.cs");

        var all = string.Concat(result.OutputFiles.Select(f => f.Content));
        Assert.Contains("FORCEINLINE ", all);               // [Inline] used the backend
        Assert.Contains("/*place*/ void S::R()", all);      // [Used] used the backend
        Assert.DoesNotContain("__attribute__", all);        // no GNU spelling leaked
    }

    [Fact]
    public void Backend_Resolve_UnknownName_Throws()
    {
        Assert.Equal(CppBackend.Default, CppBackend.Resolve(null));
        Assert.Equal(CppBackend.Default, CppBackend.Resolve("clang"));
        Assert.Throws<TranspileException>(() => CppBackend.Resolve("msvc"));
    }

    [Fact]
    public void Transpile_RegisterFieldView_ComposeRmwSingleFieldAndRead()
    {
        // A [RegisterFields] view names one register's fields; members lower through
        // the CMSIS _Pos/_Msk defines. `new() { ... }` is one composed store (unlisted
        // fields zero), self-`with` is one MODMASK (unlisted fields preserved), a
        // single-field write is a single-field MODMASK, and a read is a masked extract.
        var result = _transpiler.Transpile("""
            using MinuteOS.Attributes;
            [CppName("uint32_t")]
            [RegisterFields("TIM_CCMR1")]
            public struct TIM_CCMR1_bits
            {
                public uint OC1M { get => 0; set { } }
                public uint OC1PE { get => 0; set { } }
                public static implicit operator uint(TIM_CCMR1_bits v) => 0;
                public static implicit operator TIM_CCMR1_bits(uint v) => default;
            }
            [CppName("TIM_TypeDef")] public class TIM_TypeDef
            {
                [Include("base/bitfields.h")] public TIM_CCMR1_bits CCMR1;
                [CppName("CCMR1")] public uint CCMR1_raw;
            }
            public static unsafe class Probe
            {
                public static void Compose(TIM_TypeDef? t) { t.CCMR1 = new() { OC1M = 6, OC1PE = 1 }; }
                public static void Rmw(TIM_TypeDef? t) { t.CCMR1 = t.CCMR1 with { OC1M = 6 }; }
                public static void Rmw2(TIM_TypeDef? t) { t.CCMR1 = t.CCMR1 with { OC1M = 6, OC1PE = 1 }; }
                public static uint With(TIM_TypeDef? t) { return t.CCMR1 with { OC1M = 5 }; }
                public static uint With2(TIM_TypeDef? t, uint x) { return t.CCMR1 with { OC1M = x + 1, OC1PE = 1 }; }
                public static uint With0(TIM_TypeDef? t) { return t.CCMR1 with { }; }
                public static bool WithUnder(TIM_TypeDef? t) { return (uint)(t.CCMR1 with { OC1PE = 1 }) == 2; }
                public static void One(TIM_TypeDef? t) { t.CCMR1.OC1PE = 1; }
                public static uint Read(TIM_TypeDef? t) { return t.CCMR1.OC1M; }
                public static bool Is(TIM_TypeDef? t) { return t.CCMR1.OC1M + 1 == 7; }
            }
            """, "Probe.cs");

        var all = string.Join("\n", result.OutputFiles.Select(f => f.Content));
        // composed store: both fields positioned+masked, OR'd into one assignment
        Assert.Contains("t->CCMR1 = ((6 << TIM_CCMR1_OC1M_Pos) & TIM_CCMR1_OC1M_Msk) | ((1 << TIM_CCMR1_OC1PE_Pos) & TIM_CCMR1_OC1PE_Msk);", all);
        // whole-register RMW: the idiomatic single MODMASK
        Assert.Contains("MODMASK(t->CCMR1, TIM_CCMR1_OC1M_Msk, (6 << TIM_CCMR1_OC1M_Pos) & TIM_CCMR1_OC1M_Msk);", all);
        Assert.Contains("MODMASK(t->CCMR1, TIM_CCMR1_OC1M_Msk | TIM_CCMR1_OC1PE_Msk, "
            + "((6 << TIM_CCMR1_OC1M_Pos) & TIM_CCMR1_OC1M_Msk) | ((1 << TIM_CCMR1_OC1PE_Pos) & TIM_CCMR1_OC1PE_Msk));", all);
        // a view derived from another: the listed fields cleared, then set
        Assert.Contains("return (t->CCMR1 & ~TIM_CCMR1_OC1M_Msk) | ((5 << TIM_CCMR1_OC1M_Pos) & TIM_CCMR1_OC1M_Msk);", all);
        Assert.Contains("return (t->CCMR1 & ~(TIM_CCMR1_OC1M_Msk | TIM_CCMR1_OC1PE_Msk)) | (((x + 1) << TIM_CCMR1_OC1M_Pos) & TIM_CCMR1_OC1M_Msk)"
            + " | ((1 << TIM_CCMR1_OC1PE_Pos) & TIM_CCMR1_OC1PE_Msk);", all);
        Assert.Contains("With0(TIM_TypeDef* t) { return t->CCMR1; }", all);
        Assert.Contains("return (unsigned)((t->CCMR1 & ~TIM_CCMR1_OC1PE_Msk) | ((1 << TIM_CCMR1_OC1PE_Pos) & TIM_CCMR1_OC1PE_Msk)) == 2;", all);
        // single-field write: single-field MODMASK
        Assert.Contains("MODMASK(t->CCMR1, TIM_CCMR1_OC1PE_Msk, (1 << TIM_CCMR1_OC1PE_Pos) & TIM_CCMR1_OC1PE_Msk);", all);
        // read: masked extract
        Assert.Contains("return (t->CCMR1 & TIM_CCMR1_OC1M_Msk) >> TIM_CCMR1_OC1M_Pos;", all);
        // the extract is a shift: it is grouped where an operator around it binds tighter
        Assert.Contains("return ((t->CCMR1 & TIM_CCMR1_OC1M_Msk) >> TIM_CCMR1_OC1M_Pos) + 1 == 7;", all);
        // the raw alias stays a duck-typed access to the same register
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("#include <base/bitfields.h>", header);   // [Include] rides the viewed field
    }

    [Fact]
    public void Transpile_PeripheralFamily_EmitsFunctionLikeAccessor()
    {
        // A multi-instance peripheral (GPIOA, GPIOB, ...) exposes a function-like
        // accessor at a computed base; #undef clears any prior definition of the
        // bare name, and the macro keeps its parameter.
        var result = _transpiler.Transpile("""
            using MinuteOS.Attributes;
            [CppName("GPIO_TypeDef")] public class Regs { public uint BSRR; }
            [Peripheral("GPIO_P(n)", "GPIOA_BASE + (GPIOB_BASE - GPIOA_BASE) * (n)")]
            [ByVal] public class GPIOPort : Regs { public void Set(uint m) { BSRR = m; } }
            """, "GPIOPort.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("#undef GPIO_P", header);   // bare name, not GPIO_P(n)
        Assert.Contains("#define GPIO_P(n)\tCM_PERIPHERAL(GPIOPort, GPIOA_BASE + (GPIOB_BASE - GPIOA_BASE) * (n))", header);
    }

    [Theory]
    [InlineData("System.Span<int> s = stackalloc int[n + 1]; return s.Length;", "int __at_s[n + 1]; Span<int> s = { __at_s, sizeof(__at_s) / sizeof(int) };")]
    [InlineData("System.ReadOnlySpan<byte> s = stackalloc byte[4]; return s.Length;", "uint8_t __at_s[4]; ReadOnlySpan<uint8_t> s = { __at_s, sizeof(__at_s) / sizeof(uint8_t) };")]
    public void Transpile_StackAllocTakenAsASpan_IsAnArrayAndTheViewOfIt(string body, string emitted)
        => Assert.Contains(emitted, _transpiler.Transpile("public class W { static int M(int n) { " + body + " } }", "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content);

    [Theory]
    [InlineData("int* p = stackalloc int[2]; p[0] = n; return p[0];", "int p[2];")]
    [InlineData("int* p = stackalloc int[2]; p[1] = n; p++; return p[0];", "int __at_p[2]; int* p = __at_p;")]
    public void Transpile_StackAllocTakenAsAPointer_StandsBesideTheArrayWhereItIsWrittenTo(string body, string emitted)
        => Assert.Contains(emitted, _transpiler.Transpile("public unsafe class W { static int M(int n) { " + body + " } }", "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content);

    [Fact]
    public void Transpile_StaticMemberOfAnExtensionBlock_HasNoReceiver()
    {
        var cpp = string.Concat(_transpiler.Transpile("""
            [ByVal] public class It { public int v; }
            public static class X
            {
                static int held;
                extension(It) { public static int Twice(int a) { int b = a; return b + b; } public static int Held { get => held; set => held = value; } }
            }
            public class W { static int F() { It.Held = 3; return It.Twice(4) + It.Held; } }
            """, "W.cs").OutputFiles.Select(f => f.Content));
        Assert.Contains("static int Twice(int a);", cpp);
        Assert.Contains("int X::Twice(int a)", cpp);
        Assert.Contains("X::Held(3);", cpp);
        Assert.Contains("X::Twice(4)", cpp);
        Assert.Contains("X::Held()", cpp);
    }

    [Fact]
    public void Transpile_IfDefined_GatesTheDefinitionAndTheTeardown()
    {
        var files = _transpiler.Transpile("""
            using MinuteOS.Attributes;
            public class Seg { public uint n; public Seg(uint a) { n = a; } }
            public class W {
                [IfDefined("X")] [Owned] Seg? cur;
                [Owned] Seg? two;
                [IfDefined("X")] static int count = 3;
                [IfDefined("X")] static readonly Seg first = new Seg(1);
                [IfDefined("X")] public void Fill(uint n) { uint m = n + 1; cur = new Seg(m); }
            }
            """, "W.cs").OutputFiles;
        var header = files.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("inline void W::__drop(W* p) { \n#if X\nif (p->cur) ::MemPoolGet<Seg>()->Free(p->cur);\n#endif\n if (p->two) ::MemPoolGet<Seg>()->Free(p->two); }", header);
        var cpp = System.Text.RegularExpressions.Regex.Replace(files.First(f => f.RelativePath.EndsWith("W.cpp")).Content, @"#line.*\n", "");
        Assert.Contains("#if X\nint W::count = 3;\n#endif\n", cpp);
        Assert.Contains("void W::__cctor()\n{\n#if X\n    new (first) Seg(1);\n#endif\n}\n", cpp);
        Assert.Matches(@"#if X\nvoid W::Fill\(unsigned n\)\n\{[^#]*\}\n\s*#endif", cpp);
    }

    [Fact]
    public void Transpile_IfDefinedMacroDeferInline_EmitGpioAccessorShape()
    {
        // The GPIO per-part boilerplate: [IfDefined] gates a member on a native macro,
        // [CppMacro] emits an alias, and [DeferInline] defines a method after a later
        // sibling it dereferences (Pin holds a Port* whose registers it touches).
        var result = _transpiler.Transpile("""
            using MinuteOS;
            using MinuteOS.Attributes;
            [CppName("GPIO_TypeDef")] public unsafe class Regs { public uint BSRR; }
            [ByVal] public unsafe class Pin
            {
                Port? port; uint mask;
                [Constexpr] public Pin(Port? p, uint m) { port = p; mask = m; }
                [DeferInline, Const] public void Set() { port.BSRR = mask; }
            }
            [Peripheral("GPIO_P(n)", "B + n")]
            [CppMacro("PA", "GPIOPort::A", "GPIOA_BASE")]
            [ByVal] public unsafe class Port : Regs
            {
                [IfDefined("GPIOA_BASE")] public static Pin A(int n) => new Pin(null, (uint)n);
            }
            """, "Port.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("class Pin;", header);                       // fwd-decl in a global-namespace file
        Assert.Contains("void Set() const;", header);                // declared in-class
        Assert.Contains("__attribute__((always_inline, artificial)) inline void Pin::Set() const", header); // defined after Port
        Assert.Contains("port->BSRR = mask;", header);
        Assert.Contains("#if GPIOA_BASE", header);
        Assert.Contains("#endif", header);
        Assert.Contains("#if GPIOA_BASE\n#define PA\tGPIOPort::A\n#endif", header.Replace("\r\n", "\n"));
        // the DeferInline definition sits after the Port class, not before Pin
        Assert.True(header.IndexOf("class Port") < header.IndexOf("__attribute__((always_inline, artificial)) inline void Pin::Set"));
    }

    [Theory]
    [InlineData("public static int F(int x = 3) => Late.G() + x;", "static int F(int x = 3);", "inline int Early::F(int x) { return Late::G() + x; }")]
    [InlineData("public int P { get => Late.G(); set => v = value + Late.G(); }", "int P() const;", "inline int Early::P() const { return Late::G(); }")]
    [InlineData("public int P { get => Late.G(); set => v = value + Late.G(); }", "void P(int value);", "inline void Early::P(int value) { v = value + Late::G(); }")]
    [InlineData("public Early(int a) => v = Late.G() + a;", "explicit Early(int a);", "inline Early::Early(int a) { v = Late::G() + a; }")]
    [InlineData("public int this[int i] => Late.G() + i;", "int operator[](int i) const;", "inline int Early::operator[](int i) const { return Late::G() + i; }")]
    [InlineData("[Inline] public static int H(int a) { int b = Late.G(); return a + b; }", "static int H(int a);",
        "__attribute__((always_inline, artificial)) inline int Early::H(int a) { #line 3 \"W.cs\" int b = Late::G();")]
    [InlineData("public static int T<U>(U u) => Late.G();", "template<typename U> static int T(U u);", "template<typename U> int Early::T(U u) { return Late::G(); }")]
    [InlineData("public struct In<T> { public int H() => Late.G(); }", "int H();", "template<typename T> inline auto Early::In<T>::H() -> int { return Late::G(); }")]
    [InlineData("[IfDefined(\"X\")] public static int F() => Late.G();", "#if X static int F(); #endif", "#if X inline int Early::F() { return Late::G(); } #endif")]
    // the receiver of an extension block is a parameter
    [InlineData("} public static class Ext { extension(Late l) { public int One() => 1; }", "static int One(Late l);", "inline int Ext::One(Late l) { return 1; }")]
    // what a signature takes by value is as incomplete as what a body names
    [InlineData("public static int F(Late l) { return 1; }", "static int F(Late l);", "inline int Early::F(Late l) { return 1; }")]
    public void Transpile_BodyThatNamesALaterType_StandsBelowEveryType(string member, string declared, string defined)
    {
        var header = System.Text.RegularExpressions.Regex.Replace(_transpiler.Transpile("using MinuteOS.Attributes;\n[ByVal] public class Before { public static int G() { return 1; } }\n"
            + "public struct Early { public int v; public static int K() => Before.G(); " + member + " }\n"
            + "[ByVal] public class Late { public static int G() { return 1; } }", "W.cs")
            .OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content, @"\s+", " ");
        Assert.Contains(declared, header);
        Assert.Contains(defined, header);
        Assert.True(header.IndexOf("class Late {") < header.IndexOf(defined));
        // a body that names what is complete stays where it was
        Assert.Contains("static int K() { return Before::G(); }", header);
    }

    [Theory]
    [InlineData("public const int M = Late.N + 1;", "static constexpr int M = 5;")]
    [InlineData("public const long L = Late.N;", "static constexpr int64_t L = 4;")]
    [InlineData("public const byte B = Late.B; public const char C = Late.C;", "static constexpr uint8_t B = (uint8_t)200; static constexpr char C = (char)120;")]
    [InlineData("public const float F = Late.F; public const uint U = ~Late.U;", "static constexpr float F = 1.5f; static constexpr unsigned U = 4294967294u;")]
    [InlineData("public unsafe fixed byte at[Late.N * 2];", "uint8_t at[8];")]
    [InlineData("public int f = Late.N; public Early() { }", "int f = 4;")]
    [InlineData("public static int F(int x = Late.N) { return x; }", "static int F(int x = 4);")]
    [InlineData("[Constexpr] public static int K(int x) => Late.N * x;", "static constexpr int K(int x) { return 4 * x; }")]
    [InlineData("[Constexpr] static readonly int[] t = { Late.N, 2 };", "static constexpr int t[] = { 4, 2 };")]
    // one nested further down is as unfinished as one declared after the class
    [InlineData("public const int M = In.K; public struct In { public const int K = 3; }", "static constexpr int M = 3;")]
    // but not to what C++ reads with the class complete: a body, an instance field's initial value, a default argument
    [InlineData("public int f = In.K; public Early() { } public static int G(int x = In.K) => x + In.K; public struct In { public const int K = 3; }",
        "int f = Early::In::K; Early() { } static int G(int x = Early::In::K) { return x + Early::In::K; }")]
    // the widest constant around the name is the value
    [InlineData("public const int M = Before.N + Late.N;", "static constexpr int M = 5;")]
    // what is complete keeps its name
    [InlineData("public const int M = Before.N; public static int G() => Before.N + Late.G();", "static constexpr int M = Before::N;")]
    // and so does what a body placed below names
    [InlineData("public static long P() => Late.N + Late.G();", "inline int64_t Early::P() { return Late::N + Late::G(); }")]
    // the native side says what its constant is worth, and a gated one may not be there
    [InlineData("public const int M = Late.Nat + 1;", "static constexpr int M = NAT + 1;")]
    [InlineData("public const int M = Late.Gated;", "static constexpr int M = Late::Gated;")]
    public void Transpile_ConstantOfALaterType_IsWrittenAsItsValue(string member, string emitted)
        => Assert.Contains(emitted, System.Text.RegularExpressions.Regex.Replace(_transpiler.Transpile(
            "using MinuteOS.Attributes;\npublic class Before { public const int N = 1; }\npublic struct Early { " + member + " }\n"
            + "public class Late { public static int G() { return 1; } public const int N = 4; public const byte B = 200; public const char C = 'x'; public const float F = 1.5f; public const uint U = 1; "
            + "[CppName(\"NAT\")] public const int Nat = 7; [IfDefined(\"X\")] public const int Gated = 6; }", "W.cs")
            .OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content, @"\s+", " "));

    [Theory]
    // what a class holds by value, derives from or declares with: defined first
    [InlineData("public struct Early { public Late s; } public struct Late { public int v; }", "struct Late {", "struct Early {")]
    [InlineData("[ByVal] public class Early : Late { } [ByVal] public class Late { public int v; }", "class Late {", "class Early :")]
    [InlineData("public interface Early { Late Get(); } public enum Late { A, B }", "enum class Late {", "class Early {")]
    [InlineData("public class Early { public Late.In? p; } public class Late { public class In { } }", "class Late {", "class Early {")]
    // text that cannot move: a call in an initial value, a `[Constexpr]` body
    [InlineData("[ByVal] public class Early { public int x = Late.G(); } [ByVal] public class Late { public static int G() { return 1; } }", "class Late {", "class Early {")]
    [InlineData("public struct Early { [Constexpr] public static int K() => Late.G(); } public struct Late { [Constexpr] public static int G() => 1; }", "struct Late {", "struct Early {")]
    // a chain, and the namespaces it runs through
    [InlineData("namespace X { public struct Early { public Y.Mid m; } } namespace Y { public struct Mid { public Late l; } } public struct Late { public int v; }",
        "struct Late {", "namespace Y { struct Mid {")]
    [InlineData("namespace X { public struct Early { public Y.Mid m; } } namespace Y { public struct Mid { public Late l; } } public struct Late { public int v; }",
        "namespace Y { struct Mid {", "namespace X { struct Early {")]
    // nothing else moves a type: a pointer, a signature, a body that can be placed below, a constant written as its value
    [InlineData("[ByVal] public class Early { public Late? p; public static Late? Get(Late? l) { return l; } public static int F() => Late.G(); public const int M = Late.N; } "
        + "[ByVal] public class Late { public const int N = 4; public static int G() { return 1; } }", "class Early {", "class Late {")]
    // nor a pointer where text stays in the class, a static that is only declared there, a type argument of a base
    [InlineData("[ByVal] public class Early : Box<Late?> { public Late? p = null; public Late? P { get; set; } = null; public static Late s; Late? q; "
        + "[Constexpr] public Early(Late? l = null) { q = l; } } [ByVal] public class Box<T> { } [ByVal] public class Late { public int v; }", "class Early :", "class Late {")]
    // nor a constant written as its value, wherever it names an enum or a nested type; nor a pointer in a body that stays
    [InlineData("public struct Early { public const int M = (int)Late.E.B; public static int F(int k = (int)Late.E.B) { return k; } "
        + "[Constexpr] public static Late? Id(Late? l) => l != null ? l : null; } [ByVal] public class Late { public enum E { A, B } }", "struct Early {", "class Late {")]
    // a type that goes ahead of its place takes what it names along
    [InlineData("public class Early { public bool b = Late.s == null; } public interface Shape { int Get(); } public class Late { public static Late? s; public Shape? z; }",
        "class Shape {", "class Late {")]
    [InlineData("public class Early { public bool b = Late.s == null; } public interface Shape { int Get(); } public class Late { public static Late? s; public Shape? z; }",
        "class Late {", "class Early {")]
    // and stays where it is if it names what it would pass, though by a pointer: no need tells all a type rests on
    [InlineData("[ByVal] public class Early : Late { } [ByVal] public class Late { public Early? e; }", "class Early :", "class Late {")]
    [InlineData("public struct X { public T t; } public class U { public X x; } public struct T { public U? u; }", "struct X {", "struct T {")]
    // text in an attribute names a type too, and a type that defines a macro neither moves nor is passed
    [InlineData("public struct Early { public Late l; } public struct Late { public int v; public static int F([CppType(\"Early*\")] int p) => 0; }", "struct Early {", "struct Late {")]
    [InlineData("public struct Early { public Late l; } [CppMacro(\"PA\", \"7\")] public struct Late { public int v; }", "struct Early {", "struct Late {")]
    [InlineData("public struct Early { public Late l; } [CppMacro(\"PA\", \"7\")] public struct Mid { public int v; } public struct Late { public int v; }", "struct Early {", "struct Late {")]
    // nor does a type that names anything native: what stands for that in C++ may rest on anything
    [InlineData("[CppName(\"NBox\"), Include(\"natives.h\")] public struct Nat { public int mode; } public struct Early { public Late l; } public struct Late { public Nat n; }", "struct Early {", "struct Late {")]
    // a pointer handed on as its base needs what it points at
    [InlineData("public class Root { } public class Early { public Root? b = Make(); static Late? Make() { return null; } } public class Late : Root { }",
        "class Late :", "class Early {")]
    // types that need each other stay as written
    [InlineData("public struct Early { public Late.E e; public enum E { X } } public struct Late { public Early.E e; public enum E { Y } }", "struct Early {", "struct Late {")]
    public void Transpile_TypeDefinitions_FollowWhatTheyNeed(string types, string first, string second)
    {
        var header = System.Text.RegularExpressions.Regex.Replace(_transpiler.Transpile("using MinuteOS.Attributes;\n" + types, "W.cs")
            .OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content, @"\s+", " ");
        Assert.Contains(first, header);
        Assert.True(header.IndexOf(first) < header.IndexOf(second), header);
    }

    [Theory]
    [InlineData("public struct S { public int v; [ExternC] public static int hook() { return 1; } } public class C { public int v; }",
        "struct S\n{\n    int v;\n};\n\n\nextern \"C\" int hook();\n\nclass C\n")]
    // outside its namespace, where every caller sees the C name
    [InlineData("namespace N { public struct S { public int v; [ExternC] public static int hook() { return 1; } } }",
        "namespace N\n{\nstruct S\n{\n    int v;\n};\n\n}\n\nextern \"C\" int hook();\n")]
    // one nested in a class waits for the class to close, as it did
    [InlineData("public class Outer { public int a; public struct In { [ExternC] public static int hook() { return 1; } } }",
        "    };\n\n};\n\nextern \"C\" int hook();\n")]
    public void Transpile_ExternCOfAStruct_IsDeclaredAfterItsOwnType(string types, string emitted)
        => Assert.Contains(emitted, _transpiler.Transpile("using MinuteOS.Attributes;\n" + types, "W.cs")
            .OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content.ReplaceLineEndings("\n"));

    [Theory]
    // a nested type goes ahead of the first member that declares with it, and no further
    [InlineData("public int a; public Mode m; public enum Mode { A, B }", "int a; enum class Mode { A, B, }; Early::Mode m;")]
    [InlineData("public int a; public In? p; public static In? Make() { return null; } public class In { public int v; }", "int a; class In { public: int v; }; Early::In* p;")]
    // what its bodies name does not hold it back: C++ reads a body with the class complete
    [InlineData("public In i; public static int F() => 1; public struct In { public int G() => F(); }", "struct In { int G() { return F(); } }; Early::In i;")]
    // a nested type it names anywhere goes first, for it may hold one
    [InlineData("public In i; public struct Other { public int a; } public struct In { public Other o; }", "struct Other { int a; }; struct In { Early::Other o; }; Early::In i;")]
    [InlineData("public In i; public struct Other { public static int G() => 2; } public struct In { public int F() => Other.G(); }",
        "struct Other { static int G() { return 2; } }; struct In { int F() { return Early::Other::G(); } }; Early::In i;")]
    // what names it without writing it moves nothing, and a type written in parts keeps its place
    [InlineData("public static int Take([CppType(\"void*\")] In? a) { return 1; } public int q; public class In { public int v; }", "static int Take(void* a) { return 1; } int q; class In")]
    [InlineData("public unsafe fixed byte b[In.K]; public int q; public struct In { public const int K = 3; }", "uint8_t b[3]; int q; struct In")]
    [InlineData("public In? p; public partial class In { public int v; } public partial class In { public int w; }", "Early::In* p; class In")]
    // it stays behind anything else it names outside a body, behind what an attribute of it spells, and where it names the native side
    [InlineData("public In i; public const int K = 2; public unsafe struct In { public const int Z = K + 1; }", "Early::In i; static constexpr int K = 2; struct In")]
    [InlineData("public In i; [Constexpr] public static readonly int S = 2; public struct In { [Constexpr] public static readonly int Z = S + 1; }", "Early::In i; static constexpr int S = 2; struct In")]
    [InlineData("public In i; [IfDefined(\"GATE\")] public const int G = 2; public struct In { public const int Z = G + 1; }", "Early::In i; #if GATE static constexpr int G = 2; #endif struct In")]
    [InlineData("public In i; public const int K = 2; public struct In { [IfDefined(\"K\")] public int g; }", "Early::In i; static constexpr int K = 2; struct In")]
    [InlineData("public In i; public int q; public struct In { public Nat n; } } [CppName(\"nat_t\")] public struct Nat { public int a;", "Early::In i; int q; struct In")]
    // and no member that only names it in a body or an initial value moves it
    [InlineData("public int n = (int)Mode.B; public static int F() => (int)Mode.A; public Early() { } public enum Mode { A, B }", "Early() { } enum class Mode")]
    // a constant of the class that comes later in it is written as its value, where C++ reads in place
    [InlineData("public const int M = K + 1; public const int K = 3; public const int Z = K + M;", "static constexpr int M = 4; static constexpr int K = 3; static constexpr int Z = K + M;")]
    [InlineData("public unsafe fixed byte b[K * 2]; public const int K = 3;", "uint8_t b[6];")]
    // a type written ahead stays unfinished to what it passed: a move reorders text and rewrites none
    [InlineData("public const int A = In.K + 1; public In i; public struct In { public const int K = 3; }", "static constexpr int A = 4; struct In { static constexpr int K = 3; }; Early::In i;")]
    [InlineData("public enum E { A = 1, B = A + K, C = B | A } public const int K = 2;", "A = 1, B = 3, C = 3,")]
    public void Transpile_MembersOfAClass_FollowWhatCppReadsInOrder(string members, string emitted)
        => Assert.Contains(emitted, System.Text.RegularExpressions.Regex.Replace(_transpiler.Transpile(
            "using MinuteOS.Attributes;\npublic struct Early { " + members + " }", "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content, @"\s+", " "));

    [Theory]
    [InlineData("static int M(int a, int b) => System.Math.Min(a, b);", "#include <base/Math.h>")]
    [InlineData("[System.Flags] public enum F { A = 1 } static bool M(F f) => f.HasFlag(F.A);", "#include <base/Math.h>")]
    [InlineData("static MinuteOS.Timeout M() => MinuteOS.Timeout.Infinite;", "#include <kernel/async.h>")]
    [InlineData("static int M() { string s = \"hello\"; return s.Length; }", "#include <base/Span.h>")]
    [InlineData("static unsafe int M(int* p) { var s = new System.Span<int>(p, 2); return s[0]; }", "#include <base/Span.h>")]
    [InlineData("static long M() { System.TimeSpan t = default; return 0; }", "#include <kernel/async.h>")]
    public void Transpile_MappedName_BringsTheHeaderTheMapNames(string member, string include)
        => Assert.Contains(include, _transpiler.Transpile("public static class W { " + member + " }", "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content);

    [Theory]
    // a user type may carry a mapped name
    [InlineData("public static int M(Timeout t) => t.v; } public struct Timeout { public int v;", "async.h")]
    [InlineData("public static int M() { LinkedList l = default; l.n = 1; return l.n; } } public struct LinkedList { public int n;", "LinkedList.h")]
    [InlineData("[CppName(\"native_print\")] static void Print(string s) { string t = s; }", "base/Span.h")]
    [InlineData("static readonly LinkedList[] tbl = [default]; public static int M() => tbl[0].n; } public struct LinkedList { public int n;", "LinkedList.h")]
    [InlineData("public static int M() { NL l = default; return l.n; } } [CppName(\"LinkedList\"), Include(\"mylist.h\")] public struct NL { public int n;", "collections/LinkedList.h")]
    public void Transpile_HeaderNothingNames_IsNotIncluded(string member, string include)
        => Assert.DoesNotContain(include, _transpiler.Transpile("using MinuteOS.Attributes;\npublic static class W { " + member + " }", "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content);

    [Fact]
    public void Transpile_SizeOfChar_IsNeverWrittenAsCSharpsValue()
    {
        string Header(string source) => System.Text.RegularExpressions.Regex.Replace(
            _transpiler.Transpile(source, "W.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content, @"\s+", " ");
        Assert.Contains("static constexpr int Z = (int)sizeof(char) + 3;",
            Header("public struct Early { public const int Z = sizeof(char) + Late.K; } public class Late { public const int K = 3; }"));
        // a type that can go first does, and the constant is named
        Assert.Contains("static constexpr int A = Late::W;", Header("public struct Early { public const int A = Late.W; } public class Late { public const int W = sizeof(char) * 2; }"));
        var refused = Assert.Throws<TranspileException>(() => Header("public struct Early { public const int A = Late.W; } public struct Late { public Early e; public const int W = sizeof(char) * 2; }"));
        Assert.Contains("its value is not C#'s to write", refused.Message);
        // a negative constant is shifted with no sign where the count is not C#'s to write: C++17 takes no other form in a constant
        Assert.Contains("static constexpr int Z = (int)((unsigned)-1 << (int)sizeof(char)); static constexpr int Y = (-16);",
            Header("public struct S { public const int Z = -1 << sizeof(char); public const int Y = -2 << 3; }"));
    }

    [Theory]
    [InlineData("char c = 'é';")]
    [InlineData("char c = (char)300;")]
    [InlineData("int x = 'é' + 1;")]
    public void Transpile_CharThatIsNoByte_IsRefused(string statement)
        => Assert.Contains("is no single byte, and a `char` is one UTF-8 byte", Assert.Throws<TranspileException>(
            () => _transpiler.Transpile("public static class W { static void M() { " + statement + " } }", "W.cs")).Message);

    [Theory]
    [InlineData("static int F(int? a) { return 1; }", "`int?`")]
    [InlineData("static E? F() { return default; }", "`E?`")]
    [InlineData("static St? held;", "`St?`")]
    [InlineData("static void F() { var x = (uint?)1; }", "`(uint?)1`")]
    [InlineData("static void F() { System.Nullable<int> x = 1; }", "`System.Nullable<int>`")]
    [InlineData("static T Id<T>(T x) { return x; } static void F() { Id<int?>(1); }", "`Id<int?>(1)`")]
    [InlineData("static int F(St[] all) { return all?.Length ?? 0; }", "`all?.Length`")]
    [InlineData("[MinuteOS.Attributes.CppName(\"nat_f\")] static extern int Nat(int? c = null);", "`int?`")]
    public void Transpile_NullableValueType_IsRefused(string member, string named)
    {
        var message = Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            "public enum E { A } public struct St { public int v; } public static class W { " + member + " }", "W.cs")).Message;
        Assert.Contains(named + " at W.cs: (", message);
        Assert.Contains("is a nullable value type - the dialect has none", message);
    }

    [Theory]
    // a constant join is C#'s, wherever it stands: one nothing emits is left alone
    [InlineData("[CppName(\"NAT_S\")] public static class Nat { public const string A = \"a\"; public const string B = A + \"b\"; } public static class W { [System.Obsolete(\"see \" + Nat.A)] static int M() { return 1; } }", "return 1;")]
    // an operator of the program's is a call, whatever it gives back
    [InlineData("public struct V { public static string operator +(V a, V b) => \"x\"; } public static class W { static int M(V a, V b) { string s = a + b; return s.Length; } }", "V::op_Addition(a, b)")]
    public void Transpile_JoinThatIsNoRunTimeJoin_IsLeftAlone(string source, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile("using MinuteOS.Attributes;\n" + source, "W.cs").OutputFiles.Select(f => f.Content)));

    [Fact]
    public void Transpile_ConstantJoinOfANativeString_IsRefusedWhereItIsEmitted()
        => Assert.Contains("`Nat.A + \"b\"` at W.cs: (1,", Assert.Throws<TranspileException>(() => _transpiler.Transpile("using MinuteOS.Attributes;\n"
            + "[CppName(\"NAT_S\")] public static class Nat { public const string A = \"a\"; } public static class W { static int Len(string s) { return 1; } static int M() { return Len(Nat.A + \"b\"); } }", "W.cs")).Message);

    [Fact]
    public void Transpile_ValueTakenAsNullable_IsRefused()
        => Assert.Contains("`a` at W.cs: (0,54)-(0,55) is taken as a nullable value type", Assert.Throws<TranspileException>(
            () => _transpiler.Transpile("public static class W { static bool F(int a) { return a == null; } }", "W.cs")).Message);

    [Theory]
    [InlineData("static string F(string a) { return a + \"x\"; }", "`a + \"x\"`")]
    [InlineData("static string F(string a) { a += \"x\"; return a; }", "`a += \"x\"`")]
    [InlineData("static string F(int n) { return \"n\" + n; }", "`\"n\" + n`")]
    public void Transpile_StringJoin_IsRefused(string member, string named)
        => Assert.Contains(named + " at W.cs: (0,", Assert.Throws<TranspileException>(
            () => _transpiler.Transpile("public static class W { " + member + " }", "W.cs")).Message);

    [Fact]
    public void Transpile_JoinOfConstantStrings_IsTheStringCSharpMade()
        => Assert.Contains("return Len(ReadOnlySpan<char>(\"Wab\\?\"));", string.Concat(_transpiler.Transpile(
            "public static class W { static int Len(string s) { return 1; } static int F() { return Len(nameof(W) + \"a\" + \"b?\"); } }", "W.cs").OutputFiles.Select(f => f.Content)));

    [Theory]
    [InlineData("static int M() { return Len(@\"a\\b\"\"c\"); }", "return Len(ReadOnlySpan<char>(\"a\\\\b\\\"c\"));")]
    [InlineData("static int M() { return Len(\"\"\"a\\b\"\"\"); }", "return Len(ReadOnlySpan<char>(\"a\\\\b\"));")]
    [InlineData("static int M(bool c) { return Len(c ? \"abc\" : \"de\"); }", "return Len(c ? ReadOnlySpan<char>(\"abc\") : ReadOnlySpan<char>(\"de\"));")]
    [InlineData("static int M(bool c) { var s = c ? null : \"x\"; return Len(s); }", "auto s = c ? ReadOnlySpan<char>() : ReadOnlySpan<char>(\"x\");")]
    [InlineData("static T Id<T>(T x) { return x; } static int M() { return Len(Id(\"q\")); }", "Id(ReadOnlySpan<char>(\"q\"))")]
    [InlineData("const string S = \"x\"; static int M(string s = S) { return Len(s); }", "static constexpr ReadOnlySpan<char> S = ReadOnlySpan<char>(\"x\");")]
    [InlineData("static bool M(string a, string b) { return a == b; }", "return ::_same(a, b);")]
    [InlineData("static bool M(string a) { return a != \"x\"; }", "return !::_same(a, ReadOnlySpan<char>(\"x\"));")]
    [InlineData("static bool M(string a) { return null == a; }", "return ::_same(ReadOnlySpan<char>(), a);")]
    [InlineData("static int M() { return Len((string)null) + Len(\"\\01??=\"); }", "return Len(ReadOnlySpan<char>()) + Len(ReadOnlySpan<char>(\"\\0001\\?\\?=\"));")]
    // a native stub's `string` is a view like any other
    [InlineData("[CppName(\"native_print\")] static void Print(string s) { } static void M(bool c) { Print(c ? \"a\" : null); }", "native_print(c ? ReadOnlySpan<char>(\"a\") : ReadOnlySpan<char>());")]
    [InlineData("[CppName(\"NatS\")] public static class NatS { public static string Name; } static bool M() { NatS.Name = \"a\"; return NatS.Name == null; }",
        "= ::_same(NatS::Name, ReadOnlySpan<char>());")]
    // a `string` parameter a native stub pins takes a C string: the literal of what C# knows whole, through a conditional's arms too
    [InlineData("[CppName(\"native_print\")] static void Print([CppType(\"const char*\")] string s) { } static void M(bool c) { Print(c ? (\"a\")! : @\"b\\c\"); Print(null); }",
        "native_print(c ? \"a\" : \"b\\\\c\"); native_print(nullptr);")]
    [InlineData("[CppName(\"native_print\")] static void Print(int n, [CppType(\"const char*\")] string s) { } const string K = \"k\"; static void M() { Print(1, K + \"x\"); }",
        "native_print(1, \"kx\");")]
    [InlineData("[CppName(\"native_print\")] static void Print([CppType(\"const char*\")] string s) { } const string K = \"k\"; static void M(bool c) { Print(K); Print(c ? K : (string)null); }",
        "native_print(\"k\"); native_print(c ? \"k\" : nullptr);")]
    // C's `...` takes C strings: a pinned `params`, or a native stub's `params object[]`
    [InlineData("[CppName(\"native_print\")] static void Print([CppType(\"const char*\")] string f, [CppType(\"const char*\")] params string[] a) { } static void M() { Print(\"%s%s\", \"y\", \"z\"); }",
        "native_print(\"%s%s\", \"y\", \"z\");")]
    [InlineData("[CppName(\"native_print\")] static void Print([CppType(\"const char*\")] string f, params object[] a) { } static void M(int x) { Print(\"%s %d\", \"y\", x); }",
        "native_print(\"%s %d\", \"y\", x);")]
    // a pin other than `const char*` is a cast of the literal
    [InlineData("[CppName(\"native_buf\")] static void Buf([CppType(\"const uint8_t*\")] string s) { } const string K = \"k\"; static void M() { Buf(K); Buf(null); }",
        "native_buf((const uint8_t*)\"k\"); native_buf((const uint8_t*)nullptr);")]
    // a local constant is written where it is read, like any other
    [InlineData("[CppName(\"native_print\")] static void Print([CppType(\"const char*\")] string s) { } static int M() { const string L = \"l\"; Print(L); return Len(L); }",
        "[[maybe_unused]] ReadOnlySpan<char> L = ReadOnlySpan<char>(\"l\"); native_print(\"l\"); return Len(ReadOnlySpan<char>(\"l\"));")]
    // a name is C#'s to write whatever it names
    [InlineData("[CppName(\"NLog\")] public class NLog { } static int M() { return Len(nameof(NLog)); }", "return Len(ReadOnlySpan<char>(\"NLog\"));")]
    // a byte the source names with `\x` stays one, through a join and a constant's name; every other character is written from its value
    [InlineData("const string K = (\"\\xe9\" + \"é\")!; static int M() { return Len(\"\\x41\\01\\x7f\" + K); }", "return Len(ReadOnlySpan<char>(\"A\\0001\\177\\351é\"));")]
    public void Transpile_String_IsTheViewItIs(string member, string emitted)
        => Assert.Contains(emitted, System.Text.RegularExpressions.Regex.Replace(string.Concat(_transpiler.Transpile(
            "using MinuteOS.Attributes;\npublic static class W { static int Len(string s) { return 1; } " + member + " }", "W.cs").OutputFiles.Select(f => f.Content)), @"\s+", " "));

    [Theory]
    // pinned, declared `string`: the literal, bare for `const char*`
    [InlineData("static void N([CppType(\"const char*\")] string s) { }", "N(K); N(c ? K : null);", "n(\"k\"); n(c ? \"k\" : nullptr);")]
    [InlineData("static void N([CppType(\"NStr\")] string s) { }", "N(K);", "n((NStr)\"k\");")]
    // pinned, declared another type: the literal cast to the pin, any other string cast as the view it is
    [InlineData("static void N([CppType(\"const char*\")] object s) { }", "N(K);", "n(\"k\");")]
    [InlineData("static void N([CppType(\"const void*\")] object s) { }", "N(K); N(v);", "n((const void*)\"k\"); n((const void*)v);")]
    [InlineData("static void N<T>([CppType(\"const char*\")] T s) { }", "N(K);", "n(\"k\");")]
    // unpinned `object`, behind which C's `...` may stand: the literal
    [InlineData("static void N(object s) { }", "N(K);", "n(\"k\");")]
    [InlineData("static void N(int n, params object[] a) { }", "N(1, K, 2);", "n(1, \"k\", 2);")]
    // a type parameter C++ deduces: the literal, any other string as the view; one the call names is the type C# says
    [InlineData("static void N<T>(T s) { }", "N(K); N(v); N<string>(K);", "n(\"k\"); n(v); n<ReadOnlySpan<char>>(ReadOnlySpan<char>(\"k\"));")]
    // unpinned `string`: the view
    [InlineData("static void N(string s) { }", "N(K); N(null);", "n(ReadOnlySpan<char>(\"k\")); n(ReadOnlySpan<char>());")]
    public void Transpile_StringGivenToANativeStub_IsWhatItsParameterTakes(string stub, string calls, string emitted)
        => Assert.Contains(emitted, System.Text.RegularExpressions.Regex.Replace(string.Concat(_transpiler.Transpile(
            "using MinuteOS.Attributes;\npublic static class W { const string K = \"k\"; [CppName(\"n\")] " + stub + " static void M(bool c, string v) { " + calls + " } }", "W.cs")
            .OutputFiles.Select(f => f.Content)), @"\s+", " "));

    [Theory]
    [InlineData("static void N([CppType(\"const char*\")] string s) { }", "N(v);", "a constant, or what a conditional picks among constants")]
    [InlineData("static void N(object s) { }", "N(v);", "a constant, or what a conditional picks among constants")]
    [InlineData("static int n; static int Next() { return ++n; } static extern int N([CppType(\"const char*\")] string s, int k);", "N(n > 0 ? K : null, Next());", "holds it in a temp first")]
    public void Transpile_StringNoCStringCanBe_IsRefusedWhereOneIsSurelyTaken(string stub, string calls, string refusal)
        => Assert.Contains(refusal, Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            "using MinuteOS.Attributes;\npublic static class W { const string K = \"k\"; " + (stub.Contains("extern") ? "" : "[CppName(\"n\")] ") + stub
            + " static void M(bool c, string v) { " + calls + " } }", "W.cs")).Message);

    [Fact]
    public void Transpile_StringNothingNamesTheTypeOf_BringsItsHeader()
        => Assert.Contains("base/Span.h", _transpiler.Transpile("public static class W { static int M(int x) { return nameof(x).Length; } }", "W.cs")
            .OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content);

    [Theory]
    [InlineData("static string M(string a) { return a ?? \"x\"; }", "`a ?? \"x\"` at W.cs: (0,59)-(0,67) picks by whether a string is `null`")]
    [InlineData("static string M(string a) { a ??= \"x\"; return a; }", "`a ??= \"x\"` at W.cs: (0,52)-(0,61) picks by whether a string is `null`")]
    public void Transpile_CoalesceOverAString_IsRefused(string member, string refusal)
        => Assert.Contains(refusal, Assert.Throws<TranspileException>(() => _transpiler.Transpile("public static class W { " + member + " }", "W.cs")).Message);

    [Theory]
    [InlineData("static void M(string s) { Print(s); }", "`s` at W.cs: (1,")]
    [InlineData("static void M(bool c, string s) { Print(c ? \"a\" : s); }", "`c ? \"a\" : s` at W.cs: (1,147)-(1,158) is given where a C string is taken")]
    [InlineData("static void M() { var s = \"a\"; Print(s); }", "`s` at W.cs: (1,")]
    [InlineData("[CppName(\"native_printf\")] static void Pf([CppType(\"const char*\")] string f, params object[] a) { } static void M(string s) { Pf(\"%s\", s); }", "`s` at W.cs: (1,")]
    public void Transpile_StringCSharpDoesNotKnowWhole_IsNoCString(string member, string named)
        => Assert.Contains(named, Assert.Throws<TranspileException>(() => _transpiler.Transpile("using MinuteOS.Attributes;\npublic static class W { "
            + "[CppName(\"native_print\")] static void Print([CppType(\"const char*\")] string s) { } " + member + " }", "W.cs")).Message);

    [Theory]
    [InlineData("static int Take([CppType(\"const char*\")] string s) { return 1; }")]
    [InlineData("[CppName(\"native_take\")] static int Take([CppType(\"const char*\")] this string s) => 0;")]
    [InlineData("[CppName(\"native_take\")] static int Take([CppType(\"const char**\")] string[] s) => 0;")]
    [InlineData("} [CppName(\"NTag\")] public struct NTag { public static NTag operator +(NTag a, [CppType(\"const char*\")] string s) => default;")]
    [InlineData("} [CppName(\"NTag\")] public struct NTag { public int this[[CppType(\"const char*\")] string s] => 0;")]
    public void Transpile_PinnedStringNoArgumentOfANativeIs_IsRefused(string member)
        => Assert.Contains("pins a `string` to `const char*", Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            "using MinuteOS.Attributes;\npublic static class W { " + member + " }", "W.cs")).Message);

    [Fact]
    public void Transpile_PinnedStringOfAnExternMethod_IsACString()
        => Assert.Contains("return native_take(\"x\");", string.Concat(_transpiler.Transpile("using MinuteOS.Attributes;\npublic static class W { "
            + "static extern int native_take([CppType(\"const char*\")] string s); static int M() { return native_take(\"x\"); } }", "W.cs").OutputFiles.Select(f => f.Content)));

    [Fact]
    public void Transpile_LocalConstantMadeOfANativeOne_IsNotWrittenAsCSharpsValue()
        => Assert.Contains("return Len(L);", string.Concat(_transpiler.Transpile("using MinuteOS.Attributes;\n[CppName(\"NAT_S\")] public static class Nat { public const string A = \"a\"; } "
            + "public static class W { static int Len(string s) { return 1; } static int M() { const string L = Nat.A; return Len(L); } }", "W.cs").OutputFiles.Select(f => f.Content)));

    [Fact]
    public void Transpile_RefusalOverAString_LeavesANativeStubsBodyAlone()
        => Assert.Contains("native_len(", string.Concat(_transpiler.Transpile("using MinuteOS.Attributes;\npublic static class W { "
            + "[CppName(\"native_len\")] static int Len(string s) { switch (s) { case \"a\": return 1; default: return (s ?? \"\").Length; } } static int M(string s) { return Len(s); } }", "W.cs")
            .OutputFiles.Select(f => f.Content)));

    [Fact]
    public void Transpile_SwitchOverAString_IsRefused()
        => Assert.Contains("`switch (a)` at W.cs: (0,57)-(0,58) picks by a string", Assert.Throws<TranspileException>(
            () => _transpiler.Transpile("public static class W { static int M(string a) { switch (a) { case \"x\": return 1; default: return 0; } } }", "W.cs")).Message);

    [Fact]
    public void Transpile_NativeCharConstant_IsWrittenByName()
        => Assert.Contains("return NAT_X;", string.Concat(_transpiler.Transpile(
            "using MinuteOS.Attributes;\npublic static class Nat { [CppName(\"NAT_X\")] public const char X = '€'; } public static class W { static int M() { return Nat.X; } }", "W.cs")
            .OutputFiles.Select(f => f.Content)));

    [Fact]
    public void Transpile_CharThatIsAByte_IsWrittenAsItStands()
        => Assert.Contains("char c = '~'; char d = '\\xE9'; char e = (char)233;", System.Text.RegularExpressions.Regex.Replace(_transpiler.Transpile(
            "public static class W { static int M() { char c = '~'; char d = '\\xE9'; char e = (char)233; return c + d + e; } }", "W.cs")
            .OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content, @"\s+", " "));

    [Fact]
    public void Transpile_PropertyAssignmentUsedAsAValue_TakesTheValueAheadOfTheSetter()
    {
        const string world = "public class Dev { long v; public long P { get => v; set => v = value; } ";
        string Body(string member) => System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(
            string.Concat(_transpiler.Transpile(world + member + " }", "W.cs").OutputFiles.Select(f => f.Content)), @"#line[^\n]*", ""), @"\s+", " ");
        Assert.Contains("auto __t0 = (int64_t)0; a->P((b->P(__t0), __t0));", Body("public static void M(Dev a, Dev b) { a.P = b.P = 0; }"));
        Assert.Contains("auto __t0 = (int64_t)n; auto&& __t1 = (a->P(__t0), __t0) + 1; int64_t x = __t1;", Body("public static long M(Dev a, int n) { long x = (a.P = n) + 1; return x; }"));
        // a statement of its own needs no value, nor does one given to a discard
        Assert.Contains("a->P(n);", Body("public static void M(Dev a, int n) { a.P = n; }"));
        Assert.Contains("(void)a->P(n);", Body("public static void M(Dev a, long n) { _ = a.P = n; }"));
        Assert.Contains("no statement can take it first", Assert.Throws<TranspileException>(() => Body("public static long M(Dev a) => a.P = 5;")).Message);
    }

    [Fact]
    public void Transpile_EveryClassOfAHeader_IsDeclaredAheadOfTheFirst()
        => Assert.Contains("""
            namespace A
            {
            class Early;

            }
            namespace B
            {
            class Late;
            class Shape;

            }
            namespace A
            {
            class Early
            {
            public:
                ::B::Late* l;
            };

            """.ReplaceLineEndings("\n"), _transpiler.Transpile("namespace A { public class Early { public B.Late? l; } } namespace B { public class Late { public int v; } public interface Shape { } }", "W.cs")
                .OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content.ReplaceLineEndings("\n"));

    [Fact]
    public void Transpile_BodyPlacedBelow_StandsInTheNamespaceOfItsClass()
        => Assert.EndsWith("""
            namespace B
            {
            class Late
            {
            public:
                static int G() { return 1; }
            };

            }
            namespace A
            {

            inline int Early::F() { return ::B::Late::G(); }
            }

            """.ReplaceLineEndings("\n"), _transpiler.Transpile("using MinuteOS.Attributes;\n"
                + "namespace A { public struct Early { public static int F() => B.Late.G(); } } namespace B { [ByVal] public class Late { public static int G() { return 1; } } }", "W.cs")
                .OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content.ReplaceLineEndings("\n"));

    [Fact]
    public void Transpile_UnionWithBitfields_EmitsAnonymousUnionAndStruct()
    {
        // A [Union] value class overlays its data fields; a contiguous [Bitfield] run
        // packs into an anonymous struct (one alternative), scalars are direct ones.
        var result = _transpiler.Transpile("""
            using MinuteOS.Attributes;
            [Union]
            [ByVal] public class PinId
            {
                public ushort id;
                public byte raw;
                [Bitfield(4)] public byte port;
                [Bitfield(4)] public byte index;
                [Constexpr, Const] public int Port() { return port; }
            }
            """, "PinId.cs");

        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        // the union groups the two scalars + one bitfield struct; fields keep order
        Assert.Contains("union", header);
        Assert.Contains("uint16_t id;", header);
        Assert.Contains("uint8_t raw;", header);
        Assert.Contains("struct", header);
        Assert.Contains("uint8_t port : 4;", header);
        Assert.Contains("uint8_t index : 4;", header);
        // the union block precedes the accessor, which is not itself a data field
        Assert.True(header.IndexOf("union") < header.IndexOf("int Port()"));
        // and is read from outside the class
        Assert.Contains("{\npublic:\n    union\n", header);
    }

    [Fact]
    public void Transpile_PreprocessorSymbols_SelectConditionalCode()
    {
        const string src = """
            public static class Feature
            {
            #if Ckernel
                public static int Kind() { return 1; }
            #else
                public static int Kind() { return 0; }
            #endif
            }
            """;

        static string Emitted(TranspileResult r) => string.Concat(r.OutputFiles.Select(f => f.Content));

        var withSym = new TranspilerDriver(new TranspilerOptions { PreprocessorSymbols = ["Ckernel"] })
            .Transpile(src, "Feature.cs");
        Assert.Contains("return 1;", Emitted(withSym));
        Assert.DoesNotContain("return 0;", Emitted(withSym));

        var without = new TranspilerDriver(new TranspilerOptions())
            .Transpile(src, "Feature.cs");
        Assert.Contains("return 0;", Emitted(without));
    }

    // ===== review regressions: async lowering =====

    [Fact]
    public void Transpile_CompoundAssignAwait_KeepsOperator()
    {
        // `x += await F()` must not lower as plain `=` (silent overwrite).
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C
            {
                async Task<uint> R() { await Async.DelayTicks(1); return 1; }
                public async Task M()
                {
                    uint total = 0;
                    total += await R();
                    await Async.DelayTicks(1);
                    total += await R();
                }
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("f.total += ", cpp);
        Assert.DoesNotContain("f.total = __r", cpp);
        Assert.DoesNotContain("f.total = f.__async", cpp);
    }

    [Theory]
    [InlineData("public class B0 { public virtual int P { get; set; } } public class D0 : B0 { public override int P { get { return base.P; } set { base.P = value; } } }",
        "B0::P(value);")]
    [InlineData("public static class Cfg0 { public static int Level { get; set; } } public class W { static void F() { Level = 3; } }", "Cfg0::Level(3);")]
    [InlineData("public class It { public int v; } public static class X { extension(It i) { public int XP { get { return i.v; } set { i.v = value; } } } } "
        + "public class W { static void F(It? p) { p.XP = 1; p.XP += 2; } }", "X::XP(p, X::XP(p) + 2);")]
    [InlineData("[CppName(\"NS2\")] public class NS { [CppName(\"g_mode\")] public static extern uint Mode { get; set; } } public class W { static void F(uint v) { NS.Mode += v; } }",
        "g_mode += v;")]
    public void Transpile_PropertyStore_IsNamedAsItsReadIs(string program, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile("using MinuteOS.Attributes; using static Cfg0; " + (program.Contains("class Cfg0") ? "" : "public static class Cfg0 { } ") + program, "G.cs")
            .OutputFiles.Select(f => f.Content)));

    private const string CallWorld = """
        using System.Threading.Tasks;
        using MinuteOS.Attributes;
        public struct Pt { public int v; }
        [ByVal] public class Box { public int v; }
        public static class Ext
        {
            public static int Plus(this Pt s, int x) { return s.v + x; }
            public static async Task<int> PlusAsync(this Pt s, int x) { await Task.Yield(); return s.v + x; }
        }
        public class C
        {
            static Pt at;
            static int Next() { return 1; }
            static int Take(Box b) { return b.v; }
            static async Task<int> Leaf(int a) { await Task.Yield(); return a; }

        """;

    [Theory]
    [InlineData("static async Task<int> M() { return await at.PlusAsync(1); }", "Ext::PlusAsync(&s1, __base, C::at, 1)")]
    // a receiver an extension takes by value is copied where it stands, ahead of the await
    [InlineData("static async Task<int> M() { return at.Plus(await Leaf(1)); }", "Ext::Plus(f.__x0, f.__x1)")]
    [InlineData("static int M() { int r = at.Plus(Next()) + Next(); return r; }", "Ext::Plus(at, __t0)")]
    [InlineData("[AsyncOnce][CppName(\"WaitSignal\")] static Task<bool> WS<T>(ref T s) where T : unmanaged => default!; uint st; async Task<bool> M() { bool r = await WS<uint>(ref st); return r; }",
        "{ WaitSignal<unsigned>(__self->st) }")]
    [InlineData("static int n; static int Bump() { return ++n; } static C? Find(int x) { return null; } async Task<int> Work(int a) { await Task.Yield(); return a; } [Worker] async Task W() { await Find(Bump()).Work(Bump()); }",
        "auto&& __t1 = C::Find(__t0);")]
    public void Transpile_Call_IsNamedAndPassedByOneRuleOnEveryRoute(string member, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile(CallWorld + member + " }", "C.cs").OutputFiles.Select(f => f.Content)));

    [Theory]
    [InlineData("static int M() { int r = Take(default) + Next(); return r; }", "auto&& __t0 = Take({});")]
    [InlineData("static int M(System.Span<Box> all) { int s = 0; foreach (var b in all) { int r = Take(b) + Next(); s += r; } return s; }", "auto&& __t0 = Take(b);")]
    public void Transpile_ValueTheTranslatorTakesForAPointer_IsPassedWhereItSplits(string member, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile(CallWorld + member + " }", "C.cs").OutputFiles.Select(f => f.Content)));

    private const string BornWorld = """
        using System.Threading.Tasks;
        using MinuteOS;
        using MinuteOS.Attributes;
        [ByVal] public class Box { public int v; }
        public class Base
        {
            public int w;
            public Base([CppType("uint8_t")] uint a) { w = (int)a; }
            public Base(Box b) { w = b.v; }
            public Base(uint a, uint b) { w = (int)(a + b); }
            public Base([CppType("uint8_t")] ref byte a, int b) { a++; w = b; }
            protected static int Pin([CppType("uint8_t")] ref byte a) { return a++; }
            protected static int n;
            protected static uint Next() { return (uint)++n; }
        }
        [Collected] public class Node { public int V; public Node([CppType("uint8_t")] uint v) { V = (int)v; } }

        """;

    [Theory]
    [InlineData("public class D : Base { public D(uint x) : base(x) { } }", ": Base(Base::ctor__uint(), (uint8_t)x)")]
    [InlineData("public class D : Base { public D(uint x) : base(x) { w++; } }", ": Base(Base::ctor__uint(), (uint8_t)x)")]
    [InlineData("public class C { static int M(uint x) { Base b = new Base(x); return b.w; } }", "Base __own_b = Base(Base::ctor__uint(), (uint8_t)x);")]
    [InlineData("[ByVal] public class C { static async Task<int> M(uint x) { Node? n = new Node(x); await Async.DelayTicks(1); return n.V; } }", "Node((uint8_t)f.x)")]
    [InlineData("public class D : Base { public D(ref byte x) : base(ref x, 2) { w++; } }", ", (uint8_t&)x, 2)")]
    [InlineData("public class D : Base { public D(uint x) : base(x) { } static int M(byte x) { Base b = new Base(ref x, 2); return b.w + x; } }", ", (uint8_t&)x, 2);")]
    [InlineData("public class D : Base { public D(uint x) : base(x) { } static int M(byte x) { int r = Pin(ref x); return r + x; } }", "Pin((uint8_t&)x)")]
    public void Transpile_Construction_IsGivenItsArgumentsByOneRule(string type, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile(BornWorld + type, "C.cs").OutputFiles.Select(f => f.Content)));

    [Theory]
    [InlineData("public class D : Base { public D() : base(Next(), Next()) { } }", "evaluates its operands in an order C++ does not promise")]
    [InlineData("public class D : Base { public D() : base(Next(), Next()) { w++; } }", "evaluates its operands in an order C++ does not promise")]
    public void Transpile_Construction_FailsLoudWhereverItIsWritten(string type, string message)
        => Assert.Contains(message, Assert.Throws<TranspileException>(() => _transpiler.Transpile(BornWorld + type, "C.cs")).Message);

    [Theory]
    [InlineData("foreach (ref int x in xs) x = 1;", "for (auto&& x : xs)")]
    [InlineData("foreach (ref readonly int x in xs) n += x;", "for (auto&& x : xs)")]
    [InlineData("foreach (scoped ref int x in xs) x = 1;", "for (auto&& x : xs)")]
    [InlineData("foreach (int x in xs) n += x;", "for (auto x : xs)")]
    public void Transpile_RefLoopVariable_IsTheElementNotACopy(string loop, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile(
            "public class W { static int M(System.Span<int> xs) { int n = 0; " + loop + " return n; } }", "W.cs").OutputFiles.Select(f => f.Content)));

    private const string HeldWorld = """
        using System;
        using System.Threading.Tasks;
        using MinuteOS.Attributes;
        [ByVal] public class Box
        {
            public int v;
            public Box? next;
            public Box this[int i] => this;
            public ref int At() { return ref v; }
            public Box Me() { return this; }
        }
        public class W
        {
            static int n;
            static int Next() { return ++n; }
            static int Take(Box b) { return b.v; }
            static int Two(Box? a, int k) { return a == null ? k : a.v + k; }
            static int Both(Box b, int x) { return b.v + x; }
            static int Mut(ref Box? p) { p = null; return 1; }
            static async Task<int> L() { await Task.Yield(); return 1; }

        """;

    // what is printed decides, not what Roslyn's flow analysis knows at the spot (Held)
    [Theory]
    // a pointer is taken by copy ahead of what may change it, null-checked or not
    [InlineData("static int F(Box? p, Box? q, bool c) { if (p == null || q == null) return 0; return Two(c ? p : q, Mut(ref p)); }", "auto __t4 = c ? p : q;")]
    // a class indexer is reached through a pointer, not by C++'s pointer subscript
    [InlineData("static int F(Box? p, Box? q) { int s = Next(); return s + (p ?? q)![1].v; }", "(*(p ?: q))[1].v")]
    [InlineData("static int F(Box? p, Box? q) { int s = Next(); return s + (p ?? q)!.v; }", "(p ?: q)->v")]
    [InlineData("static int F(Span<Box> all) { int s = 0; foreach (var b in all) s += b.v; return s; }", "s += b.v;")]
    [InlineData("static int F(Span<Box?> all) { int s = 0; foreach (var b in all) s += b.v; return s; }", "s += b->v;")]
    [InlineData("static int F() { var x = default(Box); x.v = Next(); return Take(x); }", "x.v = Next();")]
    [InlineData("static int F() { int r = Take(default); return r + Next(); }", "Take({})")]
    // a frame slot is what the local or the operand is, not what flow says of it
    [InlineData("static async Task<int> F() { var x = new Box(); x.v = 2; await Task.Yield(); return x.v; }", "Box x;")]
    [InlineData("static async Task<int> F(Box? p) { if (p == null) return 0; return Two(p, await L()); }", "Box* __x0;")]
    [InlineData("static async Task<int> F() { return Both(default, await L()); }", "Box __x0;")]
    public void Transpile_PointerOrValue_IsWhatIsDeclaredAndPrinted(string member, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile(HeldWorld + member + " }", "W.cs").OutputFiles.Select(f => f.Content)));

    [Theory]
    [InlineData("static int F(Box? p) { int r = Take((Box)p); return r + Next(); }", "casts a pointer (T?) to the object it points at")]
    [InlineData("static int F(Box b) { Box? p = (Box?)b; return p.v + Next(); }", "casts an object to a pointer (T?)")]
    [InlineData("static int F(Box? p, Box b) { int r = Take(p ?? b); return r + Next(); }", "chooses between a pointer (T?) and an object")]
    [InlineData("static int F(Box? p, Box b, bool c) { return (c ? p : b).v + Next(); }", "chooses between a pointer (T?) and an object")]
    [InlineData("static int F(Box b, bool c) { return Two(c ? b : null, Next()); }", "chooses between a pointer (T?) and an object")]
    [InlineData("static T Id<T>(T a) { return a; } static int F(Box? p) { if (p == null) return 0; return Take(Id(p)); }", "is a pointer (T?) handed to parameter `b`, an object")]
    [InlineData("static int Any<T>(T a, int x) { return x; } static int F(Box? p) { return Any<Box>(p!, 1); }", "is a pointer (T?) handed to parameter `a`, an object")]
    [InlineData("static T Id<T>(T a) { return a; } static int F(Box? p) { if (p == null) return 0; Box y = Id(p); return y.v; }", "is a pointer (T?) handed to `y`, an object")]
    [InlineData("static int Keep<T>(T a) where T : Box { return a.v; } static int F(Box? p) { return Keep(p!); }", "is a pointer (T?) handed to parameter `a`, an object")]
    [InlineData("static T Sel<T>(T a, T b, bool c) { return c ? a : b; } static int F(Box? p, Box b, bool c) { return Sel(p!, b, c).v; }", "is an object handed to parameter `b`, a pointer (T?)")]
    [InlineData("public class Ref { public int v; } static int G<T>(T u) where T : Ref, new() { T x = new T(); n++; return x.v; }", "creates through a type parameter held to a reference class")]
    [InlineData("public class Ref { public int v; } static T Sure<T>(T? a) where T : class { return a!; } static int F(Ref? rp) { n++; return Sure(rp).v; }", "returns the type parameter C++ deduces from a `T?` parameter")]
    [InlineData("static int F(Box b, Box z) { int r = Take(b ?? z); return r + Next(); }", "tests an object for null")]
    [InlineData("public class Ref { public int v; public Ref() { v = 0; } } static int F(Ref r) { var x = new Ref()!; x = r; return x.v; }", "would be held as the object of a reference class")]
    public void Transpile_PointerMeetingAnObjectInOneExpression_FailsLoud(string member, string message)
        => Assert.Contains(message, Assert.Throws<TranspileException>(() => _transpiler.Transpile(HeldWorld + member + " }", "W.cs")).Message);

    [Theory]
    // a type parameter written as `T?` takes a pointer, and what the call returns is what C++ deduces
    [InlineData("static T? Id<T>(T? a) where T : class { return a; } static async Task<int> F(Box? p) { var x = Id(p); await Task.Yield(); return x == null ? 0 : x.v; }", "Box* x;")]
    [InlineData("public class H { public string? fs; } static int F(H h) { ref string? x = ref h.fs; return x!.Length; }", "x.Length()")]
    [InlineData("static int F(Func<Box> a, Func<Box> z) { var f = a ?? z; return f().v; }", "auto f = a ?: z;")]
    [InlineData("[ByVal] public class Engine { public int rpm = 0; } [ByVal] public class Van { readonly Engine? fitted = new Engine(); public Engine? Motor => fitted; } static Engine? kept; static void F(Span<Van> all) { foreach (ref Van v in all) { kept = v.Motor; } }", "kept = v.Motor();")]
    // `T?` of a type parameter held to a reference class prints `T`: C++ deduces the pointer
    [InlineData("public class Ref { public int v; } static T Rc<T>(T? a) where T : Ref { return a!; } static int F(Ref? rp) { n++; return Rc(rp).v; }", "Rc(rp)->v")]
    [InlineData("public class Ref { public int v; public Ref(int x) { v = x; } } static int Any<T>(T a, int x) { return x; } static int F() { n++; return Any(new Ref(1)!, n); }", "Any(")]
    // outside the model nothing changes: a type parameter, an object
    [InlineData("public class Ref { public int v; } static T G<T>(bool c, T u) where T : Ref { var x = c ? u : default; return x; }", "c ? u : (T){}")]
    [InlineData("public interface IFoo { int M(); } static IFoo? G<T>(bool c, T t) where T : class, IFoo { return c ? t : null; }", "c ? t : NULL")]
    [InlineData("static int S(object? o, Box b) { if (o == null) return 0; o = b.next; return Next(); }", "o = b.next;")]
    [InlineData("public class Ref { public int v; } static int F(bool c, Ref a, Ref b) { return (c ? ref a : ref b).v; }", "(c ? a : b)->v")]
    // a reference class is a pointer without being nullable
    [InlineData("public interface IFoo { int M(); } public class Ref : IFoo { public int M() { return 1; } } static int F(Ref[] all) { int s = 0; foreach (IFoo? e in all) { s += e.M() + Next(); } return s; }", "e->M()")]
    [InlineData("public interface IFoo { int M(); } public class Ref : IFoo { public int M() { return 1; } } static int G(IFoo? f) { return f == null ? 0 : f.M(); } static async Task<int> F(IFoo? ip, Ref r) { var x = ip ?? r; await Task.Yield(); return G(x) + Next(); }", "IFoo* x;")]
    // what prints one way is not the model's: a string, a struct
    [InlineData("static int F(string?[] a) { int r = a[0]!.Length + Next(); return r; }", ".Length()")]
    public void Transpile_PointerOrValue_KeepsWhatAlreadyHeld(string member, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile(HeldWorld + member + " }", "W.cs").OutputFiles.Select(f => f.Content)));

    // one check for every route a value takes to what is declared to hold it (Held.Validate)
    [Theory]
    [InlineData("static int F(Box? p) { if (p == null) return 0; return Take(p) + Next(); }", "`p` at W.cs: (20,60)-(20,61) is a pointer (T?) handed to parameter `b`, an object")]
    [InlineData("static async Task<int> F(Box? p) { return Both(p!, await L()); }", "is a pointer (T?) handed to parameter `b`, an object")]
    [InlineData("[ByVal] public class Pair { public Box a; public Pair(Box a) { this.a = a; } } static int F(Box? p) { Pair x = new Pair(p!); return x.a.v; }", "is a pointer (T?) handed to parameter `a`, an object")]
    [InlineData("[ByVal] public class Pair { public Box a; public Pair(Box a) { this.a = a; } public Pair(Box? p, int k) : this(p!) { } }", "is a pointer (T?) handed to parameter `a`, an object")]
    [InlineData("static int F(Box? p) { return p!.Tock() + Next(); } } public static class X { public static int Tock(this Box b) { return b.v; }", "is a pointer (T?) handed to parameter `b`, an object")]
    [InlineData("static int F(Box b) { return b.Peek(); } } public static class X { public static int Peek(this Box? b) { return b == null ? 0 : b.v; }", "is an object handed to parameter `b`, a pointer (T?)")]
    [InlineData("static int F(Box? p) { Box x = p!; return x.v; }", "is a pointer (T?) handed to `x`, an object")]
    [InlineData("static int F() { Box x = null!; return x.v; }", "is a pointer (T?) handed to `x`, an object")]
    [InlineData("static Box held = new Box(); static int F(Box? p) { held = p!; return held.v; }", "is a pointer (T?) handed to `held`, an object")]
    [InlineData("static int F(Box? p) { var x = new Box(); x = p!; return x.v; }", "is a pointer (T?) handed to `x`, an object")]
    [InlineData("static Box F(Box? p) { return p!; }", "is a pointer (T?) handed to the return, an object")]
    [InlineData("static Box F(Box? p) => p!;", "is a pointer (T?) handed to the return, an object")]
    [InlineData("static async Task<Box> F(Box? p) { await Task.Yield(); return p!; }", "is a pointer (T?) handed to the return, an object")]
    [InlineData("static Box Held { get { return held; } } static Box? held;", "is a pointer (T?) handed to the return, an object")]
    [InlineData("[ByVal] public class V { public static int operator +(V a, V b) { return 1; } } static int F(V? p, V v) { return p! + v; }", "is a pointer (T?) handed to parameter `a`, an object")]
    [InlineData("static int F(Box b) { Box? x = b; return x.v; }", "is an object handed to `x`, a pointer (T?)")]
    [InlineData("static int F(Box b) { return Two(b, 1); }", "is an object handed to parameter `a`, a pointer (T?)")]
    [InlineData("static Box? F(Box b) { return b; }", "is an object handed to the return, a pointer (T?)")]
    [InlineData("static int F(Box b) { Box? x = null; x ??= b; return x.v; }", "is an object handed to `x`, a pointer (T?)")]
    [InlineData("static int F(Box? p) { return p!.Twice(); } } public static class X { extension(Box b) { public int Twice() { return b.v * 2; } }", "is a pointer (T?) handed to parameter `b`, an object")]
    [InlineData("[ByVal] public class Bag { public int this[Box k] => k.v; } static int F(Bag g, Box? p) { return g[p!]; }", "is a pointer (T?) handed to parameter `k`, an object")]
    [InlineData("[ByVal] public class Q { public Box Kept { get; set; } = null!; }", "is a pointer (T?) handed to `Kept`, an object")]
    [InlineData("static bool F(Box? p, Box b) { return p == b; }", "compares a pointer (T?) with an object")]
    // what takes `this`, a `new` or a `default` is asked once, however deep they stand
    [InlineData("[ByVal] public class Q { public bool Same(Q? p, Q? q) { return (p ?? this) == (q ?? this); } }", "chooses between a pointer (T?) and an object")]
    [InlineData("static bool F(Box? p, Box? q, bool c) { return (c ? new Box() : p) == (c ? new Box() : q); }", "chooses between a pointer (T?) and an object")]
    [InlineData("static bool F(Box b) { return b == null; }", "tests an object for null")]
    [InlineData("static T? Un<T>(T? a) where T : class { return a; } static int F(Box b) { return Un(b) == null ? 0 : 1; }", "is an object handed to parameter `a`, a pointer (T?)")]
    [InlineData("[ByVal] public class Gw<T> { public T f; public Gw(T a) { f = a; } } static int F(Gw<Box?> g) { return Take(g.f); }", "is a pointer (T?) handed to parameter `b`, an object")]
    // a type argument the program writes is declared: the class's by a type name or a declared receiver, the method's by the call
    [InlineData("[ByVal] public class Gg<T> { public T f; public static int Sink(T a) { return 1; } public int Put(T a) { return 1; } } static int F(Box? p) { return Gg<Box>.Sink(p!); }", "is a pointer (T?) handed to parameter `a`, an object")]
    [InlineData("[ByVal] public class Gg<T> { public T f; public static int Sink(T a) { return 1; } public int Put(T a) { return 1; } } static int F(Gg<Box> g, Box? p) { return g.Put(p!); }", "is a pointer (T?) handed to parameter `a`, an object")]
    [InlineData("[ByVal] public class Gg<T> { public T f; public static int Sink(T a) { return 1; } public int Put(T a) { return 1; } } static int F(Gg<Box> g) { return Two(g.f, 1); }", "is an object handed to parameter `a`, a pointer (T?)")]
    // a deduced type parameter is the object where its body takes it for one: a `[ByVal]` class it derives from, a `new T()`
    [InlineData("static T Mk<T>(T t) where T : new() { return new T(); } static int F(Box? p) { return Mk(p!).v; }", "is a pointer (T?) handed to parameter `t`, an object")]
    public void Transpile_PointerHandedToAnObject_FailsLoudWhereverItIsHanded(string member, string message)
        => Assert.Contains(message, Assert.Throws<TranspileException>(() => _transpiler.Transpile(HeldWorld + member + " }", "W.cs")).Message);

    [Theory]
    // `this` is what takes it: a receiver, what it is compared with
    [InlineData("[ByVal] public class Q { public int v; public bool Same(Q? p) { return p == this; } }", "return p == this;")]
    [InlineData("[ByVal] public class Q { public int v; public int Ask() { return this.Peek(); } } } public static class X { public static int Peek(this W.Q? q) { return q == null ? 0 : q.v; }", "Peek(this)")]
    [InlineData("static bool F(Box? p) { return p == default; }", "p == (void*){}")]
    // a type parameter C++ deduces is what it is given, whatever Roslyn infers from flow
    [InlineData("public interface IFoo { int M(); } static T Same<T>(T a) where T : IFoo { return a; } static int F(IFoo? ip) { return Same(ip!).M() + Next(); }", "Same(ip)->M()")]
    [InlineData("static T First<T>(T a, T[] all) { return a; } static int F(Box? p, Box?[] all) { return First(p!, all).v; }", "First(p, all)->v")]
    [InlineData("static T? Un<T>(T? a) where T : class { return a; } static int F(Box? p) { return Un(p!).v; }", "Un(p)->v")]
    [InlineData("static int Any<T>(T a, int x) { return x; } static int F(bool c, Box? p, Box? q) { return Any((c ? p : q)!, 1); }", "Any(c ? p : q, 1)")]
    [InlineData("static T Sel<T>(T a, T b, bool c) { return c ? a : b; } static int F(Box? p, Box? q, bool c) { return Sel(p!, q!, c).v; }", "Sel(p, q, c)->v")]
    // what is read off a type argument is sure only where it says pointer: Roslyn inferred `Gw<Box>`, C++ deduces `Gw<Box*>`
    [InlineData("[ByVal] public class Gw<T> { public T f; public Gw(T a) { f = a; } } static Gw<T> Wrap<T>(T a) { return new Gw<T>(a); } static int F(Box? p) { if (p == null) return 0; return Two(Wrap(p).f, 1); }", "Two(Wrap(p).f, 1)")]
    // outside the model nothing is refused: a string, an object, what a lambda returns
    [InlineData("static bool Eq<T>(T a, T b) { return true; } static bool F(string? s, string t) { return Eq(t, s) && Eq(s, t); }", "Eq(t, s)")]
    [InlineData("static Box? held; static int F() { var f = () => held; return Two(f(), 1); }", "Two(f(), 1)")]
    // a deduced type parameter is what the first argument is, for `this` too
    [InlineData("[ByVal] public class Q { public int v; static Q? one; static T Sel<T>(T a, T b, bool c) { return c ? a : b; } public int Me(bool c) { return Sel(one!, this, c).v; } }", "Sel(one, this, c)->v")]
    // `this` is what a choice of pointers it is compared with holds
    [InlineData("[ByVal] public class Q { public bool Same(bool c, Q? p, Q? q) { return (c ? p : q) == this; } }", "(c ? p : q) == this")]
    // a native stub's conversion is C++'s own, and its body is never emitted
    [InlineData("[CppName(\"NH\")] public struct NH { public static implicit operator Box?(NH h) => default; } static Box? F(NH h) { Box? x = h; return x; }", "Box* x = h;")]
    [InlineData("[CppName(\"nq_make\")] static Box Made(int k) { return null!; } static int F() { return Take(Made(1)); }", "Take(nq_make(1))")]
    // a method's name and a lambda are what takes them
    [InlineData("static int H(int x) { return x; } static int Run(Func<int, int>? f, Func<int, int> g) { return 1; } static int F() { return Run(H, static x => x) + Run(null, H); }", "Run(NULL, ")]
    // a `default` given as a type parameter C++ deduces says its type, which is what the argument that has one is
    [InlineData("static T Sel<T>(T a, T b, bool c) { return c ? a : b; } static int F(Box? p, bool c) { return Sel(default, p!, c).v; }", "Sel((Box*){}, p, c)->v")]
    [InlineData("static T Any<T>(T a, int b) { return a; } static int F(int x) { return Any(default(int), x); }", "Any((int){}, x)")]
    // `this` is what an operator's parameter holds, and an async local function's result
    [InlineData("[ByVal] public class Q { public int v; public static int operator +(Q? a, int k) { return k; } public int Up() { return this + 1; } }", "op_Addition(this, 1)")]
    [InlineData("[ByVal] public class Q { public int v; public Q? Me => this; }", "return this;")]
    // a `ref` argument is the place, which C++ binds as declared
    [InlineData("static int F(Box? p) { return Mut(ref p); }", "Mut(p)")]
    public void Transpile_HandoffThatAgrees_IsPrintedAsHeld(string member, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile(HeldWorld + member + " }", "W.cs").OutputFiles.Select(f => f.Content)));

    // a type parameter is whatever its argument makes it, so its value is reached through what takes either
    [Theory]
    [InlineData("public interface IFoo { int M(); } static int G<T>(T u) where T : IFoo { return u.M(); }", "return ::_at(u)->M();")]
    [InlineData("public interface IFoo { int M(); } static int G<T>(T u) where T : IFoo { var x = u; return x.M(); }", "return ::_at(x)->M();")]
    [InlineData("public interface IFoo { int this[int i] { get; } } static int G<T>(T u) where T : IFoo { return u[1]; }", "return (*::_at(u))[1];")]
    [InlineData("public interface IFoo { int M(); } static int G<T>(Span<T> all) where T : class, IFoo { int s = 0; foreach (var b in all) s += b.M(); return s; }", "s += ::_at(b)->M();")]
    [InlineData("public interface IFoo { int M(); } static int G<T>(T u) where T : class, IFoo { var x = default(T); x = u; return x.M(); }", "return ::_at(x)->M();")]
    [InlineData("public interface IFoo { int M(); } static int G<T>(T u) where T : class, IFoo { var x = default(T); x ??= u; return x.M(); }", "return ::_at(x)->M();")]
    // handed on to what holds a pointer, or tested for null, it is printed as it stands: an object has neither an address the dialect takes nor a null
    [InlineData("public interface IFoo { int M(); } static int K(IFoo? f) { return 1; } static int G<T>(T u) where T : IFoo { return K(u); }", "return K(u);")]
    [InlineData("public interface IFoo { int M(); } static int G<T>(T u) where T : IFoo { return u == null ? 0 : u.M(); }", "return u == NULL ? 0 : ::_at(u)->M();")]
    // and made through what refuses to make a pointer's object
    [InlineData("static T Mk<T>() where T : new() { return new T(); }", "return T(::_made<T>());")]
    // what its declaration settles is reached as before: a `T?` held to `class`, a `T` held to a class or to a struct, a native shape
    [InlineData("[Structural] public interface IIx { int M(); } static int G<T>(T u) where T : IIx { return u.M(); }", "return u.M();")]
    [InlineData("public interface IFoo { int M(); } static int G<T>(T? u) where T : class, IFoo { return u == null ? 0 : u.M(); }", "u->M()")]
    [InlineData("static int G<T>(T u) where T : Box { return u.v; }", "return u.v;")]
    [InlineData("public class Ref { public int v; } static int G<T>(T u) where T : Ref { return u.v; }", "return u->v;")]
    [InlineData("public interface IFoo { int M(); } static int G<T>(T u) where T : struct, IFoo { return u.M(); }", "return u.M();")]
    public void Transpile_TypeParameterValue_IsReachedThroughWhatTakesAnObjectOrAPointer(string member, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile(HeldWorld + member + " }", "W.cs").OutputFiles.Select(f => f.Content)));

    // a type argument is what C++ deduces it from the argument as printed, whatever Roslyn inferred from flow state
    [Theory]
    [InlineData("static int F(Box? p) { if (p == null) return 0; return Wrap(p).f.v; }", "Wrap(p).f->v")]
    [InlineData("static int F(Box b) { return Wrap(b).f.v; }", "Wrap(b).f.v")]
    [InlineData("static int F(Box? p) { if (p == null) return 0; var w = Wrap(p); return w.f.v + w.Get().v; }", "w.f->v + w.Get()->v")]
    [InlineData("static int F(Box? p) { if (p == null) return 0; return Wrap(Wrap(p)).f.f.v; }", "Wrap(Wrap(p)).f.f->v")]
    [InlineData("static Gw<Box?> held; static int F() { return held.f.v + held.Get().v; }", "held.f->v + held.Get()->v")]
    // through an array, a function pointer's result and a class nested in a generic one
    [InlineData("static T First<T>(T[] a) { return a[0]; } static Gw<Box?[]> kept; static int F() { return First(kept.f).v; }", "First(kept.f)->v")]
    [InlineData("static Box? Same(Box? a) { return a; } static unsafe int F(Box? p) { delegate*<Box?, Box?> f = &Same; return Wrap(f(p)).f.v; }", "Wrap(f(p)).f->v")]
    [InlineData("[ByVal] public class Outer<T> { [ByVal] public class Inner { public T f; } public Inner i; } static int F(Outer<Box?> o) { return o.i.f.v; }", "o.i.f->v")]
    public void Transpile_TypeArgument_IsWhatCppDeducesIt(string member, string emitted)
        => Assert.Contains(emitted, string.Concat(_transpiler.Transpile(HeldWorld
            + "[ByVal] public class Gw<T> { public T f; public Gw(T a) { f = a; } public T Get() { return f; } } static Gw<T> Wrap<T>(T a) { return new Gw<T>(a); } "
            + member + " }", "W.cs").OutputFiles.Select(f => f.Content)));

    [Theory]
    // a `T?` inside the type of a parameter deduces as a bare one does
    [InlineData("static T Val<T>(Gw<T?> g) where T : class { return default!; } static int F(Gw<Ref> g) { var x = Val(g); return x.v; }")]
    [InlineData("static T Val<T>(T?[] g) where T : class { return default!; } static int F(Ref[] g) { return Val(g).v; }")]
    public void Transpile_ReferenceClassDeducedOffItsPointer_FailsLoud(string member)
        => Assert.Contains("the object of a reference class, which is only ever pointed at", Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            HeldWorld + "public class Ref { public int v; } [ByVal] public class Gw<T> { public T f; } " + member + " }", "W.cs")).Message);

    [Fact]
    public void Transpile_RefIntoAVarLocalHeldByValue_IsRefusedAsIntoAnExplicitOne()
        => Assert.Contains("leads into `x`, which dies with this body", Assert.Throws<TranspileException>(() => _transpiler.Transpile(
            HeldWorld + "static ref int F(Box b) { n++; var x = b.Me(); return ref x.At(); } }", "W.cs")).Message);

    [Fact]
    public void Transpile_AwaitedValueThroughAnObjectHeldInPlace_IsReachedWhereItLands()
    {
        // an object a field holds by value is storage of the task's own `this`: no other task can put another there
        var cpp = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS.Attributes;
            [ByVal] public class N { public int P { get; set; } public int Calc(int a) { return a; } }
            [ByVal] public class C
            {
                N own;
                async Task<int> R() { await Task.Yield(); return 1; }
                public async Task<int> M() { own.P = await R(); return own.Calc(await R()); }
            }
            """, "C.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("__self->own.P(f.___x0___x1);", cpp);
        Assert.Contains("(__self->own.Calc(f.___x0___x1))", cpp);
    }

    [Theory]
    // a pointer another task could change is read before the await, as C# reads it
    [InlineData("mine.P = await R();", "f.__x0 = __self->mine;", "f.__x0->P(f.__x1);")]
    [InlineData("mine.v = await R();", "f.__x0 = __self->mine;", "f.__x0->v = f.__x1;")]
    [InlineData("mine.next.v += await R();", "f.__x0 = __self->mine->next;", "f.__x0->v = f.__x1 + f.__x2;")]
    [InlineData("Pick().v = await R();", "f.__x0 = C::Pick();", "f.__x0->v = f.__x1;")]
    // and so is an index
    [InlineData("cells[at] = await R();", "f.__x0 = C::at;", "C::cells[f.__x0] = f.__x1;")]
    [InlineData("int i = 0; cells[i] = await R() + i++;", "f.__x0 = f.i;", "C::cells[f.__x0] = __t")]
    // what is the task's own lands where it arrives
    [InlineData("N? mine = this.mine; mine.v = await R();", "f.mine->v = (int)__r.u.value; }", "")]
    [InlineData("own.v = await R();", "__self->own.v = (int)__r.u.value; }", "")]
    [InlineData("int i = at; cells[i + 1] = await R();", "C::cells[f.i + 1] = (int)__r.u.value; }", "")]
    // what the value rewrites is not the task's to keep: a `ref` place, the pointer a by-value place is embedded through
    [InlineData("int i = at; cells[i] = await V(Bump(ref i));", "f.__x0 = i;", "C::cells[f.__x0] = f.__x1;")]
    [InlineData("C? a = Self(); a.own.v = await V(Drop(ref a));", "f.__x0 = a;", "f.__x0->own.v = f.__x1;")]
    // a constant index waits nowhere
    [InlineData("cells[(int)2L] = await R();", "C::cells[(int)2LL] = (int)__r.u.value; }", "")]
    public void Transpile_AwaitedStore_ReachesItsTargetAheadOfTheAwait(string statement, string ahead, string store)
    {
        var cpp = _transpiler.Transpile($$"""
            using System.Threading.Tasks;
            using MinuteOS.Attributes;
            [ByVal] public class N { public int v; public N? next; public int P { get; set; } }
            [ByVal] public class C
            {
                N? mine;
                N own;
                static int at;
                static int[] cells;
                static N? Pick() { return null; }
                static C? Self() { return null; }
                static int Bump(ref int a) { return ++a; }
                static int Drop(ref C? a) { a = null; return 1; }
                async Task<int> R() { await Task.Yield(); return 1; }
                async Task<int> V(int a) { await Task.Yield(); return a; }
                public async Task M() { {{statement}} }
            }
            """, "C.cs").OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains(ahead, cpp);
        Assert.Contains(store, cpp);
    }

    [Theory]
    [InlineData("Speed = await R();", "__self->Speed(f.__x0);")]
    [InlineData("Speed += await R();", "__self->Speed(f.__x0 + f.__x1);")]
    [InlineData("Shared = await R();", "C::Shared(f.__x0);")]
    [InlineData("_ = await R() + await R();", "(void)__t0;")]
    [InlineData("_ = (await R());", "(void)f.__x0;")]
    public void Transpile_StoreOfAnAwaitedValue_IsBuiltByTheStoresOneRule(string statement, string emitted)
    {
        // where the value lands decides what storing it is, on every route: a setter is called, a discard keeps no storage
        var cpp = string.Concat(_transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C
            {
                public uint Speed { get; set; }
                public static uint Shared { get; set; }
                async Task<uint> R() { await Async.DelayTicks(1); return 1; }
                public async Task M() { 
            """ + statement + " } }", "C.cs").OutputFiles.Select(f => f.Content));
        Assert.Contains(emitted, cpp);
    }

    [Fact]
    public void Transpile_UsingDeclaration_Throws()
    {
        // The dialect has no dispose semantics - silence would leak.
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            [ByVal] public class Res : System.IDisposable { public void Dispose() { } }
            [ByVal] public class C
            {
                Res Open() => new Res();
                public void M() { using var r = Open(); }
            }
            """, "C.cs"));
        Assert.Contains("using", ex.Message);
    }

    [Fact]
    public void Transpile_ReturnAwaitNonInvocation_Throws()
    {
        // what a type parameter hides from the held-task rule still cannot be awaited
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C<T> where T : Task<int>
            {
                public async Task<int> M(T stash)
                {
                    await Async.DelayTicks(1);
                    return await stash;
                }
            }
            """, "C.cs"));
        Assert.Contains("return await", ex.Message);
    }

    [Fact]
    public void Transpile_AwaitCallReceiver_IsFramed()
    {
        // A local read only as the receiver of a call with awaited arguments still
        // crosses the suspension - it must be framed, not left a dead C++ local.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C2 { public void Push(int x) { } }
            [ByVal] public class C
            {
                C2? Get() => null;
                async Task<int> F() { await Async.DelayTicks(1); return 1; }
                public async Task M()
                {
                    var obj = Get();
                    obj.Push(await F());
                }
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("f.obj->Push(", cpp);
    }

    [Fact]
    public void Transpile_AwaitInCallee_Throws()
    {
        // The receiver expression is rendered after the arguments; an await inside
        // it would emit raw `await(...)` text.
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C2 { public void Push(int x) { } }
            [ByVal] public class C
            {
                async Task<C2?> GetAsync() { await Async.DelayTicks(1); return null; }
                public async Task M() { (await GetAsync()).Push(1); }
            }
            """, "C.cs"));
        Assert.Contains("callee", ex.Message);
    }

    // ===== review regressions: frame-slot liveness =====

    [Fact]
    public void Transpile_UserIntPtrCast_DoesNotFakeCfgEdge()
    {
        // `(nint)1234` renders as `(intptr_t)1234`; the CFG scrape used to read it
        // as an edge to state 1234 and crash indexing the liveness tables.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C
            {
                void Use(nint x) { }
                public async Task M()
                {
                    nint addr = (nint)1234;
                    await Async.DelayTicks(1);
                    addr = (nint)5678;
                    await Async.DelayTicks(1);
                    Use(addr);
                }
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("(intptr_t)1234", cpp);
    }

    [Fact]
    public void Transpile_StringLiteral_DoesNotFakeFrameWrite()
    {
        // A literal containing `f.count = ` used to scrape as a kill of the framed
        // `count`, truncating its live range so `other` could steal its slot.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C
            {
                void Log(string s) { }
                void Use(int x) { }
                int Seed() => 1;
                public async Task M()
                {
                    int count = Seed();
                    await Async.DelayTicks(1);
                    Log("f.count = ");
                    int other = Seed();
                    await Async.DelayTicks(1);
                    Use(count); Use(other);
                }
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("int count;", cpp);
        Assert.Contains("int other;", cpp);
        Assert.Contains("\"f.count = \"", cpp);   // the literal itself is untouched
    }

    [Fact]
    public void Transpile_AwaitFreeLoopInState_BlocksSlotSharing()
    {
        // Inside one state a C++ loop re-executes early lines after later ones, so
        // textually disjoint intervals are not proof of non-interference: x is read
        // on every iteration after z was written on the previous one.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C
            {
                bool Cond() => false;
                void Use(int v) { }
                int Seed() => 1;
                public async Task M()
                {
                    int x = Seed();
                    await Async.DelayTicks(1);
                    int z;
                    do { Use(x); z = Seed(); } while (Cond());
                    await Async.DelayTicks(1);
                    Use(z);
                }
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("int x;", cpp);
        Assert.Contains("int z;", cpp);
        Assert.DoesNotContain("_x_z", cpp);
    }

    [Fact]
    public void Transpile_ExprTemps_DoNotLeakAcrossMethods()
    {
        // _tempSlot survives into the next method's CFG pass unless cleared: the
        // second method's temps would render under the first method's colored
        // names, escaping its own liveness scrape. Every slot the body references
        // must exist in that method's frame struct.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C
            {
                async Task<uint> R() { await Async.DelayTicks(1); return 1; }
                public async Task A()
                {
                    if (await R() < await R() || await R() > 2) { await Async.DelayTicks(1); }
                }
                public async Task B()
                {
                    if (await R() + await R() > 1) { await Async.DelayTicks(1); }
                }
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        foreach (var frame in new[] { "__frame_C_A", "__frame_C_B" })
        {
            var start = cpp.IndexOf($"struct {frame}");
            Assert.True(start >= 0, $"{frame} missing");
            var decl = cpp.Substring(start, cpp.IndexOf('}', start) - start);
            var body = cpp.Substring(start);
            var end = cpp.IndexOf("struct __frame_", start + 1);
            if (end > start) body = cpp.Substring(start, end - start);
            foreach (System.Text.RegularExpressions.Match m in
                     System.Text.RegularExpressions.Regex.Matches(body, @"f\.(_*\w*__x\w*)"))
                Assert.Contains($" {m.Groups[1].Value};", decl);
        }
    }

    // ===== review regressions: split-state emission =====

    private static TranspilerDriver SplitTranspiler() => new(new TranspilerOptions
    {
        AsyncRuntimeInclude = "kernel2/async_transpiled.h",
        AsyncAbiInclude = "kernel2/abi.h",
    });

    [Fact]
    public void Transpile_SplitAsyncStates_BreakBecomesTailCall()
    {
        // break/continue transitions arrive brace-wrapped ({ __state = N; continue; })
        // and used to slip through the split rewrite verbatim.
        var result = SplitTranspiler().Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C
            {
                bool Cond() => false;
                public async Task M()
                {
                    while (true)
                    {
                        await Async.DelayTicks(1);
                        if (Cond()) break;
                    }
                }
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.DoesNotContain("__state", cpp);
        // every transition is a tail call AND carries the backend's musttail
        // attribute - loop backedges must not depend on the optimizer
        Assert.Matches(@"\{ \[\[clang::musttail, gnu::musttail\]\] return s\d+\(__base, __in\); \}", cpp);
        Assert.DoesNotMatch(@"(?<!musttail\]\]) return s\d+\(__base, __in\);", cpp);
        // pre-musttail toolchains warn on the attribute; the preamble silences them.
        // The clang-only pragma is guarded so gcc does not warn on it (-Wunknown-pragmas).
        Assert.Contains("#pragma GCC diagnostic ignored \"-Wattributes\"", cpp);
        Assert.Contains("#if defined(__clang__)\n#pragma clang diagnostic ignored \"-Wunknown-attributes\"\n#endif", cpp);
    }

    [Fact]
    public void Transpile_SplitAsyncStates_StringLiteralNotRewritten()
    {
        // The cont rewrite is anchored to the generator's `.cont = ` form and skips
        // string literals - user text must survive byte-identical.
        var result = SplitTranspiler().Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C
            {
                void Log(string s) { }
                public async Task M()
                {
                    await Async.DelayTicks(1);
                    Log("(contptr_t)(intptr_t)3");
                    await Async.DelayTicks(1);
                }
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("\"(contptr_t)(intptr_t)3\"", cpp);
        Assert.DoesNotContain("\"(contptr_t)&s3\"", cpp);
    }

    [Fact]
    public void Transpile_SplitAsyncStates_BaseCallGoesThroughSelf()
    {
        // Split states are static frame functions: base.M() needs the __self object.
        var result = SplitTranspiler().Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class B0 { protected void Configure(int x) { } }
            [ByVal] public class C : B0
            {
                public async Task M()
                {
                    await Async.DelayTicks(1);
                    base.Configure(2);
                }
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("__self->B0::Configure(2);", cpp);
    }

    // ===== review regressions: code/header generation =====

    [Fact]
    public void Transpile_ObjectInitializer_Throws()
    {
        // Dropping the member assignments compiles clean and runs with defaults.
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            [ByVal] public class Config { public int Timeout; }
            [ByVal] public class C
            {
                public void M() { var c = new Config { Timeout = 5 }; }
            }
            """, "C.cs"));
        Assert.Contains("initializer", ex.Message);
        // a target-typed `new()` takes no arguments either, but it is not a value-initialization
        ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            [ByVal] public class Config { public int Timeout; }
            [ByVal] public class C
            {
                public void M() { Config c = new() { Timeout = 5 }; }
            }
            """, "C.cs"));
        Assert.Contains("initializer", ex.Message);
    }

    [Fact]
    public void Transpile_GenericCall_EmitsTemplateArguments()
    {
        // An explicitly-instantiated generic call used to fall into the expression
        // comment fallback - valid C++ that silently discarded the call.
        var result = _transpiler.Transpile("""
            [ByVal] public class C
            {
                static T Get<T>() => default!;
                public int M() { return Get<int>(); }
            }
            """, "C.cs");
        var all = string.Concat(result.OutputFiles.Select(f => f.Content));
        Assert.Contains("Get<int>()", all);
        Assert.DoesNotContain("/* Get<int> */", all);
    }

    [Fact]
    public void Transpile_GenericClassStaticField_DefinedInline()
    {
        // A class template gets no .cpp definitions; a plain static declaration
        // would silently drop the initializer and never link.
        var result = _transpiler.Transpile("""
            [ByVal] public class Pool<T>
            {
                static int _count = 5;
                public int Count() { return _count; }
            }
            """, "Pool.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("static inline int _count = 5;", header);
    }

    [Fact]
    public void Transpile_StructAutoProperty_HasBackingField()
    {
        var result = _transpiler.Transpile("""
            public struct S
            {
                public int V { get; set; }
            }
            """, "S.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("_prop_V;", header);
    }

    [Fact]
    public void Transpile_NativeStubAutoProperty_NoBackingField()
    {
        // A [CppName] property is a duck-typed native member: a backing field would
        // be dead weight that changes the class layout.
        var result = _transpiler.Transpile("""
            using MinuteOS.Attributes;
            [ByVal] public class C
            {
                [CppName("CNT")] public uint Count { get; set; }
                public uint x;
            }
            """, "C.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.DoesNotContain("_prop_Count", header);
    }

    // ===== review regressions: whole-program units and API surface =====

    [Fact]
    public void Transpile_VectorTable_CoversArchitecturalExceptions()
    {
        // A table ending at the highest registered slot leaves HardFault fetching
        // arbitrary flash; slots 1-15 must always exist.
        var results = _transpiler.Transpile(new[]
        {
            new SourceFile("S.cs", """
                using MinuteOS.Attributes;
                public static class S { [Handler(1)] public static void Reset() { for (;;) { } } }
                """),
        });
        var vectors = results[^1].OutputFiles.First(f => f.RelativePath.EndsWith("__vectors.g.cpp")).Content;
        Assert.Contains("&minuteos_default_handler,   // 15", vectors);
    }

    [Fact]
    public void Transpile_SingleFileWithInit_ReturnsFileResult()
    {
        // The convenience overload used to .Single() over a batch that had grown a
        // generated init unit - InvalidOperationException instead of a result.
        var result = _transpiler.Transpile("""
            using MinuteOS.Attributes;
            public static class B { [Init] public static void Setup() { } }
            """, "B.cs");
        Assert.Contains(result.OutputFiles, f => f.RelativePath.EndsWith("B.h"));
    }

    [Fact]
    public void Transpiler_DoesNotMutateCallerTypeMap()
    {
        // The ABI include remap must act on a private copy: a shared TypeMap (or
        // options reused with a different AsyncAbiInclude) must stay pristine.
        var map = TypeMap.CreateDefault();
        int before = map.Includes.Values.Count(v => v == "kernel/async.h");
        Assert.True(before > 0);
        _ = new TranspilerDriver(new TranspilerOptions
        {
            TypeMap = map,
            AsyncAbiInclude = "custom/abi.h",
        });
        Assert.Equal(before, map.Includes.Values.Count(v => v == "kernel/async.h"));
    }

    // ===== round-two regressions =====

    [Fact]
    public void Transpile_ConditionalWriteInAllmanBody_DoesNotKillLiveness()
    {
        // A framed write inside an await-free `if` body (emitted Allman-style, the
        // brace on its own line) must NOT be treated as an unconditional kill - z's
        // value must survive when the branch is not taken, so it cannot share y's slot.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C
            {
                bool Cond() => false;
                int Seed() => 1;
                void Use(int v) { }
                public async Task M()
                {
                    int z = Seed();
                    int y = Seed();
                    await Async.DelayTicks(1);
                    Use(y);
                    if (Cond()) { z = Seed(); }
                    await Async.DelayTicks(1);
                    Use(z);
                }
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("int z;", cpp);
        Assert.Contains("int y;", cpp);
        Assert.DoesNotContain("_z_y", cpp);   // z and y must not be merged
    }

    // ===== M2 analysis half: per-instruction defs/uses interference =====

    [Fact]
    public void Transpile_MidStateKill_SplitsLiveRange_AllowsSlotSharing()
    {
        // Within one state: x's old value dies (Use), u is reborn and dies, then x
        // is redefined. The line-interval heuristic saw x spanning u's whole range
        // and kept them apart; per-instruction liveness sees the kill split x's
        // range (and u's dead first store keep u out of the state's live-in), so
        // the two never co-live and share one slot.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C
            {
                int Seed() => 1;
                void Use(int v) { }
                async Task<int> A() { await Async.DelayTicks(1); return 1; }
                public async Task M()
                {
                    int u = Seed();          // dead store: overwritten before any read
                    int x = await A();
                    Use(x);                  // x's old range ends
                    u = Seed();              // u reborn...
                    Use(u);                  // ...and dies
                    x = Seed();              // x redefined - the mid-state kill
                    await Async.DelayTicks(1);
                    Use(x);
                }
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("int _u_x;", cpp);
    }

    [Fact]
    public void Transpile_ParameterDeadAtEntry_StillConflictsWithEntryLiveVars()
    {
        // The entry seeds EVERY framed parameter into the frame, so each seeding
        // store is a def at entry - even for p, whose first body access is a write.
        // Without an entry def, p's only def site sees q long dead and the two
        // merge; the entry then seeds q first and p second into the shared slot,
        // and state 0 reads p's value where q's was expected.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C
            {
                int Seed() => 1;
                void Use(int v) { }
                public async Task M(int q, int p)
                {
                    Use(q);
                    await Async.DelayTicks(1);
                    p = Seed();
                    await Async.DelayTicks(1);
                    Use(p);
                }
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("int q;", cpp);
        Assert.Contains("int p;", cpp);
        Assert.DoesNotContain("_q_p", cpp);
        Assert.DoesNotContain("_p_q", cpp);
    }

    [Fact]
    public void Transpile_DeadStore_StillConflictsWithValuesLiveAcrossIt()
    {
        // v's final store is never read (a dead def), but it executes - it must
        // not land in a slot holding another value that is live across it.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C
            {
                int Seed() => 1;
                void Use(int v) { }
                public async Task M()
                {
                    int w = Seed();
                    int v = Seed();
                    Use(v);
                    await Async.DelayTicks(1);
                    v = Seed();              // dead store, w live across it
                    await Async.DelayTicks(1);
                    Use(w);
                }
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("int w;", cpp);
        Assert.Contains("int v;", cpp);
        Assert.DoesNotContain("_w_v", cpp);
        Assert.DoesNotContain("_v_w", cpp);
    }

    [Fact]
    public void Transpile_IndexerStoreAwait_IsAllowed()
    {
        // `buf[i] = await F()` targets an indexer (assignable operator[]), not a
        // property setter - it must lower to a store, not throw.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public unsafe class Buf { int* p; public ref int this[int i] => ref p[i]; }
            [ByVal] public class C
            {
                Buf buf;
                async Task<int> F() { await Async.DelayTicks(1); return 1; }
                public async Task M() { int i = 0; buf[i] = await F(); }
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("[f.i] = ", cpp);
    }

    [Fact]
    public void Transpile_StructStaticAutoProperty_IsInline()
    {
        var result = _transpiler.Transpile("""
            public struct S { public static int V { get; set; } = 1; }
            """, "S.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("static inline int _prop_V = 1;", header);
    }

    [Fact]
    public void Transpile_NestedAwaitInArgument_Throws()
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C
            {
                async Task<int> Inner() { await Async.DelayTicks(1); return 1; }
                async Task<int> Outer(int x) { await Async.DelayTicks(1); return x; }
                public async Task M() { var v = await Outer(await Inner()); }
            }
            """, "C.cs"));
        Assert.Contains("awaited argument", ex.Message);
    }

    [Fact]
    public void Transpile_BareTaskNestedReturn_LowersAsReturnAwait()
    {
        // A `return <task>` wrapped in await-free control flow must be state-lowered
        // (return-await), not handed to the plain generator with the wrong ABI.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C
            {
                async Task Child() { await Async.DelayTicks(1); }
                bool Cond() => false;
                public Task M() { if (Cond()) return Child(); return Child(); }
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.DoesNotContain("_drComplete(&f.__async, f.__caller, f.__suspended, (intptr_t)(Child", cpp);
    }

    [Theory]
    [InlineData("async Task Child() => await Async.DelayTicks(10);", "return _drSuspend(__ret, __retf, _ASYNC_RES(::Timeout::__raw_value(::Timeout::Ticks(10)), AsyncResult::Delay));")]
    [InlineData("Task Child() => Async.DelayTicks(10);", "return _drSuspend(__ret, __retf, _ASYNC_RES(::Timeout::__raw_value(::Timeout::Ticks(10)), AsyncResult::Delay));")]
    [InlineData("public virtual async Task Child() => await Async.DelayTicks(10);", "return _drSuspend(__ret, __retf, _ASYNC_RES(::Timeout::__raw_value(::Timeout::Ticks(10)), AsyncResult::Delay));")]
    [InlineData("Task Child() => Async.WaitMask(ref w, 1u, 1u);", "return _drSuspend(__ret, __retf, WaitMask(w, 1u, 1u));")]
    [InlineData("Task Child() { return Async.WaitMask(ref w, 1u, 1u); }", "return _drSuspend(__ret, __retf, WaitMask(w, 1u, 1u));")]
    [InlineData("Task Child() { if (w == 0) return Async.DelayTicks(10); return Framed(); }", "return Framed(__ret, __retf);")]
    public void Transpile_FramelessChild_RegistersItsLinkage(string child, string suspension)
    {
        // Whoever returns a suspension has registered the task's resume: a child
        // with no frame registers its linkage, which is the parent's resume. The
        // parent never registers for a transpiled child - it cannot know which
        // body ran (a virtual call, a forwarder with two ends).
        var result = _transpiler.Transpile($$"""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C
            {
                uint w;
                async Task Framed() { await Async.DelayTicks(1); Work(); }
                {{child}}
                void Work() { }
                public async Task Parent() { await Child(); Work(); }
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains(suspension, cpp);
        Assert.Contains("{ __async_res_t __r { __self->Child(&s1, __base) };", cpp);
        Assert.Contains("if (__r.u.type != AsyncResult::Complete) { f.__dr.suspended = true; return __r.p; }", cpp);
        Assert.DoesNotMatch(@"_drSuspend\(&s\d+, __base, __r\.p\)", cpp);   // the parent registering its own resume
    }

    [Fact]
    public void Transpile_FramelessChild_ResumesItsParentWithTheResult()
    {
        // After a suspension the parent reads what the wake delivered: a wait's
        // outcome, and - for a virtual call, whose override may be framed and
        // throw - an exception, whatever the declared method looks like.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C
            {
                uint w;
                public virtual async Task V() => await Async.DelayTicks(10);
                Task<bool> W() { return Async.WaitMask(ref w, 1u, 1u); }
                void Work(bool b) { }
                public async Task Parent() { await V(); bool b = await W(); Work(b); }
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("if (_ASYNC_RES_IS_EXCEPTION(__in)) return _drPropagate(::MemPoolGet<__frame_C_Parent>(), __base, __in);", cpp);
        Assert.Contains("(bool)_ASYNC_RES_VALUE(__in);", cpp);
    }

    [Fact]
    public void Transpile_MutualAsyncRecursion_BothFramed()
    {
        // Each awaits the other: both are framed, and each frame is a friend.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            [ByVal] public class R
            {
                public async Task Ping(int n) { if (n > 0) { await Pong(n - 1); } }
                public async Task Pong(int n) { if (n > 0) { await Ping(n - 1); } }
            }
            """, "R.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("friend struct __frame_R_Ping;", header);
        Assert.Contains("friend struct __frame_R_Pong;", header);
    }


    // ===== [Worker] stackful lowering =====

    [Fact]
    public void Transpile_WorkerMethod_LowersLinear()
    {
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                uint gate;
                async Task<uint> Child() { await Async.DelayTicks(1); return 5; }
                [Worker] async Task<uint> Crunch(uint seed)
                {
                    uint acc = seed * 2;                                   // real local
                    await Async.DelayTicks(10);                            // intrinsic -> yield
                    acc += await Child();                                  // child via linkage
                    if (!await Async.WaitMask(ref gate, 1u, 1u)) acc = 0;  // wait in a condition
                    return acc;
                }
            }
            """, "W.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;

        // entry: standard async ABI, seeds the worker, parks one pass
        Assert.Contains("async_res_t Crunch(_drState __ret, void* __retf, unsigned seed);", header);
        Assert.Contains("friend struct __wk_W_Crunch;", header);
        Assert.Contains("_WkCb __wk; W* __self; unsigned seed;", cpp);
        Assert.Contains("_wkEnter(::MemPoolGet<__wk_W_Crunch>(), __ret, __retf, &__wk_W_Crunch::__body)", cpp);
        Assert.Contains("__w->seed = seed;", cpp);
        Assert.Contains("return _drSuspend(&_wkResume, __w, _ASYNC_RES(0, AsyncResult::Sleep));", cpp);
        Assert.Contains("#include <minuteos/worker.h>", cpp);

        // body: LINEAR - no state machine, params in the wcb, locals real
        Assert.DoesNotContain("__wk_W_Crunch::s0", cpp);
        Assert.Contains("f.seed * 2", cpp);   // param via the wcb (TAC may hoist the product)
        Assert.Contains("_wkYield(_ASYNC_RES(::Timeout::__raw_value(::Timeout::Ticks(10)), AsyncResult::Delay));", cpp);
        // transpiled child: worker's resume as the call linkage; wait family frameless
        Assert.Contains("__self->Child(&_wkResume, __base)", cpp);
        Assert.Contains("WaitMask(__self->gate, 1u, 1u)", cpp);
        Assert.Contains("if (__r.u.type != AsyncResult::Complete) __r.p = _wkYield(__r.p);", cpp);
        // nothing throws in this program - no exception checks anywhere
        Assert.DoesNotContain("IsException", cpp);
        Assert.Contains("return _ASYNC_RES((intptr_t)(acc), AsyncResult::Complete);", cpp);
    }

    [Fact]
    public void Transpile_WorkerThrowAndThrowingChild_UseResultChannel()
    {
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            using MinuteOS.Attributes;
            [Exception] [ByVal] public class Fault : System.Exception { public Fault(int code) { } }
            [ByVal] public class W
            {
                async Task<int> Risky() { await Async.DelayTicks(1); throw new Fault(3); }
                [Worker] async Task<int> M()
                {
                    int v = await Risky();          // can throw -> checked, propagates by return
                    if (v < 0) throw new Fault(v);  // worker's own throw -> packed result
                    return v;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("if (__r.u.IsException()) return __r.p;", cpp);
        Assert.Contains("(AsyncResult)::kernel::ExceptionType(Fault));", cpp);
    }

    [Fact]
    public void Transpile_AwaitOfUnqualifiedSameClassStatic_QualifiesCallee()
    {
        // A state function prints at namespace scope (a frame-struct static), so
        // a bare same-class static awaited callee must be type-qualified - the
        // same rule TranslateIdentifier applies to plain calls in that scope.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                static async Task<int> Pure(int x) { await Async.DelayTicks(1); return x; }
                public async Task M() { int v = await Pure(1); Use(v); await Async.DelayTicks((uint)v); }
                static void Use(int v) { }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("W::Pure(", cpp);
        Assert.DoesNotContain("{ Pure(", cpp);
    }

    [Fact]
    public void Transpile_RefLocalAcrossSuspension_FailsLoud()
    {
        // A frame slot stores a value, not a re-seatable C++ reference: a by-ref
        // local that crosses a suspension would silently demote to a copy, and
        // writes through it after the resume would be lost. Roslyn accepts the
        // shape (C# 13 ref-in-async), so the lowering must reject it itself.
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            using System.Threading.Tasks;
            [ByVal] public class W {
                static int _v;
                static async Task<int> X() { return 1; }
                public static async Task<int> M() { ref int r = ref _v; await X(); return r; }
            }
            """, "W.cs"));
        Assert.Contains("crosses a suspension", ex.Message);
    }

    [Fact]
    public void Transpile_RefLocalWithinOneState_StillEmitsReference()
    {
        // A by-ref local that never crosses a suspension stays a plain local of
        // one state function and keeps real reference semantics, like sync.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            [ByVal] public class W {
                static int _v;
                static async Task<int> X() { return 1; }
                public static async Task<int> M() { ref int r = ref _v; r = 5; await X(); return _v; }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("int& r = W::_v;", cpp);
    }

    [Fact]
    public void Transpile_RefLocalInSyncBody_EmitsReference()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class W {
                static int _v;
                static int F() { ref int r = ref _v; r = 5; return _v; }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("int& r = _v;", cpp);
    }

    // ===== whole-program can-throw analysis: exception-check elision =====

    [Fact]
    public void Transpile_ThrowFreeAwait_ElidesExceptionChecks()
    {
        // No method in the program throws, so no await can ever deliver an
        // exception result - the propagation checks are elided on both paths.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                async Task<int> Pure() { await Async.DelayTicks(1); return 1; }
                public async Task M() { int v = await Pure(); Use(v); }
                static void Use(int v) { }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.DoesNotContain("IsException", cpp);
        Assert.DoesNotContain("_ASYNC_RES_IS_EXCEPTION", cpp);
        Assert.DoesNotContain("_drPropagate", cpp);
    }

    [Fact]
    public void Transpile_ThrowingChildAwait_KeepsExceptionChecks()
    {
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            using MinuteOS.Attributes;
            [Exception] [ByVal] public class BusError : System.Exception { public BusError(int code) { } }
            [ByVal] public class W
            {
                async Task<int> Risky(int x)
                {
                    await Async.DelayTicks(1);
                    if (x < 0) throw new BusError(x);
                    return x;
                }
                public async Task M() { int v = await Risky(3); Use(v); }
                static void Use(int v) { }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // the thrower emits _drThrow; the awaiter keeps both propagation checks
        Assert.Matches(@"return _drThrow\(::MemPoolGet<__frame_W_Risky>\(\), __base, \(intptr_t\)\(f\.x\), ::kernel::ExceptionType\(BusError\)\);", cpp);
        Assert.Contains("if (__r.u.IsException())", cpp);
        Assert.Contains("if (_ASYNC_RES_IS_EXCEPTION(__in))", cpp);
    }

    [Fact]
    public void Transpile_Async_StatementPositionThrow_IsTypedClose()
    {
        // A straight-line throw at state scope is a typed terminator (DrThrow,
        // docs/tac-ir.md M3), like the completes - not text inside a deferred
        // statement; the preceding expression statement is a rendered parts line.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            using MinuteOS.Attributes;
            [Exception] [ByVal] public class Fault : System.Exception { public Fault(int code) { } }
            [ByVal] public class W
            {
                async Task<int> M(int x)
                {
                    await Async.DelayTicks(1);
                    Use(x);
                    throw new Fault(x + 1);
                }
                static void Use(int v) { }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("Use(f.x);", cpp);
        Assert.Contains("return _drThrow(::MemPoolGet<__frame_W_M>(), __base, (intptr_t)(f.x + 1), ::kernel::ExceptionType(Fault));", cpp);
    }

    [Fact]
    public void Transpile_Async_JumpScopeStateInstructions_WrapTheirTemps()
    {
        // In a jump-scope async body, a statement-position parts line or
        // terminator whose render flushes TAC temps brace-wraps them (the
        // discipline GenerateStatement applies to deferred statements), so the
        // goto passes over complete blocks and never crosses an auto&&
        // initialization.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                static int F(int v) { return v + 1; }
                async Task<int> M(int a)
                {
                    await Async.DelayTicks(1);
                    if (a > 0) goto skip;
                    a = F(a) * 2;
                    skip:
                    a = a + 1;
                    return F(a) * 3;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("goto skip;", cpp);
        // the expression statement's temps split inside their own brace scope
        Assert.Matches(@"\{\s*(?:#line[^\n]*\n)?\s*auto&& __t\d+ = W::F\(f\.a\);[\s\S]*?f\.a = __t\d+;\s*\}", cpp);
        // the return terminator's temps wrap too, the complete inside the block
        Assert.Matches(@"\{\s*(?:#line[^\n]*\n)?\s*auto&& __t\d+ = W::F\(f\.a\);[\s\S]*?return _drComplete\(::MemPoolGet<__frame_W_M>\(\), __base, \(intptr_t\)\(__t\d+\)\);\s*\}", cpp);
    }

    [Fact]
    public void Transpile_Async_StatementPositionDeclarations_AreInstructions()
    {
        // Statement-position declarations in an async body are parts
        // instructions: a framed local renders as its slot store, and the
        // initializer joins the split set (sync bodies split it since M1; the
        // deferral had kept it folded). In a jump scope the declaration stays
        // one foldable statement (the recorded residue, docs/tac-ir.md).
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                static int F(int v) { return v + 1; }
                async Task<int> M(int a)
                {
                    int x = F(a) + 2;
                    await Async.DelayTicks(1);
                    return x;
                }
                async Task<int> J(int a)
                {
                    await Async.DelayTicks(1);
                    if (a > 0) goto skip;
                    a = a + 1;
                    skip:
                    int y = F(a) + 2;
                    return y;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // x crosses the await -> framed; its initializer splits, capped by the slot store
        Assert.Contains("auto&& __t0 = W::F(f.a);", cpp);
        Assert.Contains("auto&& __t1 = __t0 + 2;", cpp);
        Assert.Contains("f.x = __t1;", cpp);
        // in the jump-scope body the declaration keeps its initializer folded
        Assert.Contains("int y = W::F(f.a) + 2;", cpp);
    }

    [Fact]
    public void Transpile_Async_UsingDeclaration_Throws()
    {
        // The await-free deferral used to slip an async `using var` past the
        // rejection - a silent leak; the declaration instruction fails loud.
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class R : System.IDisposable
            {
                public void Dispose() { }
                public static R Open() { return new R(); }
            }
            [ByVal] public class W
            {
                async Task M()
                {
                    using var r = R.Open();
                    await Async.DelayTicks(1);
                }
            }
            """, "W.cs"));
        Assert.Contains("`using` declarations are not supported", ex.Message);
    }

    [Fact]
    public void Transpile_Async_AwaitFreeIf_DissolvesToInlineBlocks()
    {
        // An await-free `if` at state scope is sub-state blocks (docs/tac-ir.md
        // M3): the analyses see real branch/join control flow, and the printer
        // re-folds the group into structured C++ inside ONE state function - no
        // transitions between the blocks, and a local crossing blocks of one
        // group stays a plain C++ local (the framing decision counts groups).
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                static void Use(int v) { }
                async Task<int> N(int a)
                {
                    await Async.DelayTicks(1);
                    int v = a + 1;
                    if (v > 2) Use(v);
                    if (a > 0) return v;
                    return v + a;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // v spans the branch blocks and both returns, all in state 1's group
        Assert.Contains("int v = __t0;", cpp);
        Assert.DoesNotContain("f.v", cpp);
        // the arm's return closes its block inside the folded braces
        Assert.Matches(@"if \(__t2\)\s*\{\s*return _drComplete\(::MemPoolGet<__frame_W_N>\(\), __base, \(intptr_t\)\(v\)\);\s*\}", cpp);
        // blocks are not state functions: only the entry and the resume exist
        Assert.Contains("static async_res_t s1", cpp);
        Assert.DoesNotContain("static async_res_t s2", cpp);
    }

    [Fact]
    public void Transpile_Async_InlineIfArms_KeepScopeAndNest()
    {
        // Arm blocks print braced, so disjoint same-named arm locals stay
        // distinct C++ locals, and nested/else-if chains fold recursively.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                static void Use(int v) { }
                async Task<int> M(int a)
                {
                    await Async.DelayTicks(1);
                    if (a > 0)
                    {
                        int w = a * 2;
                        if (w > 4) Use(w);
                        else if (a == 1) Use(a);
                        else { int q = w + 1; Use(q); }
                    }
                    else
                    {
                        int w = a - 2;
                        Use(w);
                    }
                    return a;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(cpp, @"int w = __t\d+;").Count);
        Assert.Matches(@"int q = __t\d+;", cpp);
        // the whole construct folds into the resume state's function
        Assert.DoesNotContain("static async_res_t s2", cpp);
    }

    [Fact]
    public void Transpile_Async_AwaitFreeWhile_DissolvesToBlocks()
    {
        // An await-free `while` at state scope is header/body/after blocks with
        // a real CFG backedge - no all-pairs backedge rule for a dissolved
        // loop. The printer keeps the deferred render's two M2 shapes: a
        // call-free condition folds as `while (c)`, a call condition prints the
        // for(;;)-rewrite with its TAC inside the loop; plain break/continue
        // bind to the printed loop.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                static void Use(int v) { }
                static bool P(int v) { return v > 0; }
                async Task<int> M(int a)
                {
                    await Async.DelayTicks(1);
                    int i = 0;
                    while (i < a)
                    {
                        if (P(i)) { i = i + 2; continue; }
                        Use(i);
                        if (i > 10) break;
                        i = i + 1;
                    }
                    while (P(a)) { a = a - 1; }
                    return a + i;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // trivial condition folds; i stays a plain local across all the blocks
        Assert.Contains("while (i < f.a)", cpp);
        Assert.Contains("int i = 0;", cpp);
        Assert.DoesNotContain("f.i", cpp);
        // plain break/continue inside the printed loop
        Assert.Matches(@"i = __t\d+;\s*continue;", cpp);
        Assert.Matches(@"if \(__t\d+\)\s*\{\s*break;\s*\}", cpp);
        // call condition prints the rewrite, TAC inside the loop
        Assert.Matches(@"for \(;;\)\s*\{\s*if \(!\(W::P\(f\.a\)\)\) break;", cpp);
        // everything folds into the resume state's single function
        Assert.DoesNotContain("static async_res_t s2", cpp);
    }

    [Fact]
    public void Transpile_Async_AwaitFreeDoAndFor_DissolveToBlocks()
    {
        // Dissolved do/for at state scope keep the deferred render's contracts:
        // a call-conditioned do prints the tail rewrite - `continue` (even from
        // inside a dissolved arm) becomes the synthesized-label goto, so the
        // condition is never skipped - while a folded condition keeps C++'s own
        // do-while; a loop nested inside a rewrite-do binds its plain continue
        // to itself, not the outer label. A for's init is braced with the loop,
        // so sibling loops may declare the same counter.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                static void Use(int v) { }
                static bool P(int v) { return v > 0; }
                async Task<int> M(int a)
                {
                    await Async.DelayTicks(1);
                    do
                    {
                        if (a > 5) { a = a - 3; continue; }
                        while (a > 0) { a = a - 1; continue; }
                    }
                    while (P(a));
                    do { Use(a); } while (a < 3);
                    for (int i = 0; i < 3; i++) { Use(i); }
                    for (int i = 9; P(i); i = i - 1) { Use(i); }
                    return a;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // rewrite-do: continue from the arm block goes to the tail label
        Assert.Matches(@"f\.a = __t\d+;\s*goto __cond0;", cpp);
        Assert.Contains("__cond0:;", cpp);
        Assert.Contains("if (!(W::P(f.a))) break;", cpp);
        // the nested while keeps its own plain continue
        Assert.Matches(@"f\.a = __t\d+;\s*continue;", cpp);
        // trivial do keeps the native form
        Assert.Matches(@"do\s*\{\s*(?:#line[^\n]*\n)?\s*W::Use\(f\.a\);\s*\}\s*(?:#line[^\n]*\n)?\s*while \(f\.a < 3\);", cpp);
        // sibling fors redeclare the counter inside their own brace scopes
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(cpp, @"int i = ").Count);
        Assert.Contains("if (!(W::P(i))) break;", cpp);
        // everything folds into the resume state's single function
        Assert.DoesNotContain("static async_res_t s2", cpp);
    }

    [Fact]
    public void Transpile_Async_AwaitFreeForeach_DissolvesToBlocks()
    {
        // A dissolved foreach prints the native range-for; its body is block IR
        // (the arm if folds inside), the iteration variable a plain local.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                static void Use(int v) { }
                static readonly int[] table = { 1, 2, 3 };
                async Task<int> M(int a)
                {
                    await Async.DelayTicks(1);
                    foreach (var v in table)
                    {
                        if (v == a) break;
                        Use(v);
                    }
                    return a;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("for (auto v : W::table)", cpp);
        Assert.Matches(@"if \(__t\d+\)\s*\{\s*break;\s*\}", cpp);
        Assert.DoesNotContain("f.v", cpp);
        Assert.DoesNotContain("static async_res_t s2", cpp);
    }

    [Fact]
    public void Transpile_Async_StateScopeGotoAndLabels_AreBlocks()
    {
        // Labels at state scope are block entries and plain gotos typed jumps
        // (docs/tac-ir.md M3): the CFG carries the real goto flow, labels print
        // at their source position, and a label whose fallthrough is dead
        // (after a return) still prints - reached only by gotos.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                static int F(int v) { return v + 1; }
                async Task<int> M(int a)
                {
                    await Async.DelayTicks(1);
                    if (a > 9) goto done;
                    back:
                    a = F(a) * 2;
                    if (a < 100) goto back;
                    return a;
                    done:
                    a = 0;
                    return a;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("back:;", cpp);
        Assert.Contains("goto back;", cpp);
        Assert.Contains("goto done;", cpp);
        // the dead-fallthrough label prints after the main chain, then its body
        Assert.Matches(@"done:;\s*(?:#line[^\n]*\n)?\s*f\.a = 0;", cpp);
        Assert.DoesNotContain("static async_res_t s2", cpp);
    }

    [Fact]
    public void Transpile_Async_GotoAcrossSuspension_Throws()
    {
        // The deferred render used to emit this goto into a different state
        // function - C++ that cannot compile; the block lowering rejects it at
        // the source instead.
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                async Task<int> M(int a)
                {
                    back:
                    a = a + 1;
                    await Async.DelayTicks(1);
                    if (a < 3) goto back;
                    return a;
                }
            }
            """, "W.cs"));
        Assert.Contains("crosses a suspension point", ex.Message);
    }

    [Fact]
    public void Transpile_Async_GotoBody_DissolvesStructuredConstructs()
    {
        // A goto-carrying body no longer defers its structured statements: the
        // if dissolves (its flushed condition temps wrap the whole construct),
        // arm-scoped labels print at their source position inside the arm
        // braces - even after a close, via the unconditional fallthrough jump -
        // so their statements can reference arm locals.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                static int F(int v) { return v + 1; }
                static void Use(int v) { }
                async Task<int> M(int a)
                {
                    await Async.DelayTicks(1);
                    if (a > 0)
                    {
                        int v = F(a);
                        if (v > 3) goto l2;
                        goto l3;
                        l2: Use(v);
                        l3: Use(v + 1);
                    }
                    return a;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // the outer if folds with its cond temp wrapped
        Assert.Matches(@"\{\s*(?:#line[^\n]*\n)?\s*auto&& __t0 = f\.a > 0;\s*(?:#line[^\n]*\n)?\s*if \(__t0\)", cpp);
        // the dead-fallthrough arm label prints in place, its statement using the arm local
        Assert.Matches(@"goto l3;\s*(?:#line[^\n]*\n)?\s*l2:;\s*(?:#line[^\n]*\n)?\s*W::Use\(v\);", cpp);
        Assert.Contains("l3:;", cpp);
        Assert.DoesNotContain("static async_res_t s2", cpp);
    }

    [Fact]
    public void Transpile_Async_AwaitFreeSwitch_DissolvesToDispatch()
    {
        // An await-free switch at block scope is an N-way DrDispatch over
        // section blocks: the print is a real C++ switch (goto-case targets
        // keep their __case_* label), section statements dissolve under the
        // jump-scope disciplines - a splitting statement wraps, a declaration
        // keeps the fold - and a section return closes in place.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                static int F(int v) { return v + 1; }
                static void Use(int v) { }
                async Task<int> M(int a)
                {
                    await Async.DelayTicks(1);
                    switch (a)
                    {
                        case 1:
                            a = F(a) * 2;
                            break;
                        case 2:
                        case 3:
                            if (a > 2) goto case 1;
                            return a;
                        default:
                            int d = F(a);
                            Use(d);
                            break;
                    }
                    return a + 1;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("switch (f.a)", cpp);
        Assert.Matches(@"case 1:\s*__case_0_1:;", cpp);
        Assert.Matches(@"case 2:\s*case 3:", cpp);
        Assert.Contains("goto __case_0_1;", cpp);
        // the section return closes in place; the declaration keeps the fold
        Assert.Contains("return _drComplete(::MemPoolGet<__frame_W_M>(), __base, (intptr_t)(f.a));", cpp);
        Assert.Contains("int d = W::F(f.a);", cpp);
        Assert.DoesNotContain("static async_res_t s2", cpp);
    }

    [Fact]
    public void Transpile_GotoCaseHexDecimal_LabelKeyedBySemanticConstant()
    {
        // A `case` and a `goto case` may spell the same constant differently; the
        // __case_* label is keyed by the SEMANTIC constant (0x0A == 10), so the
        // section label and the goto target must agree rather than diverging into
        // __case_0x0A vs __case_10 (an undefined-label compile error).
        var result = _transpiler.Transpile("""
            [ByVal] public class W
            {
                static void Use(int v) { }
                public static int M(int a)
                {
                    switch (a)
                    {
                        case 0x0A:
                            Use(a);
                            return 1;
                        case 2:
                            goto case 10;
                    }
                    return 0;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // the section label and the goto agree on one name (0x0A == 10), whatever
        // the switch-id prefix
        var label = System.Text.RegularExpressions.Regex.Match(cpp, @"case 0x0A:\s*(__case_\w+):;").Groups[1].Value;
        Assert.NotEqual("", label);
        Assert.Contains($"goto {label};", cpp);
    }

    [Fact]
    public void Transpile_NestedSwitchSharedCaseValue_NoLabelCollision()
    {
        // An inner switch's `goto case 1` binds to the INNER switch; it must not
        // make the outer switch's like-valued `case 1` section emit a second
        // __case_1 label - both dissolve into one function, so a duplicate label
        // would be a g++ compile error.
        var result = _transpiler.Transpile("""
            [ByVal] public class W
            {
                static void A() { }
                static void B() { }
                public static void M(int a, int b)
                {
                    switch (a)
                    {
                        case 1:
                            switch (b)
                            {
                                case 1: A(); break;
                                case 2: goto case 1;
                            }
                            break;
                        default:
                            B();
                            break;
                    }
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // the only goto-target label is the inner switch's `case 1`; the outer's
        // `case 1` gets none (its scan excludes the inner goto), and no label
        // repeats - a repeat would be a duplicate-label compile error
        var labels = System.Text.RegularExpressions.Regex.Matches(cpp, @"(__case_\w+):;")
            .Select(m => m.Groups[1].Value).ToList();
        Assert.Single(labels);
        Assert.Equal(labels.Count, labels.Distinct().Count());
        Assert.Contains($"goto {labels[0]};", cpp);
    }

    [Fact]
    public void Transpile_SiblingSwitchesSharedCaseValue_LabelsDoNotCollide()
    {
        // Two separate switches in one body, each with its own `goto case 1`: the
        // __case_* labels must be unique per switch, or the two dissolved switches
        // emit the same label in one function (a g++ duplicate-label error).
        var result = _transpiler.Transpile("""
            [ByVal] public class W
            {
                static void A() { }
                static void B() { }
                public static void M(int a, int b)
                {
                    switch (a) { case 1: A(); break; case 2: goto case 1; }
                    switch (b) { case 1: B(); break; case 2: goto case 1; }
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        var labels = System.Text.RegularExpressions.Regex.Matches(cpp, @"(__case_\w+):;")
            .Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(2, labels.Count);                           // one target label per switch
        Assert.Equal(labels.Count, labels.Distinct().Count());   // and they do not collide
    }

    [Fact]
    public void Transpile_Async_AwaitFreeBareBlock_DissolvesToBracedSubState()
    {
        // The last deferred construct at block scope (docs/tac-ir.md M3): an
        // await-free bare block is its own braced sub-state, so two disjoint
        // same-named locals stay distinct C++ locals - the collision that kept
        // it deferred - and the analyses see the body's statements instead of
        // one atomic instruction. Inside the braces the body is not jump-scoped
        // (no outer case label can enter), so a declaration splits; a section's
        // bare block still lets its case label pass over the whole block.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                static int F(int v) { return v + 1; }
                static void Use(int v) { }
                async Task<int> M(int a)
                {
                    await Async.DelayTicks(1);
                    switch (a)
                    {
                        case 1:
                            { int x = a * 2; Use(x); }
                            break;
                        default:
                            { int x = a; Use(x); }
                            return a;
                    }
                    { int x = F(a); Use(x); }
                    return a;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // three disjoint bare blocks each brace their own `int x` - no collision
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(cpp, @"int x = ").Count);
        // a case label passes over the braced block, whose body splits inside it
        Assert.Matches(@"case 1:\s*\{", cpp);
        Assert.Contains("auto&& __t0 = f.a * 2;", cpp);
        // the state-scope bare block braces its body too
        Assert.Matches(@"\{\s*#line \d+ ""W.cs""\s*int x = W::F\(f.a\);\s*W::Use\(x\);\s*\}", cpp);
        // blocks fold into the resume state's function - no transitions
        Assert.DoesNotContain("static async_res_t s2", cpp);
    }

    [Fact]
    public void Transpile_TransitiveThrow_PropagatesThroughAwaitChain()
    {
        // A awaits B awaits the thrower: B can deliver the exception it
        // propagates, so A's await of B keeps its checks - while an await of a
        // genuinely pure sibling in the same program loses them.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            using MinuteOS.Attributes;
            [Exception] [ByVal] public class Fault : System.Exception { public Fault(int code) { } }
            [ByVal] public class W
            {
                async Task<int> Thrower() { await Async.DelayTicks(1); throw new Fault(1); }
                async Task<int> B() { int v = await Thrower(); return v + 1; }
                async Task<int> Pure() { await Async.DelayTicks(1); return 2; }
                public async Task A()
                {
                    int x = await B();
                    int y = await Pure();
                    Use(x + y);
                }
                static void Use(int v) { }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // A's await of B checks; A's await of Pure does not - so exactly the
        // B/Thrower await sites carry checks (2 inline + 2 resume)
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(cpp, @"if \(__r\.u\.IsException\(\)\)").Count);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(cpp, @"if \(_ASYNC_RES_IS_EXCEPTION\(__in\)\)").Count);
    }

    [Fact]
    public void Transpile_RecursiveThrowFreeAsync_AnalysisConverges()
    {
        // A self-awaiting cycle without a throw resolves to "cannot throw"
        // (and the fixpoint terminates).
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class W
            {
                public async Task<int> Count(int n)
                {
                    if (n == 0) { return 0; }
                    await Async.DelayTicks(1);
                    int v = await Count(n - 1);
                    return v + 1;
                }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.DoesNotContain("IsException", cpp);
        Assert.DoesNotContain("_ASYNC_RES_IS_EXCEPTION", cpp);
    }

    [Fact]
    public void Transpile_VirtualAwait_StaysConservative()
    {
        // Dynamic dispatch: any override could throw, so the checks stay.
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public abstract class Dev
            {
                public abstract Task<int> Read();
            }
            [ByVal] public class W
            {
                public async Task M(Dev? d) { int v = await d.Read(); Use(v); }
                static void Use(int v) { }
            }
            """, "W.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("if (__r.u.IsException())", cpp);
        Assert.Contains("if (_ASYNC_RES_IS_EXCEPTION(__in))", cpp);
    }

    [Fact]
    public void Transpile_FramelessTimeout_RawEncoded()
    {
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            using MinuteOS;
            [ByVal] public class C
            {
                public Task M(Timeout t) => Async.DelayTimeout(t);
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("::Timeout::__raw_value(", cpp);
    }

    [Fact]
    public void Transpile_NullableObject_IsSinglePointer()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class C { public void M(object? ctx) { } }
            """, "C.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("void* ctx", header);
        Assert.DoesNotContain("void** ctx", header);
    }

    [Fact]
    public void Transpile_ActionOfOne_SubstitutesTypeArgument()
    {
        var result = _transpiler.Transpile("""
            using System;
            [ByVal] public class C { public Action<int> cb; }
            """, "C.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("Delegate<void, int>", header);
        Assert.DoesNotContain("TArgs", header);
    }

    [Fact]
    public void Transpile_FuncOfResultOnly_HasNoTrailingComma()
    {
        var result = _transpiler.Transpile("""
            using System;
            [ByVal] public class C { public Func<bool> poll; }
            """, "C.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("Delegate<bool>", header);
        Assert.DoesNotContain("TResult", header);
        Assert.DoesNotContain("Delegate<bool, >", header);
    }

    [Fact]
    public void Transpile_RegisterFieldIncrement_Throws()
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            using MinuteOS.Attributes;
            [RegisterFields("TIM_CCMR1")] public struct Ccmr1 { public uint OC1M { get; set; } }
            [ByVal] public class C
            {
                Ccmr1 r;
                public void M() { r.OC1M++; }
            }
            """, "C.cs"));
        Assert.Contains("register field", ex.Message);
    }

    [Fact]
    public void Transpile_NullCoalescing_BecomesTheElvisOperator()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class Node { public Node? next; public Node? M(Node? fallback) => next ?? fallback; }
            """, "Node.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("return next ?: fallback;", header);
    }

    [Fact]
    public void Transpile_IsExpression_Throws()
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            [ByVal] public class T { }
            [ByVal] public class C { public bool M(object o) => o is T; }
            """, "C.cs"));
        Assert.Contains("RTTI", ex.Message);
    }

    [Fact]
    public void Transpile_Nameof_BecomesStringConstant()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class C { int state; public void Log(string s) { } public void M() { Log(nameof(state)); } }
            """, "C.cs");
        var all = string.Concat(result.OutputFiles.Select(f => f.Content));
        Assert.Contains("\"state\"", all);
        Assert.DoesNotContain("nameof", all);
    }

    [Fact]
    public void Transpile_DigitSeparators_Stripped()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class C { public const uint Mask = 0xF0F0_F0F0; public const int Big = 1_000_000; }
            """, "C.cs");
        var header = result.OutputFiles.First(f => f.RelativePath.EndsWith(".h")).Content;
        Assert.Contains("0xF0F0F0F0", header);
        Assert.Contains("1000000", header);
        Assert.DoesNotContain("_000", header);
    }

    [Fact]
    public void Transpile_VoidExpressionBodiedAsync_RunsThenCompletes()
    {
        var result = _transpiler.Transpile("""
            using System.Threading.Tasks;
            [ByVal] public class C
            {
                void Toggle() { }
                public async Task Kick() => Toggle();
            }
            """, "C.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("Toggle();", cpp);
        Assert.DoesNotContain("(intptr_t)(Toggle())", cpp);
    }

    [Fact]
    public void Transpile_NestedStructMethod_IsDefinedOutOfLine()
    {
        var result = _transpiler.Transpile("""
            [ByVal] public class Outer
            {
                public struct Inner { public int Compute(int x) { int y = x + 1; return y; } }
            }
            """, "Outer.cs");
        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        Assert.Contains("Outer::Inner::Compute", cpp);
    }

    [Fact]
    public void Transpile_PartialBaseCtorInOtherHalf_KeepsInitializer()
    {
        // The base clause is on the primary half; the ctor with `: base(...)` is on
        // the other half. The initializer must survive (resolved via the symbol).
        var results = _transpiler.Transpile(new[]
        {
            new SourceFile("Driver.cs", "[ByVal] public class Base { public Base(int ch) { } } [ByVal] public partial class Motor : Base { }"),
            new SourceFile("Motor.Io.cs", "[ByVal] public partial class Motor { public Motor(int ch) : base(ch) { int x = ch; } }"),
        });
        var all = string.Concat(results.SelectMany(r => r.OutputFiles).Select(f => f.Content));
        Assert.Contains(": Base(ch)", all);
    }

    [Fact]
    public void Transpile_StructAndInterfaceInParts_AreDefinedOnceAtThePrimaryPart()
    {
        var results = _transpiler.Transpile(new[]
        {
            new SourceFile("Shape.cs", "using MinuteOS.Attributes; public interface IA { int G(); } public partial struct Pt { public int a; } "
                + "public partial interface IP : IA { int A(); } [ByVal] public class B0 { } [ByVal] public partial class C : B0 { }"),
            new SourceFile("Shape.More.cs", "using MinuteOS.Attributes; public interface IB { int H(); } "
                + "public partial struct Pt { public int b; public int Sum() { int t = a; t += b; return t; } } public partial interface IP : IB { int B() => A() + 1; } "
                // a type nested in a part of another file is written with that file's model, and what follows it with the one before
                + "[ByVal] public partial class C { public struct N { public int v; } public interface IN { int Q(); } public N n; public int After() { return n.v; } }"),
        });
        var files = results.SelectMany(r => r.OutputFiles).ToList();
        var first = files.First(f => f.RelativePath.EndsWith("Shape.h")).Content;
        var second = files.First(f => f.RelativePath.EndsWith("Shape.More.h")).Content;
        Assert.True(first.IndexOf("int a;") is > 0 and var a && a < first.IndexOf("int b;"), first);
        Assert.Contains("int Sum();", first);
        Assert.Contains("class IP : public IA, public IB", first);
        Assert.Contains("virtual int B()", first);
        Assert.Contains("struct N", first);
        Assert.Contains("class IN", first);
        Assert.DoesNotContain("int b;", second);
        Assert.DoesNotContain("virtual int B()", second);
        // the part's definitions see the declaration
        var body = files.First(f => f.RelativePath.EndsWith("Shape.More.cpp")).Content;
        Assert.Contains("Shape.h>", body);
        Assert.Contains("int Pt::Sum()", body);
    }

    [Fact]
    public void Transpile_Dictionary_Throws()
    {
        var ex = Assert.Throws<TranspileException>(() => _transpiler.Transpile("""
            using System.Collections.Generic;
            [ByVal] public class C { public Dictionary<int, int> map; }
            """, "C.cs"));
        Assert.Contains("Dictionary", ex.Message);    }
}
