# The transpiler — architecture

`minute-cs` transpiles the minute-cs C# dialect to bare-metal C++. This is the
map of how a source file becomes a `.h`/`.cpp` pair. The governing contracts
for the pieces live in their own docs — this one is the wiring diagram and the
index into them.

- Flow analysis / the per-body IR: `tac-ir.md`
- The async state-machine lowering: `async-lowering/direct-resume.md`
- The `[Worker]` stackful lowering: `workers.md`
- What renders where (header vs impl, inlining): `emit-policy.md`
- The dialect surface: `dialect.md`

## Ground rules

- **Roslyn is the front end.** The transpiler never parses C# itself. It builds
  a real `CSharpCompilation` with a full semantic model and **fails hard** if
  the input does not compile — a missing reference or unresolved symbol aborts
  transpilation, it never guesses (`TranspilerDriver`).
- **Whole-program.** All input files compile as one unit, so cross-file symbols
  resolve; `[Init]`/`[Handler]` collection and the can-throw closure see the
  entire program.
- **Fail loud.** An unsupported construct throws `TranspileException` with the
  source location. Silently dropping a statement emits code that compiles and
  misbehaves — never done.
- **C++ is the output format, not the language.** The transpiler decides, and
  the C++ compiler is given nothing to choose. The direction is a flat
  subset: a name of its own for every function C++ could confuse with
  another, every temporary and its order written out, no reliance on overload
  resolution, implicit conversion, name lookup or declaration order, and
  nothing captured or allocated behind the program's back. Where emitted code
  still leans on a decision of C++ that is a debt - `shapes.md` holds the
  ones that already stop a compile - and a fix removes the decision: it does
  not look for the spelling that happens to compile.
- **One substrate.** Every method body — however it is lowered — builds the same
  per-body IR (`tac-ir.md`); flow analysis reads that, and emission derives
  from it.

## Top-level pipeline

`TranspilerDriver.Transpile(files)` orchestrates the whole run.

```mermaid
flowchart TD
    src["Source files (.cs)<br/>+ injected dialect surface<br/>(attributes / Async / Ptr)"]
    parse["Roslyn parse<br/>CSharpSyntaxTree"]
    comp["CSharpCompilation + SemanticModel"]
    gate{"Compiles clean?"}
    fail["throw TranspileException<br/>(never guess)"]

    subgraph WP["Whole-program analyses"]
        tmap["CppTypeMapper<br/>(TypeMap)"]
        throwA["ThrowAnalyzer<br/>can-throw closure"]
    end

    subgraph PER["Per file"]
        hdr["CppHeaderGenerator<br/>→ File.h"]
        impl["CppImplementationGenerator<br/>→ File.cpp"]
    end

    units["Whole-program units<br/>[Init] → minuteos_init()<br/>[Handler] → vector table"]
    out["OutputFiles (.h / .cpp)"]

    src --> parse --> comp --> gate
    gate -- no --> fail
    gate -- yes --> WP
    WP --> PER
    PER --> units --> out
```

The injected surface trees (`AttributesSource`, `AsyncSurfaceSource`,
`PtrSurfaceSource`) give the semantic model the dialect's attributes and async
intrinsics without the caller supplying them; those trees are never emitted.
`CppBackend` selects compiler-specific syntax (the `gnu`/`clang` `musttail`
attribute, placement attributes).

## Compiler phases

The pipeline and its layer boundary — everything above the bar is reusable
by a different back end, everything below it is C++. The driver
(`TranspilerDriver`) sequences the phases: the per-body middle end runs
to completion for **every body of the program** before any back-end emission
starts, and `DUMP_IR=1` dumps each analyzed IR at that boundary (`TacDump` —
rendered from the IR and C# source text alone; if the dumper ever needed a
C++ facility, the payload rule would be broken):

