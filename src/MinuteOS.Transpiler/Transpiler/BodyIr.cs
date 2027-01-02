using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

// ===== The per-body IR (docs/tac-ir.md, docs/transpiler-architecture.md) =====
// The middle-end substrate: the build walk lowers a body into this - an
// instruction stream over the sub-state CFG - and the analyses (CFG
// derivation, realization, framing, TacLiveness) read it; the C++ back end
// consumes the analyzed result and makes every realization choice at print.
// Instruction operands are DEFERRED: parts lists of typed records, slot
// accesses and expression nodes the back end renders post-analysis, so the
// text of a close is a print-time decision, not a build-time one.

// A state-body instruction: a deferred await-free statement (Stmt) the
// backend renders after analysis, a deferred parts line (Line), or a typed
// terminator (Term - docs/tac-ir.md M3). A deferred statement's refs come
// from a syntax walk (WalkRefs); a parts/terminator instruction's from its
// parts - rendering happens once, at emission, when the slot coloring is
// final. Loop carries the enclosing lowered loop's transition targets for
// break/continue rendered inside the statement. Edges carries transition
// targets embedded in the instruction (break/continue jumps, await linkage)
// - the state CFG derives from Edges plus the terminators (DeriveCfg),
// nowhere else. Src carries the source node of a statement-position
// parts/terminator instruction: its render owes the statement disciplines
// (#line directive, the jump-scope wrap) the deferred path gets from
// GenerateStatement.
readonly record struct Instr(FrameRef[] Refs, StatementSyntax? Stmt = null,
    (int brk, int cont)? Loop = null, object[]? Line = null, DrTerm? Term = null, int[]? Edges = null,
    SyntaxNode? Src = null);

// A deferred-line part: a raw frame-slot access (rendered as its colored slot) or
// an expression rendered by the backend in the given mode. Strings pass verbatim.
readonly record struct SlotPart(string Raw, bool Write);
// A declaration target whose shape depends on the (post-walk) framing decision:
// a framed local renders as its slot access, an unframed one as a typed local.
// PRINT-ONLY (carries a C++ spelling): built by the back end's part expansion,
// never by the walk - the walk records LocalDeclPart.
readonly record struct DeclPart(ISymbol Sym, string Unframed);
// A bare declaration (no initializer): a framed local needs no statement at all
// (the slot lives in the frame), an unframed one declares the typed local.
// PRINT-ONLY, like DeclPart.
readonly record struct BareDeclPart(ISymbol Sym, string Unframed);
readonly record struct ExprPart(SyntaxNode Node, PartMode Mode);

// ===== Typed payload parts (build-legal) =====
// The parts the WALK may record carry structure and semantic facts only - the
// C++ spelling of each (punctuation included) happens in the back end's part
// expansion at print (docs/transpiler-architecture.md "The payload rule"). A
// walk payload never contains a raw string: the only strings inside typed
// parts are source-derived tokens (an operator's text) or semantic names (a
// scheduler result kind). SlotPart (a slot name + role) and ExprPart (a
// deferred syntax render) are the leaves.

