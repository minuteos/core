using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

// ===== The typed TAC instruction layer (docs/tac-ir.md, M3) =====
// The expression slice of the M3 inversion: the TAC splitter BUILDS these
// instructions - one evaluation step each - and printing them back to C++ is a
// separate, display-level decision. A linear step prints as a debug-mapped
// `auto&&` temp; a branch diamond (&&/||/??/?:) folds back into its source
// operator when that loses nothing (temps are single-use by construction, so
// inlining duplicates no work), else prints as the explicit branch. Analyses
// read the structure, never the printed text. The async lowering dissolves
// every await-free control-flow statement - down to the bare block - into
// sub-state basic blocks under the resume-tagged groups; the worker and sync
// lowerings adopting the same per-body IR are the remaining M3 roadmap.

/// <summary>An operand: a numbered `__tN` temp or an already-rendered leaf
/// atom (Primary: re-embedding under an operator needs no parentheses).</summary>
abstract record TacVal;
sealed record TacTemp(int N) : TacVal;
sealed record TacLeaf(string Text, bool Primary) : TacVal;

/// <summary>One evaluation step defining `__tN`; Source carries the C# node
/// for the #line/column debug mapping.</summary>
abstract record TacInstr(int Dst, ExpressionSyntax Source);
sealed record TacBin(int Dst, string Op, TacVal L, TacVal R, ExpressionSyntax Source) : TacInstr(Dst, Source);
sealed record TacUn(int Dst, string Op, TacVal V, ExpressionSyntax Source) : TacInstr(Dst, Source);
sealed record TacCast(int Dst, string Type, TacVal V, ExpressionSyntax Source) : TacInstr(Dst, Source);
/// <summary>A hoisted invocation - every call a distinct step, the ownership
/// transfer point. Args carries the argument values (Text is the callee), so
/// argument steps stay visible to the fold; a null Args means Text is the
/// whole pre-rendered call (a nested opaque shape).</summary>
sealed record TacCall(int Dst, string Text, IReadOnlyList<TacArg>? Args, ExpressionSyntax Source) : TacInstr(Dst, Source);
/// <summary>An operand taken now, ahead of what is evaluated after it: its value,
/// `auto __tN = v;`, where a step's `auto&&` would bind the storage it was read
/// from - or, when it names a Place, exactly that binding.</summary>
sealed record TacTake(int Dst, TacVal V, bool Place, ExpressionSyntax Source) : TacInstr(Dst, Source);
/// <summary>An argument value; PinType is the [CppType]-pinned parameter cast.</summary>
sealed record TacArg(TacVal V, string? PinType);
/// <summary>A branch diamond: the Pre steps and Cond evaluate unconditionally
/// (Cond is also the result for the binary shapes), each arm's steps run only
/// on its path. The fold swallows single-use Pre steps into the expression -
/// the display half of "re-folds single-use pure temps". Ordered: some steps
/// must run in the order they were built, which one folded expression would
/// not promise.</summary>
sealed record TacCond(int Dst, TacShape Shape, string CppType, IReadOnlyList<TacInstr> Pre, TacVal Cond,
    TacArm WhenTrue, TacArm? WhenFalse, bool Ordered, ExpressionSyntax Source) : TacInstr(Dst, Source);
sealed record TacArm(IReadOnlyList<TacInstr> Steps, TacVal Value);
enum TacShape { And, Or, Coalesce, Conditional }

// ===== State-machine terminators (the framed async lowering) =====
// The typed closes of a state's instruction stream: transitions (jump/
// branch), complete, throw, and the leaf suspend (docs/tac-ir.md M3).
// Operand expressions are deferred parts lines rendered post-coloring by
// the backend; the state CFG is DERIVED from these terminators plus
// per-instruction linkage edges - never hand-recorded at build sites.
// Await-free control-flow statements stay deferred syntax (with their
// embedded returns/throws) until statement-level blocks land.
abstract record DrTerm;
sealed record DrJump(int Target) : DrTerm;
/// <summary>A source-level goto to a label block: the same CFG edge as a jump,
/// but printed as `goto label;` - never folded into a chain.</summary>
sealed record DrGoto(int Target) : DrTerm;
sealed record DrBranch(List<object> Cond, int True, int False) : DrTerm;
sealed record DrComplete(List<object> Value) : DrTerm;
/// <summary>A bare-Task method's `return <task>`: the back end realizes it as
/// a frameless forward (linkage passthrough / direct wait / completed value)
/// at print, failing loud on a native child.</summary>
sealed record DrForward(ExpressionSyntax Expr) : DrTerm;
/// <summary>A [Packed] sync return: the back end spells the pack2/memcpy
/// shape (PackedReturnParts).</summary>
sealed record DrPacked(ExpressionSyntax Expr) : DrTerm;
sealed record DrThrow(TypeSyntax Type, List<object> Value) : DrTerm;
sealed record DrSuspend(int Resume, List<object> Wait) : DrTerm;
/// <summary>The N-way dispatch of a dissolved switch: Value evaluates once;
/// each section is a block entered through its case-label expressions (a null
/// label is `default`; GotoTargets holds the constant keys some goto-case
/// jumps to - see CaseKey). Control reaches After past the labels when
/// nothing matches and no default exists - otherwise only through the
/// sections' breaks.</summary>
sealed record DrDispatch(List<object> Value, IReadOnlyList<(ExpressionSyntax?[] Labels, int Target)> Sections,
    bool HasDefault, int After, IReadOnlySet<string> GotoTargets) : DrTerm;