```mermaid
flowchart TD
    subgraph FE["Front end"]
        syn["Roslyn syntax + semantics<br/>AsyncClassifier facts<br/>[Worker] marker"]
    end
    subgraph ME["Middle end — target-independent"]
        walk["the ONE walk<br/>awaits are flow breaks<br/>(inline yields for a worker)"]
        ir["BodyIr<br/>typed payloads, no target text"]
        an["analyses<br/>DeriveCfg · ComputeFrameLocals<br/>TacLiveness · continuation structure"]
        walk --> ir --> an
    end
    subgraph BE["C++ back end"]
        real["realization<br/>NoSuspend / TailSuspend / Forward / Framed<br/>(read off the built IR)"]
        layout["frame layout<br/>slot coloring over the interference"]
        print["print<br/>ExpandPart + terminator spelling"]
        real --> layout --> print
    end
    syn --> walk
    an -- "analyzed IR" --> real
```

Everything above the bar completes — for every body — before anything below
it emits at all.

- **Front end** — Roslyn: parse + a fully-resolved semantic model.
  `BoundNames` then rewrites the compiled program once, into the same
  program with what C++ would resolve again written out - operators,
  conversions and overloaded indexers as named functions and calls of them,
  a member of a dependent base through `this` (`dialect.md`) - and
  everything after reads that program.
  `AsyncClassifier` reads the front-end async facts: is a method async at all,
  and what ABI class an awaited callee presents (suspend intrinsic /
  async_once / transpiled).
- **Whole-program middle end** — `ThrowAnalyzer` (the can-throw closure) and the
  `[Init]`/`[Handler]` collection run once over the whole compilation, before
  any file is emitted.
- **Per-body middle end** — every body lowers through the same walk into the
  per-body IR, a real object (`BodyIr`): the instruction stream over the
  sub-state CFG with its structural annotations. The walk lives in its own
  middle-end class, `BodyIrBuilder` — no type mapper, no renderer, no base
  class from the render side — orchestrated program-wide by `MiddleEnd`: a
  memoized, demand-building map over **every body of the program**
  (`BuildAll`, scoped by front-end facts) that completes before any emission;
  the emitters consume the built bodies, wherever their text lands. No walk
  asks for another body's realization: an await of a transpiled callee is the
  same instruction whatever the callee turns out to be, because the callee
  registers the task's resume itself (`async-lowering/README.md`, the current
  contract). The header's frame friendship (`ShapeOf`) reads the finished map. The analyses read only the IR:
  CFG derivation (`BodyIr.DeriveCfg`), the continuation structure and
  realization evidence (`BodyIr.DeriveRealization`), the framing decision
  (`BodyIr.ComputeFrameLocals`), and liveness/interference (`TacLiveness` —
  the live-in of a resume state is exactly what survives that suspension).
  The middle end makes one **shape** decision per body: whether its awaits are
  flow breaks (state cuts) or inline yields — the latter only for a `[Worker]`,
  an authoring choice read off the marker. The memory.md Tier-0 analyses (ownership
  / escape / read-before-write) belong at this seam, reading the same
  substrate.
- **Back end** — C++ realization and print, behind one seam (`CppEmitter`:
  emit policy, the type mapper, both generators, the whole-program units —
  the only backend-aware construction in the driver). The realization — NoSuspend / TailSuspend / Forward / Framed — is derived
  from the built IR's continuation structure, and decides only how things
  render: which terminator text closes a body, whether a frame struct and
  state functions exist at all, and the frame *layout* (slot coloring over the
  middle end's interference — same-typed non-overlapping values share a
  field). There is no syntactic realization oracle, and no caller depends on
  a callee's realization: it has exactly one source, the body's own IR
  (`MiddleEnd.ShapeOf`).

**The payload rule.** The instruction payloads the walk records carry no
raw text at all: typed parts (statement lines, assignments, declarations,
casts, decomposition values, result casts, suspend waits, the await-machinery
lines, forward/packed closes, dispatch labels) hold syntax nodes and semantic
facts, and every C++ spelling — punctuation included — happens in the back
end's part expansion at print (`ExpandPart`, `ValueExpr` for decomposition
values, and the close spellers). Cross-arm
matching (goto-case → section) keys on semantic constants, not rendered text.
The only strings inside typed parts are source-derived tokens (an operator's
text) or semantic names (a scheduler result kind); the leaves are slot names +
roles (`SlotPart`) and deferred expression nodes (`ExprPart`). `DUMP_IR=1`
shows the consequence: a dumped IR quotes no glue, only source.