/// <summary>A statement line: `&lt;value&gt;;`.</summary>
readonly record struct StmtLine(List<object> Value);
/// <summary>An assignment statement `&lt;target&gt; &lt;op&gt; &lt;value&gt;;` - Op is the
/// source assignment operator token (`=`, `+=`, ...). CloseBrace additionally
/// closes the enclosing await result scope (AwaitCallPart opened it).</summary>
readonly record struct AssignLine(List<object> Target, string Op, List<object> Value, bool CloseBrace = false);
/// <summary>A declaration with initializer: `&lt;decl&gt; = &lt;init&gt;;`.</summary>
readonly record struct DeclInitLine(LocalDeclPart Decl, List<object> Init);
/// <summary>A stackalloc-backed local array: `T name[&lt;size&gt;];` where the C#
/// variable is the decayed pointer; with a `View`, the variable stands beside it: a
/// span of it, or a pointer that may be led elsewhere.</summary>
readonly record struct StackAllocLine(TypeSyntax Element, string Name, ExprPart Size, TypeSyntax? View);
/// <summary>The address of a materialized owned `new`'s backing store: `&amp;name`
/// as a plain local, or `&amp;f.name` when the store is frame-resident (the pointer
/// outlives a suspension) - resolved at print from the framing decision.</summary>
readonly record struct AddrOfPart(string Name);
/// <summary>A materialized owned `new`'s backing store initializer: `T name =
/// &lt;init&gt;;` as a plain local, or `f.name = &lt;init&gt;;` (a store into the frame
/// slot) when frame-resident (docs/memory.md).</summary>
readonly record struct OwnedBackingLine(string Name, TypeSyntax Type, List<object> Init);
// One birth site's raw storage (docs/byref.md): a local byte array, or nothing when it is a frame field.
readonly record struct SiteStorageLine(string Name, TypeSyntax Type);
/// <summary>A Tier-1 owner's placed release at an exit of the owning body
/// (docs/memory.md): `MemPoolGet&lt;T&gt;()->Free(&lt;owner&gt;);`, or
/// `T::__release(&lt;owner&gt;);` when T carries [Owned] fields - the class
/// releases its own members (its fields are its to name; a consumer cannot
/// reach a private one). The owner renders by symbol - its frame slot when the
/// framing decision placed it in the frame, its raw name otherwise - so the
/// same release lands in sync and async bodies. Type is the un-annotated
/// element type: it names the pool, or the class whose release runs.</summary>
readonly record struct OwnedFreeLine(ITypeSymbol Type, ISymbol Sym, string Raw, bool Guarded);
/// <summary>A source operator over decomposed operands, split at print with its frame slots standing in (CppCodeGenerator.Waiting); Folded where a declaration has no room for temps.</summary>
readonly record struct OpVal(ExpressionSyntax Source, List<object> Operands, bool Folded = false);
/// <summary>A store of a decomposed value, of the target's old value where that was read ahead, through what of the target's path was held ahead (CppCodeGenerator.Store).</summary>
readonly record struct StoreVal(AssignmentExpressionSyntax Source, object? Old, object Value, List<(ExpressionSyntax At, object Part)> Reached);
/// <summary>A call over decomposed arguments, and a receiver held ahead of them, printed as an OpVal is.</summary>
readonly record struct CallVal(InvocationExpressionSyntax Call, List<object> Args, object? Receiver = null, bool Folded = false);
/// <summary>The synthesized always-true condition of a condition-less `for`.</summary>
readonly record struct TruePart;
/// <summary>Closes the await result scope AwaitCallPart opened.</summary>
readonly record struct BraceClose;

/// <summary>A local declaration target: Type null means `var`; Declare says
/// whether the spelling must route through Declare() (function-pointer decls
/// need the name inside the `(*)`). Sym null is a declarator Roslyn gave no
/// symbol - always an unframed plain local.</summary>
readonly record struct LocalDeclPart(ISymbol? Sym, TypeSyntax? Type, string Name, bool Declare);
/// <summary>A bare (initializer-less) declaration of the same target.</summary>
readonly record struct BareLocalDeclPart(ISymbol? Sym, TypeSyntax? Type, string Name, bool Declare);
/// <summary>The result-word cast of an async completion value.</summary>
readonly record struct ResultCastPart(List<object> Inner);
/// <summary>An awaited result value: the inline __r word, the resumed __in
/// word, or zero (a void resume / the fall-off complete).</summary>
enum ResVal { Inline, Resume, Zero }
/// <summary>As: the awaited type a stored word is read as (null: the word passes on as it is).</summary>
readonly record struct ResPart(ResVal V, ITypeSymbol? As = null);
/// <summary>The wait an intrinsic suspend parks with: the scheduler result
/// kind (Delay/Sleep), the constexpr Timeout factory that raw-encodes the
/// argument at the await site, and the argument itself (null: no argument).</summary>
readonly record struct WaitPart(string Result, string? Factory, ExpressionSyntax? Arg);
/// <summary>The awaited-call opening line of the framed machinery: declares
/// __r and calls the callee - with our resume/frame linkage when Resume is
/// set (a transpiled or forwarding callee), as a plain call for a direct
/// async_once.</summary>
readonly record struct AwaitCallPart(InvocationExpressionSyntax Inv, int? Resume);
/// <summary>A call of an async function, its linkage ahead of its arguments. Callee and arguments print as one: what is
/// taken of the callee ahead of the arguments may be one of them, as an extension's receiver is.</summary>
readonly record struct LinkedCallPart(InvocationExpressionSyntax Inv, string Linkage);
/// <summary>The opening line of a collected allocation (docs/gc.md): declares
/// __r and calls the awaitable alloc with the type's index - an async_once
/// shape, so the AwaitCheckPart/ResPart machinery applies unchanged.</summary>
readonly record struct GcAllocPart(int Index, INamedTypeSymbol Type);
/// <summary>The consumed result of a collected allocation: the block (inline
/// or resumed) placement-constructed as the type with the creation's
/// arguments - a `T*` the receiving slot stores.</summary>
readonly record struct GcNewPart(ResVal V, BaseObjectCreationExpressionSyntax Creation);
/// <summary>A framed await-machinery check line (exception propagation or the
/// suspend handoff; Resume is meaningful for SuspendRegister only).</summary>
enum AwaitCheck
{
    ExcInline,        // exception in __r -> propagate out of our frame
    ExcResume,        // exception in __in (a resumed completion) -> propagate
    SuspendSelfReg,   // a transpiled child registered the task's resume: pass its wait through
    SuspendRegister,  // register our resume as the leaf, then pass the wait
}
/// <summary>Releases carries the Tier-1 owner frees an exception check performs
/// before propagating - the propagate is a body exit (docs/memory.md).</summary>
readonly record struct AwaitCheckPart(AwaitCheck Check, int Resume, IReadOnlyList<OwnedFreeLine>? Releases = null);
enum PartMode
{
    Operand,      // TAC-lowered in operand position: a call is a step of its own
    Root,         // SplitExpr: TAC-lowered root
    Stmt,         // statement-position expression: the statement-level split set applies
    Plain,        // TranslateExpression as-is
    Constructed,  // a creation's `T(args)` alone, for a placement construct
    Target,       // the left side of a store line: grouped as an assignment's target
    Result,       // an async result value: folded (Plain) for worker/frameless, split (Root) for framed
}