static class TacIr
{
    public static readonly IReadOnlyDictionary<int, TacInstr> NoDefs = new Dictionary<int, TacInstr>();

    /// <summary>Whether a diamond folds back into its source operator: its own
    /// shape allows it and every arm folds - each step foldable AND consumed
    /// through the value graph. A step whose temp is only referenced from an
    /// opaquely-rendered leaf would be silently dropped by the fold, so such an
    /// arm keeps the explicit branch print (which prints every step in order).</summary>
    public static bool Foldable(TacInstr i)
        => i is not TacCond c
        || (!c.Ordered && ArmFolds(new TacArm(c.Pre, c.Cond))
            && ArmFolds(c.WhenTrue) && (c.WhenFalse == null || ArmFolds(c.WhenFalse)));

    static bool ArmFolds(TacArm a)
    {
        if (!a.Steps.All(Foldable)) return false;
        var steps = a.Steps.ToDictionary(s => s.Dst);
        var used = new HashSet<int>();
        void Visit(TacVal v)
        {
            if (v is TacTemp t && steps.TryGetValue(t.N, out var d) && used.Add(t.N))
                foreach (var r in FreeRefs(d)) Visit(r);
        }
        Visit(a.Value);
        return used.Count == a.Steps.Count;
    }

    // The temp references an instruction's fold makes visible to the enclosing
    // scope (a nested diamond's arms resolve their own steps internally).
    static IEnumerable<TacVal> FreeRefs(TacInstr i)
    {
        switch (i)
        {
            case TacBin b: return new[] { b.L, b.R };
            case TacUn u: return new[] { u.V };
            case TacCast c: return new[] { c.V };
            case TacTake t: return new[] { t.V };
            case TacCall c: return c.Args?.Select(a => a.V) ?? Enumerable.Empty<TacVal>();
            case TacCond c:
            {
                var inner = c.Pre.Concat(c.WhenTrue.Steps).Concat(c.WhenFalse?.Steps ?? Array.Empty<TacInstr>())
                    .Select(s => s.Dst).ToHashSet();
                IEnumerable<TacVal> ArmRefs(TacArm a) => a.Steps.SelectMany(FreeRefs).Append(a.Value);
                return ArmRefs(new TacArm(c.Pre, c.Cond))
                    .Concat(ArmRefs(c.WhenTrue))
                    .Concat(c.WhenFalse != null ? ArmRefs(c.WhenFalse) : Enumerable.Empty<TacVal>())
                    .Where(v => v is not TacTemp t || !inner.Contains(t.N));
            }
            default: return Enumerable.Empty<TacVal>();
        }
    }

    /// <summary>Renders a value; defs maps temps whose defining step folds
    /// inline instead of printing.</summary>
    public static string Val(TacVal v, IReadOnlyDictionary<int, TacInstr> defs, bool operand) => v switch
    {
        TacTemp t => defs.TryGetValue(t.N, out var d) ? Folded(d, defs, operand) : $"__t{t.N}",
        TacLeaf l => !operand || l.Primary ? l.Text : $"({l.Text})",
        _ => throw new InvalidOperationException(),
    };

    /// <summary>An argument cast to its parameter's pinned type - but `({})` is a GNU statement expression.</summary>
    public static string Pinned(string pin, string value) => value == "{}" ? value : $"({pin})({value})";

    /// <summary>The defining expression of a linear step (the rhs of its temp line).</summary>
    public static string Rhs(TacInstr i, IReadOnlyDictionary<int, TacInstr> defs) => i switch
    {
        TacBin b => $"{Val(b.L, defs, true)} {b.Op} {Val(b.R, defs, true)}",
        TacUn u => $"{u.Op}{Val(u.V, defs, true)}",
        TacCast c => $"({c.Type}){Val(c.V, defs, true)}",
        TacTake t => Val(t.V, defs, false),
        TacCall { Args: null } c => c.Text,
        TacCall c => $"{c.Text}({string.Join(", ", c.Args!.Select(a => a.PinType != null
            ? Pinned(a.PinType, Val(a.V, defs, true)) : Val(a.V, defs, true)))})",
        _ => throw new InvalidOperationException(),
    };

    /// <summary>A foldable diamond as its source operator (Pre steps swallowed).</summary>
    public static string Fold(TacCond c, IReadOnlyDictionary<int, TacInstr> defs)
    {
        var pre = new Dictionary<int, TacInstr>(defs);
        foreach (var s in c.Pre) pre[s.Dst] = s;
        string Arm(TacArm a)
        {
            var d = new Dictionary<int, TacInstr>(pre);
            foreach (var s in a.Steps) d[s.Dst] = s;
            return Val(a.Value, d, operand: true);
        }
        var cond = Val(c.Cond, pre, operand: true);
        return c.Shape switch
        {
            TacShape.And => $"{cond} && {Arm(c.WhenTrue)}",
            TacShape.Or => $"{cond} || {Arm(c.WhenTrue)}",
            TacShape.Coalesce => $"{cond} ?: {Arm(c.WhenTrue)}",
            _ => $"{cond} ? {Arm(c.WhenTrue)} : {Arm(c.WhenFalse!)}",
        };
    }

    static string Folded(TacInstr i, IReadOnlyDictionary<int, TacInstr> defs, bool operand) => i switch
    {
        TacCall c => Rhs(c, defs),   // a call is primary - embeds without parens
        TacCond c => Paren(Fold(c, defs), operand),
        _ => Paren(Rhs(i, defs), operand),
    };

    static string Paren(string s, bool operand) => operand ? $"({s})" : s;
}