**One path.** The contract: every body flows walk → `BodyIr` → analyses →
print-from-IR — there is no second body emitter, and header-vs-cpp is a
*placement* decision about where the printed text lands, never a different
code path. Header-inline bodies (`[Inline]`/`[Constexpr]`/class templates,
the peripheral extension members, `[DeferInline]`) print from the same built
IRs through `CppEmitter`'s render seam — a header may even inline a member
merged from another file's partial, routed to that tree's generator — and
`[ExternC]` bodies print from the IR like every sync body. The middle end is
scoped by front-end facts alone (`BodyIrBuilder.BuildAll`); the back end is
no longer consulted before it runs. `unsafe` statements dissolve in the walk
into the plain block they wrap (C# demands the wrapper only because await
cannot share an unsafe context — docs/dialect.md); `try` and `using` are
rejected loud at build (no dialect surface exists for catch/finally or
dispose). The constexpr-constructor init-list hoist is a *placement*
decision at print, like header-vs-cpp: the leading field-assignment run
spells as the C++ member-init list and the body prints from the built IR
with those statements skipped (only the leading run may move — an init-list
entry evaluates before the body). No body, in whole or in part, renders
from syntax anywhere. Two things are print
*vocabulary*, not second paths: expression leaves (the shared TacIr
expression layer) and the deferred-atom render. The `CHECK_REFS` harness (`TranspilerOptions.CheckRefs`) is
deliberately cross-layer: it scratch-renders the IR through the back end and
compares against the refs the walk recorded — validating that the layers
agree is its job.

**Where a header's text stands.** C# has no declaration order and C++ has
one, so the header gives its text the order C++ needs. When it defines more
than one, every class, struct and interface of the header is declared ahead
of the first definition. The definitions follow as written, but each after
the types it needs defined first: a base, what a field holds by value, an
enum or a type nested in another that a member is declared with, and in the
text that cannot move, a type whose member is used, which is used by value,
or a pointer to which is handed on as its base. A pointer needs nothing, nor
does a body that can be placed below, a constant written as its value or a
static that is only declared in its class. Types that need each other stay
as written. What is needed is read off the C#, and no such reading tells all
that a definition rests on, so the order is kept safe by a rule that needs
no reading: a type goes ahead of its place only if it names, in any way,
nothing it passes; a type it names goes ahead first if that rule lets it,
and otherwise nothing moves. What an attribute spells as text names a type
too. Where C++ text stands that nothing here reads, nothing moves: a type
that brings a macro or a C name (`[CppMacro]`, `[Peripheral]`, `[ExternC]`),
or nests one that does, keeps its place and is passed by none, and a type
that names anything native keeps its place. A type that moved therefore
still has everything it names where it was, relative to itself, and a header
that compiled still compiles. C++ reads a class in order too. A nested type
is written ahead of the first member before it that declares with it, one
whose own declaration writes the type, by the same rule: it goes ahead only
if it names nothing it passes, and a nested type it names goes ahead first
if the rule lets it. One
thing it may name and pass: a member named in a function body, since C++
reads a body with every class around it complete. A type named in a body
still counts, for a body may create what the class holds. One written in
parts keeps its place, as does one that names anything whose worth is not
C#'s to say. To the members it passed, a type written ahead stays as
unfinished as it was: they are written as they would have been, so a move
reorders the text of a class and rewrites none of it. A header body stands
in its class when every type it names is complete there. One that names a type its header defines further
down, in its signature or its body, is declared in the class and defined
below every type of the header, in the namespace of its class. Three kinds
of body never move: a `[Constexpr]` one, because a constant may need it
before that; an operator's friend function, whose body names its class's
members unqualified; and a member of a `[Peripheral]` view. Nor can the rest
of what a class declares: a constant's value, a fixed size, an initial
value, a default argument, an enum member. In those, and in a body that
stays in its class, a C# constant that names a later type is written as its
value, typed as the expression is. So is one of a type nested further down
in the class, and one of the class itself that comes later in it, where C++
reads the text in place: a constant's or a static's value, an enum member, a
fixed size. One the native side names keeps its name: its value is not C#'s
to say, nor is that of a constant made of one. One behind `[IfDefined]`
keeps its name too, for it may not be there at all. Where C++ cannot name
such a constant either, it is refused. A fixed size and an enum member are
the value C# counts whatever they name, but for what is the native side's;
only the size takes a gated constant's.