/// <summary>
/// An async body's realization, derived from its built IR's continuation
/// structure (DeriveRealization) - the one source of this answer, for the
/// body's own emission and for the header's frame friendship (MiddleEnd). A
/// method needs no frame (no pool allocation) when no state must survive a
/// suspension - either it never suspends, or its only suspension is a tail
/// suspend (nothing runs after it, so its linkage is the resume).
/// </summary>
enum AsyncShape
{
    /// <summary>Needs a frame: a suspension with a real continuation.</summary>
    Framed,
    /// <summary>No suspension at all - runs synchronously and returns Complete inline.</summary>
    NoSuspend,
    /// <summary>A sole suspend-intrinsic await with an empty continuation - registers its linkage and returns the wait.</summary>
    TailSuspend,
    /// <summary>Not marked async but returns a Task - forwards the returned task (frameless).</summary>
    Forward,
}

/// <summary>A built, analyzed body - the middle end's output for one member,
/// consumed by a back end: the IR, the realization evidence (async bodies),
/// the framing result with the raw slot names, the decomposition temps'
/// declarations, and the body's jump-scope fact (a lowering discipline the
/// printer re-applies).</summary>
sealed record BuiltBody(BodyIr Ir, AsyncShape? Shape, HashSet<ISymbol> FrameLocals,
    Dictionary<ISymbol, string> RawSlots, List<(string Name, ITypeSymbol? Type)> TempDecls, bool JumpScope,
    IReadOnlyList<(bool Framed, string Name, TypeSyntax Type)> OwnedBackings,
    IReadOnlyList<SyntaxNode> OwnedReceipts,
    IReadOnlyDictionary<SyntaxNode, (string Storage, ITypeSymbol Declared)> BirthSites);

/// <summary>One body's IR: the recorded states with their structural
/// annotations (groups, fold shapes, labels), the derived CFG, and the
/// middle-end analyses over them. Built fresh per body by the walk.</summary>
sealed class BodyIr
{
    public readonly List<List<Instr>> States = new();
    /// <summary>Per state: its inline group root (own id for a root/plain state).
    /// Blocks of a group print inline in their root's function.</summary>
    public readonly List<int> Group = new();
    public readonly Dictionary<int, int> JoinOf = new();     // branch-holding state -> structured join (inline if)
    public readonly Dictionary<int, bool> WhileOf = new();   // loop-header block -> rewrite style (call condition)
    public readonly Dictionary<int, (int Header, int Inc, bool HasCond)> ForOf = new();   // init block -> for shape
    public readonly Dictionary<int, (int Footer, int After, bool Rewrite)> DoOf = new();  // body block -> do shape
    public readonly Dictionary<int, string> ForeachOf = new();   // header block -> iteration variable declaration
    public readonly Dictionary<int, (int After, bool Jumps)> BlockOf = new();    // braced body entry -> after block, and whether the body is a jump scope
    public readonly Dictionary<ISymbol, int> LabelBlocks = new(SymbolEqualityComparer.Default);  // label symbol -> its block
    public readonly Dictionary<int, string> LabelOf = new();     // label block -> printed label name
    /// <summary>States with an await-free loop/goto (intra-state backedge): ordered
    /// def/use reasoning is unsound there.</summary>
    public readonly HashSet<int> Backedges = new();
    /// <summary>States entered by a suspension resume (their __in is a result).</summary>
    public readonly HashSet<int> ResumeStates = new();
    /// <summary>Per local/parameter: the states that reference it (the framing input).</summary>
    public readonly Dictionary<ISymbol, HashSet<int>> LocalStates = new(SymbolEqualityComparer.Default);
    /// <summary>Per state: successor edges, derived by DeriveCfg.</summary>
    public List<HashSet<int>> Succ = new();