## The per-body IR

This is the heart, and its contract is `tac-ir.md`. A body is walked once into a
typed instruction stream over a sub-state CFG; analyses read that; emission folds
it back to C++.

```mermaid
flowchart TD
    body["Method body"]
    build["Build walk (EmitStatement)<br/>• split expressions into typed TAC steps<br/>• dissolve control flow into sub-state blocks<br/>• close states with typed terminators"]
    body --> build

    build --> framedQ{"Framed?"}

    subgraph ANALYZE["Framed-only analyses"]
        cfg["BodyIr.DeriveCfg<br/>(edges from terminators)"]
        frame["Framing decision<br/>(BodyIr.ComputeFrameLocals:<br/>local crosses ≥2 groups → frame slot)"]
        live["Liveness + interference<br/>(TacLiveness — middle end)"]
        color["Slot coloring / frame layout<br/>(ComputeFrameSlots — back end)"]
        cfg --> frame --> live --> color
    end

    framedQ -- yes --> ANALYZE
    framedQ -- "no (sync / worker / frameless)" --> print
    ANALYZE --> print

    print["Print (PrintChain)<br/>• re-fold groups → structured C++<br/>• TacIr.Fold diamonds → source operators<br/>• terminators → returns / transitions"]
    print --> cpp["C++ text"]
```

Terminators (`TacIr.cs`, the `DrTerm` family) are how a state closes, and they
are where the lowerings differ:

| Terminator | Renders as | Used by |
|---|---|---|
| `DrComplete` | `return <v>;` (sync) · `_ASYNC_RES(v, Complete)` (worker/frameless) · `_drComplete(...)` (framed) | every lowering |
| `DrForward` | the realized forward: linkage passthrough / a wait or intrinsic with the linkage registered / completed value | bare-Task forward closes |
| `DrPacked` | the pack2/memcpy packed-return shape | `[Packed]` sync returns |
| `DrThrow` | `_ASYNC_RES(v, ExceptionType)` · `_drThrow(...)` | worker / frameless / framed |
| `DrJump` / `DrGoto` / `DrBranch` | fold target, `goto`, or a `musttail` state transition | dissolved control flow |
| `DrSuspend` | `f.__dr.suspended = true; _drSuspend(&resume, …)` (framed) · `_drSuspend(__ret, __retf, …)` (tail suspend) | suspension points |
| `DrDispatch` | a real C++ `switch` | dissolved switch |

Only **framed async** builds separate state functions and runs the framing /
liveness / slot-coloring analyses (a value that lives across a suspension needs
a heap-frame slot). Sync, worker, and frameless bodies are a **single group**
printed inline in one function with framing off — the same walk, no frame.

A **deferred atom** — a statement the IR keeps as opaque syntax for the
renderer — is always a leaf (`break`, `continue`, `goto case`, …): every
compound statement either dissolves into the CFG or is rejected loud, so the
IR path never renders a nested statement body from syntax. The syntax-driven
statement machinery (`GenerateBlock`, the compound `GenerateStatement` cases,
`RenderStatements`) is deleted: the base `CppCodeGenerator` is the shared
expression speller plus the leaf-atom render, nothing more.

## Member dispatch (the impl generator)

`CppImplementationGenerator.Generate` walks the type members and routes each to
its emitter. The header generator runs the same walk for declarations; this is
the definition (`.cpp`) side. By emission time the middle-end pass has
already run over every body: the dispatch pairs each member with its stashed,
analyzed IR and picks the emitter.

```mermaid
flowchart TD
    member["Type member"]
    member --> ctor["Constructor → GenerateConstructorImpl"]
    member --> prop["property → GeneratePropertyImpl<br/>(get / set accessors)"]
    member --> method["method → GenerateMethodImpl"]

    method --> isAsync{"async / [Worker] /<br/>bare Task?"}
    isAsync -- no --> sync["sync walk"]
    isAsync -- yes --> worker{"[Worker] marker?"}
    worker -- yes --> wk["worker walk<br/>awaits are inline yields"]
    worker -- no --> walk["the ONE walk<br/>awaits are flow breaks"]

    ctor --> sync
    op --> sync
    prop --> sync

    sync --> ir
    wk --> ir
    walk --> ir["BodyIr + analyses<br/>(the per-body middle end)"]

    ir --> plain["inline print<br/>(a sync / worker body in its<br/>later-written definition)"]
    ir --> realize["DeriveRealization<br/>(from the continuation structure)"]
    realize --> frameless["NoSuspend / TailSuspend / Forward<br/>frameless print"]
    realize --> framed["Framed print<br/>(frame struct + state functions)"]
```

Dispatch picks the **walk mode** (an authoring-level fact: sync, worker, or
flow-break async); every mode lowers into the same `BodyIr`, and everything
downstream of it is back-end print. Nothing is emitted for a member until its
IR is fully built and analyzed.

The **realization** is derived from the built IR (`DeriveRealization`), after
the walk — for the body's own emission and the header's frame friendship:

| Realization | IR evidence | Lowering |
|---|---|---|
| `NoSuspend` | no resume state at all | frameless, completes inline |
| `TailSuspend` | a sole `DrSuspend` whose resume state is the bare fall-off complete | frameless, the suspend registers the call linkage as the resume |
| `Forward` | bare `Task`-returning: every close is a typed forward (fails loud on a native child) | frameless, passes the call linkage through |
| `Framed` | any suspension with a real continuation | frame + state machine |
| `[Worker]` | marked worker (front-end fact, not derived) | stackful, own private stack |

Every one of these builds the per-body IR through the same walk. What differs
between them is only **framing** (does the body need a heap frame across a
suspension) and **how the terminators render** — a body's own realization is a
print-side choice derived from its IR. No caller's walk needs it: a body that
suspends without a frame registers its call linkage as the task's resume, so
an await of a transpiled callee records one instruction for every realization
— and for a virtual call, whose body is not known at all.

## Shared base: `CppCodeGenerator`

Both generators extend `CppCodeGenerator`, which owns the expression translation
every body shares: `Expr` (and `TranslateExpression`, its printed text), and
`SplitExpr` (= `TacIr.Expr` over the split of an expression). So expression-level
TAC splitting is common to all bodies; the per-body **structural** IR
(instruction stream + CFG) is the layer `CppImplementationGenerator` adds on top.

## One rule per construct

A C# expression reaches C++ by three routes, and each does a different
job. The translator (`Expr`) builds it where it stands. The splitter
(`SplitVal`) builds it in steps, taking an operand into a temporary where C#
orders it before something that could change it. The await decomposition
(`BodyIrBuilder.Decompose`) builds it across a suspension, its operands
waiting in frame slots. What a construct *means* is none of their business,
and it used to be all of theirs: each route dispatched on the syntax again
and built the operator, the cast or the call by its own code, so a rule
written for one route (an enum's arithmetic, an extension call) was missing
or different in another. Every defect of that kind was one cell of a
construct-by-route table that nobody had filled in.

So a construct has one rule, in two halves: the operands it evaluates, in
C# order, and the value it builds from theirs. A route takes the operands
from the rule and brings them its own way - `Expr` on each, a `TacOp` step
over split values - and the rule builds. The decomposition brings what
waited in frame slots, and the splitter does the rest: a slot stands in
for the syntax it holds (`Waiting`), so what resumes is ordered and built
as any split statement is.
What C# decided about the construct is read from Roslyn's bound tree
(`IOperation`: the operand types after conversion, the result type, whether
the operator is built in), not rediscovered from the syntax per site.

**Covered:**

- Operators (`OperatorOperands`, `Operator`) - a binary or prefix
  operator, a cast, and a compound assignment taken for the value it
  stores. The rule for an enum's arithmetic (`Operate`) is there once.
- Stores (`Store`) - where the value lands decides what storing it is: an
  assignment into storage, a setter call, a register field's `MODMASK`, a
  slot's hand-over, a birth, nothing at all for a discard. A route gives
  the value, and the target's old value where it read that ahead (a
  compound store over an await, `StoreVal`). A birth and a whole-register
  `with` are built from the source as written; no route brings them a
  value, and the decomposition refuses an await inside them. A setter's
  call has no value, so where the assignment's is used the splitter takes
  the value first and the call is given the temporary (`Set`). A setter is
  named exactly as its getter's read is, less the call - qualified, through
  `base`, or as the static of an extension's holder with the receiver
  first. The one store that skips the rule is an awaited result landing in
  plain storage as it arrives (`x = await F()`), which is the same
  assignment. `??=` over an await is a branch on its target and, in the
  state only an empty target reaches, that store.

  Over an await the store is printed after it, and its target is reached
  ahead of it as C# reaches it: what the path goes through that could
  change while the task waits is held in the frame, a setter's receiver
  included (`Reached`; `tac-ir.md`, residue 6).