    // The state CFG, derived from the recorded instruction stream: terminator
    // targets plus per-instruction embedded edges (break/continue jumps, await
    // linkage). Derivation - instead of recording at build sites - attaches
    // every edge to the instruction that carries it, so an edge can never land
    // on the wrong state (decomposition moves branches across states).
    public void DeriveCfg()
    {
        Succ = States.Select(_ => new HashSet<int>()).ToList();
        for (int s = 0; s < States.Count; s++)
            foreach (var i in States[s])
            {
                if (i.Edges != null) Succ[s].UnionWith(i.Edges);
                switch (i.Term)
                {
                    case DrJump j: Succ[s].Add(j.Target); break;
                    case DrGoto g: Succ[s].Add(g.Target); break;
                    case DrBranch b: Succ[s].Add(b.True); Succ[s].Add(b.False); break;
                    case DrDispatch d:
                        foreach (var (_, t) in d.Sections) Succ[s].Add(t);
                        if (!d.HasDefault) Succ[s].Add(d.After);
                        break;
                    case DrSuspend sp: Succ[s].Add(sp.Resume); break;
                }
            }
    }

    // The realization, read off the continuation structure (the back end's
    // decomposition choice - docs/transpiler-architecture.md): no suspension ->
    // completes inline (NoSuspend); a sole intrinsic suspend whose continuation
    // is the implicit fall-off complete -> its linkage is the resume
    // (TailSuspend); a bare-Task body -> its returns already lowered as
    // forwards (Forward); any real continuation -> a heap frame + one state
    // function per resume region.
    public AsyncShape DeriveRealization(bool forwards)
    {
        if (forwards) return AsyncShape.Forward;
        if (ResumeStates.Count == 0) return AsyncShape.NoSuspend;
        // Intrinsic suspends close as DrSuspend terminators; child awaits build
        // call/resume sequences (each registering a resume state), which always
        // need the frame. The continuation is empty exactly when the sole
        // resume state holds the fall-off complete and nothing else (an
        // explicit `return;` carries its source - the statement is real flow,
        // kept framed as before the inversion).
        var suspends = States.SelectMany(s => s).Where(i => i.Term is DrSuspend).ToList();
        if (ResumeStates.Count == 1 && suspends.Count == 1
            && States[((DrSuspend)suspends[0].Term!).Resume] is
                [{ Term: DrComplete { Value: [ResPart { V: ResVal.Zero }] }, Src: null }])
            return AsyncShape.TailSuspend;
        return AsyncShape.Framed;
    }

    // The framing decision: a local referenced in >= 2 state GROUPS cannot
    // live in one state function (blocks of a group print inline in their
    // root's function, so crossing blocks costs nothing); a used parameter is
    // always framed (the body runs in a separate function, so the entry
    // snapshots it).
    public HashSet<ISymbol> ComputeFrameLocals()
    {
        var framed = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var (sym, states) in LocalStates)
            if (states.Select(s => Group[s]).Distinct().Count() >= (sym is IParameterSymbol ? 1 : 2))
                framed.Add(sym);
        return framed;
    }
}

/// <summary>Parts-list construction, shared by the walk (typed payloads) and
/// the back end's spellers.</summary>
static class TacParts
{
    // Builds a parts list, splicing nested lists (the Decompose compositions).
    internal static List<object> P(params object?[] xs)
    {
        var l = new List<object>();
        foreach (var x in xs)
        {
            if (x is List<object> inner) l.AddRange(inner);
            else if (x != null) l.Add(x);
        }
        return l;
    }
    // Appends a deferred line (rendered at emission, post-coloring). Edges
    // carries transition targets embedded in the line (await call linkage).
}