- Steps (`Step`) - `++` and `--` are stores of what is there, plus or
  minus one: C++'s own operator on storage, the written-out store on an
  enum, a refusal through a setter or on a register field. The splitter
  and the decomposition have no step of their own; an await inside one is
  refused.

- Calls (`Callee`, `ExtensionReceiver`, `Given`) - what is called is
  named once: a configured function, an extension's holder static with the
  receiver as its first argument, or the callee as its read names it. What
  an argument is passed as is decided once: cast to a pinned parameter
  type, bracketed for a macro. The translator, a hoisted call of the
  splitter (`TacCall`), an awaited call and a worker's all take both from
  there; a call over decomposed arguments is one of the first two, its
  frame slots standing in (`Waiting`). Wherever the arguments split ahead of
  the call, what the receiver must not wait for is taken first
  (`AnchorCallee`): the callee itself never splits.

  What an argument may be - a pointer or an object, as its parameter
  holds - is no route's to check: `Held.Validate` reads it off the syntax
  ahead of every route (`dialect.md`).

- Constructions (`Constructing`) - a constructor is given its C++ tag and
  then each argument as a call's (`Given`), wherever it is reached from:
  a `new` in the translator or with its arguments split, the placement
  construct of a collected allocation in a frame, and a chained
  constructor (`: base(...)`, `: this(...)`) in a header or a source
  file. An await among a creation's arguments stays refused: a
  construction that spans a suspension is not modelled (`memory.md`).

- Arguments as written - an argument stands where its parameter does: a
  name out of its position is refused (`CppOverloads.Validate`) and one in
  it is dropped, and an optional parameter left out is the default
  argument C++ declares. What C# would make an array for has no storage:
  a list of values (`[1, 2]`, `new[] { 1, 2 }`) and the elements a `params`
  parameter is given one by one are one thing in the bound tree, an array
  or a collection made there, and `Lists.Validate` refuses it, ahead of
  every route - unless C++ says what the braces mean: a static array's
  initializer, or an array a native declaration takes
  (`ObjectModel.NativeMember`), which reads the braces, or the elements,
  as its own. An empty list is the empty value of what takes it, as
  `default` is (`Empty`). Braces the decomposition would hold in a frame
  slot ahead of an await are refused: the slot is not the native
  parameter.

- Conversions C# makes by itself - a value that is printed with the type
  C# gave it converts in C++ as it does in C#, so nothing is written for
  it. Where the printed operands would lead C++ elsewhere, the rule says
  the type (`Widened`, from the bound tree, on every route): an `int`
  beside a `uint` is computed, compared and chosen as `long`, where C++
  would make both unsigned; both arms of a conditional go to the type its
  target names; a decimal literal past `int` is a `uint`; a length C++
  counts in `size_t` is the `int` C# counts in. A table - an array field
  with its elements, a C array - is the span of its elements where an
  array or a span takes it as a value (`Table`), its length its
  initializer's; the native side takes the array itself (`Lists.Native`).
  Integers wrap as C#'s do: a shift's count is masked to the width of
  what it shifts (`Count`), and the build passes `-fwrapv`.
  A table compared with `null` is refused, as any array is.

- Choices (`?:`, `??`, `&&`, `||`) - an arm runs only where it is chosen.
  The translator prints C++'s own operator (GNU `?:` for `??`), the
  splitter folds a diamond back to it unless its steps need their order
  (`TacCond`), and over an await the decomposition makes the choice a
  branch between states. `??` and `??=` test a pointer on every route
  (`Held.Validate`, `Store`); `??=` over an await is that branch and the
  store its empty target leads to.

Where the routes still differ on a construct, `shapes.md` holds the
difference that stops a compile.

## The C++ expression form

An expression is built as a tree (`CppExpr.cs`) and printed once. A node says
what it is - a binary, a unary, a cast, a choice, a call, a member, a
subscript, a placement `new`, an assignment - and the printer
decides the parentheses between nodes, from C++ precedence. So a builder
never needs to know where its value will stand, and a node embedded under an
operator cannot lose its grouping: the class of bug where one renderer
returned bare `l op r` text and another dropped the parentheses around it.

Beyond what the grammar needs, the printer wraps what a reader or a
compiler's `-Wall` questions: another operator inside a shift or a bitwise
one, `&&` inside `||`, a comparison inside a comparison, `!a` on the left
of `&` or `|`; a bitwise condition of a choice, anything looser than `||`
in its middle, and an assignment in its last arm (`a ? a : (a = b)`); and a
sign over the same sign, which would otherwise print as a step (`- -x`).
The parentheses the source wrote are not kept: they said how the C# groups,
which the tree already holds.

A `default`, or a `new()` with no arguments, is `{}` where C++ initializes
from it, because there the target gives the type and nothing has to guess
it: the initializer of a declaration with a written type, of a parameter or
a property; the value of a simple assignment; a `return` whose member
declares its type; an argument; the operand of a cast; an element of an
initializer. Anywhere else nothing says the type and `({})` is a GNU
statement expression, so it is written with its type, `(T){}`, a compound
literal: an operand, a `var`, a condition, a `case`, an enum member, a
lambda's return, and a `return` in an async method, which goes under the
cast to the result word. `T` is the C# type of the expression; for a reference type Roslyn's
annotation of a `default` is flow state, so the declared target decides
between null and an empty object, as it does for `this` and `new`. An
argument is no such place where nothing C++ initializes stands behind it:
one the splitter takes into a temp, which is `auto`, and what
`Task.FromResult` is given, which goes under the cast to the result word.

Who builds nodes today:

- `CppCodeGenerator.Expr`: binary and unary operators, `++`/`--`, casts,
  choices, `??`, `default` and `default(T)`; the access paths - member
  access, element access, the read of an inline member - so what a member
  is reached through is grouped by the printer: `(&e)->Start()`,
  `(*p)[0]`, a register field's masked extract under the operator around it;
  calls - a callee over its arguments, a getter, and the casts the
  `Unsafe`/`Ptr` intrinsics stand for (`((Entry*)mem)->next`); and
  creations - `T(args)`, a placement `new` into a pool block, a birth site
  or `Ptr.Construct`'s memory, a `_temporary`, and `{}` or `(T){}` for a `new()` with
  no arguments; and stores - an assignment, a setter call, `??=` as a
  choice, and a register view's composition, merge and `MODMASK` writes,
  positioned and masked as `(v << F_Pos) & F_Msk` (a `_Pos`/`_Msk` define
  is an atom: CMSIS parenthesizes them);
- the TAC printer (`TacIr.Expr`): a step's defining expression, a folded
  diamond, a hoisted call and its pinned arguments. A leaf is the node the
  translator built, so its precedence is known, not guessed;
- the async back end (`ValueExpr`): the values the await decomposition
  records (`OpVal`, `CallVal` in `BodyIr.cs`) say which operands wait in
  frame slots. The walk keeps them free of C++ spelling (the payload
  rule); at print the splitter takes the expression with those slots
  standing in (`Waiting`), so a decomposed expression is ordered, built
  and grouped as a split one is.

An operator with no translation never reaches a node: `>>>`, `>>>=` and
`^1` have no C++ spelling, `is` and `as` need the RTTI minuteOS lacks. The
translator and the await walk refuse them by one check (`RequireOperator`).
`a ?? b` is a node only where the translator builds it (GNU `?:`); over an
await it is branch states, like `||`. It tests a pointer on every route: a
nullable value is refused wherever it stands (`ObjectModel.Validate`).

**Still text** (a debt: each is an escape the form exists to close). What a
translator renders whole enters the tree as `CppText`: text labelled with
the level its outermost operator binds at.

- A lambda, a literal, an initializer list, `(*this)`, `sizeof(T)`, a
  generic name and the `await(...)` macro are rendered whole by
  string-returning translators. None of them embeds an operand under an
  operator of its own, so the label is all the tree needs from them.
- Inside the access paths: a name is text (an identifier, `this->x`,
  `Base::x`, a `[CppName]`), a scope's `A::b` is text, and so is a getter
  named alone or reached through `this` or `base` (`P()`, `this->P()`).
- The lines an expression lands in are templates, and each owes its slot
  the grouping a node would give it: the result-word cast `(intptr_t)(...)`
  and a condition's `if (...)` bring a pair of their own, a store line
  prints its target as an assignment's (`PartMode.Target`), a condition
  that is one assignment keeps a pair to say it is meant
  (`while ((d = c))`), and an argument of a native callee, which may be a
  macro, is wrapped when it holds a comma no bracket does
  (`ASSERT((Pick<int, unsigned>(n, 1u) == 0))`).

## Key files

| File | Role |
|---|---|
| `TranspilerDriver.cs` | the driver: sequences front end (Roslyn compile, fail-hard gate), whole-program + per-body middle end, then the back end — no target logic of its own |
| `BoundNames.cs` | front end: the C#-to-C# rewrite that names operators, conversions and overloaded indexers and qualifies members of a dependent base |
| `CppNames.cs`, `CppConstructors.cs` | the C++ name of a method, and the tag of a constructor C++ has a rival for |
| `AsyncClassifier.cs` | front-end async facts: is-async, awaited-callee ABI class (intrinsic / async_once) |
| `MiddleEnd.cs` | the program-wide middle end: memoized building over every body; a body's realization (`ShapeOf`) from its built IR |
| `ThrowAnalyzer.cs` | whole-program can-throw closure (elides await-site exception checks) |
| `CppCodeGenerator.cs` | shared base: expression translation + `SplitExpr`, deferred-atom statement emission |
| `CppImplementationGenerator.cs` | the `.cpp` side: member dispatch, realization + print, consuming the built bodies |
| `BodyIrBuilder.cs` | the per-body middle end: the syntax→IR walk — target-free, no render machinery |
| `CppEmitter.cs` | the back end's front door: emit policy, generators, whole-program units — the driver's single backend seam |
| `BodyIr.cs` | the per-body IR object (states, groups, fold shapes, CFG) and its analyses: DeriveCfg, DeriveRealization, ComputeFrameLocals |
| `CppHeaderGenerator.cs` | the `.h` side: declarations, inline bodies, includes |
| `CppExpr.cs` | the C++ expression form and its printer: the one place parentheses are decided |
| `TacIr.cs` | the typed TAC instructions and `DrTerm` terminators, and their fold into `CppExpr` |
| `TacLiveness.cs` | middle-end liveness + interference over the state CFG (the live-in of a resume state is the continuation's live-across set); slot coloring stays in the back end |
| `TacDump.cs` | `DUMP_IR=1`: dumps each analyzed body IR at the middle-end boundary, from the IR and source text alone — deliberately unable to spell C++ |
| `CppTypeMapper.cs` / `TypeMap.cs` | C# type → C++ type mapping |
| `MemberMarkers.cs` | reads the dialect attributes (`[Worker]`, `[Packed]`, `[Operator]`, placement, …) |
| `InlineMembers.cs` | which `readonly` fields are inline members (`byref.md`): their births and created type |
| `WholeProgramUnits.cs` | static inline members' `__cctor` calls and `[Init]` → `minuteos_init()`, `[Handler]` → the flash vector table |
| `ReferenceGen/*` | generates C# reference assemblies from native C++ headers (the reverse direction) |

## Invariants

- Splitting never changes evaluation order or evaluates anything the source
  would not (`tac-ir.md`).
- Folded is always correct; splitting is analysis precision.
- `-Os` output is byte-comparable before/after a splitting change — the boot
  gate and `size-compare` enforce it. Source reshaping (the `for` rewrite, arm
  braces, temp splits) is size-neutral because the optimizer folds it back.
