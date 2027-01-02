# The TAC IR — one substrate for flow analysis

Status: PROGRAM STARTED — milestones 1 (splitter coverage) and 2 (lowering:
loop-condition rewrite, short-circuit/`?:`/`??` expansion; analysis:
per-instruction defs/uses interference) shipped; milestone 3's expression
layer and typed state terminators shipped (the splitter and the async
lowering build typed instructions, the state CFG derives from them, and
printing — with folding — is a display decision); every await-free
control-flow statement — down to the bare block — now dissolves into
sub-state blocks the analyses read as real control flow, and every lowering
— framed async, frameless async, stackful worker, and every synchronous body
(methods, constructors, accessors) — builds that same per-body IR
(framing off for all but framed async). The M3 inversion is structurally
complete; what remains is the analyses that consume it (memory.md Tier 0).
Companion to `memory.md` (whose
ownership/escape/read-before-write analyses are the main customer) and
`emit-policy.md`.

## Purpose

TAC emission exists **primarily to make flow analysis predictable** — the
debugger line:column mapping is a welcome side effect, not the reason. The
whole-program analyses this tree is building (framing/liveness, slot
coloring, can-throw today; ownership, escape, read-before-write next) want
one uniform substrate where every def and use is explicit and every
evaluation step is one instruction. Upstream already took this turn ("TAC
emission is the emission"); this document pins the end state so coverage
gaps are debts, not design.

Debt: a step's column is its column in the program as `BoundNames` left it
(`dialect.md`), so past a named operator or conversion on its line the
debugger's column is off, and a refusal there quotes the call that stands
for the operator. The line is not.

## Current state (after milestone 1)

The per-body IR is the recorded instruction stream (`BodyIr`, built by the
target-free `BodyIrBuilder`): per state, a
list of `Instr` (deferred syntax or parts) each carrying its ordered refs
(name, read/write, conditional flag), over the structural state CFG
(successor edges + backedge marks). The analyses run on that, and
`DUMP_IR=1` dumps every analyzed body IR at the middle-end boundary -
rendered from the IR and C# source text alone (`TacDump`), never through
the C++ spellers. The TAC
splitter feeds it one primitive per instruction in these positions:

- simple-`=` assignment RHS, local declaration initializers, `return`
  expressions, by-value call arguments;
- **compound-assignment RHS** (M1);
- **`if` conditions** — sync top-level statements and every async/worker
  condition (in the async lowering a loop condition lives in its own state,
  so in-state TAC re-evaluates per iteration and is sound for `while`/`for`
  too) (M1);
- **calls are instructions** (M1): an operand-position invocation hoists
  into its own temp, so `a = f(g(x))` emits `__t0 = g(x); a = f(__t0);` —
  every call is a distinct instruction, which is the property ownership
  analysis needs (each call is a potential transfer point).

Node coverage inside those positions: pure order-neutral binaries,
pure prefix unary, casts, (M1) invocations, and the arguments of an object
creation. Constants never split.

A creation stays where it stands - a temporary dies with its statement,
unless it is built ahead of a later operand ("Evaluation order"), and an
owner is born into its target - but the by-value arguments of one the
splitter reaches split like a call's. A creation in an arm of a choice keeps
its arguments folded, since the fold cannot see a temp a leaf's text embeds.

## Evaluation order

C# evaluates operands left to right. C++ leaves the order of a call's
arguments and of an arithmetic or comparison operator's operands open, and
evaluates an assignment's value before its target. A statement the splitter
lowers keeps the C# order: where two operands could tell the difference, the
earlier one is evaluated into a temp, as a statement of its own.

**What an operand does** (`CppCodeGenerator.EvaluationOf`). Each operand is
summarized by the most it can do to the operands around it, or learn from
them: nothing; *read* storage that code can change (a field, an element, a
`ref`, a local that a `ref` or an address names a second time, a struct local whose members are reached in place - not by an
extension that copies it); *run* code
that may change it. It also lists the locals no other code reaches that it
reads and that it assigns. Two operands conflict when one runs code and the
other reads or runs, or when one assigns a local the other reads or
assigns. Two reads never conflict, and code cannot reach a private local.

The locals are found by a walk of the operand's syntax. Roslyn's region
analysis (`AnalyzeDataFlow`) would list them, but it refuses a region that
is a call's receiver, an assignment's target or a `ref` operand - the very
operands asked about here.

**Quiet callees** (`MiddleEnd.Quiet`). A call *runs code* unless its callee
is quiet: its body assigns only its own locals and value parameters and
calls only quiet methods (an auto-property's getter is quiet). A quiet call
only reads. The summary is inferred over the call graph like the escape
summary, cycles broken the same way. A native, virtual, interface or async
target is never quiet, and neither is a constructor: there is no annotation
to say otherwise yet. Nor is a callee that may empty a slot (`handoff.md`,
C). Owed: the scan sees no call in a `new T()` or through a function
pointer, so where no slot is declared a callee that changes storage only
through one reads as quiet. The exception is a native *getter* - an `extern`
property or indexer - which only reads: that is its contract
(`dialect.md`), and without it `a.Length != b.Length` over a native span
would be two calls that run code.

**Taking an operand** (`TacTake`). An operand in conflict with what follows
it is taken by value, `auto __tN = v;` - a step's `auto&&` would bind the
storage it read, and see what the later code writes. An object held by
value is the exception: it is passed on as itself, so taking it binds it,
`auto&& __tN = o->kept;`, and copies nothing. What is taken:

- a *read* ahead of code that runs: `Use(n, Next())` passes the `n` it read
  first, `n + Next()` adds it;
- *code* ahead of anything that could observe it: a getter, a native call
  (a transpiled call is a step already; its result is taken only when it
  is a `ref`);
- a *construction*: built ahead of what follows, a temporary is a local of
  the statement's block and is passed by its address
  (`auto __t0 = Counter(); ... Count(&__t0, __t1)`); a pool block or a
  by-value object is taken like any value;
- the *old value* of a compound assignment's target, read before the value
  is evaluated (`n += Next()` is `auto __t0 = n; ... n = __t0 + __t1;`). A
  target that would not read the same twice is reached once and held:
  `cells[x++] += Next()` is `auto&& __t1 = __t0[x++]; auto __t2 = __t1;
  ... __t1 = __t2 + __t3;`.

**Reaching a place** (`Anchor`). A member access, an indexed element and a
call's receiver name a place through other operands - the receiver, the
indexed object, the indices - and those are evaluated first, into temps the
path then reads: `Find(Next()).v`, `p.next.Set(Next())`, and the target of
an assignment, which C++ would reach after the value
(`Find(Next()).v = Next()`). An object held by value is a place itself and
is never copied; only what its own path goes through is taken. The one
struct that is copied is the receiver of an extension whose `this` takes it
by value: it is an argument, taken where it stands. A place a
call or an indexer hands out is bound, not copied
(`auto&& __t2 = __t0->At(__t1); __t2.v = Next();`). So is one wanted for
itself - a `ref` argument, an assignment's target - that the program's
code hands out: a call, a property or an indexer that returns by
reference, a `ref` choice. It is reached by running that, ahead of the
operands after it (`auto&& __t0 = Cell(i); __t0 = Next();`), and an arm of
the choice runs only when chosen, so nothing of it is taken ahead.

**Choices.** The arms of `&&`, `||`, `??` and `?:` are lowered the same
way, and a diamond whose source expression relies on an order C++ leaves
open (`TacCond.Ordered`) prints as branches: folded back into that
expression, its steps would be siblings again. Over an await a choice is
states: the left side, or the condition, branches to the state that runs
the arm. `x ??= v` branches on its target the same way and stores in the
state only an empty target reaches - unconditionally, as C# does, whatever
the target holds once the await is over.

**Where nothing can take an operand.** What the splitter does not lower
prints as one C++ expression, and each node of it is checked as it prints
(`RequireOrder`): a call's or a creation's arguments among themselves, an
arithmetic or comparison operator's operands, an assignment's target
against its value. A node that relies on an order C++ leaves open fails
loud; nothing prints in an unpromised order. That covers:

- the arguments of a native callee, which may be a macro, and an extension
  call's receiver, which prints as its first argument;
- the arguments of an intrinsic (`KernelTask.Run`, `Ptr`, `Va`, `Unsafe`),
  which prints them itself;
- a creation in an arm, whose arguments stay folded, and a temporary there
  that would have to be built ahead - a local of the arm's block dies
  before the statement that borrowed it ends;
- a place chosen by a `ref` conditional ahead of operands evaluated after
  it: a temp would hold the value, not the place (one a call names is
  bound by reference, ahead);
- a `for` incrementor and a `switch` expression;
- a declaration in a jump scope (residue 4);
- a lambda body, a field initializer, a constructor initializer;
- an arrow-bodied property or indexer;
- a `[Packed]` return, and the `return` of a worker or a frameless async
  body.

A one-line method body is not on the list. The header prints
`{ return e; }` only when `e` needs no order; when it does, the header
prints the built body, statements and temps, in its place - a void body's
expression as the statement it is.

## The folded residue (deliberate, with analysis contracts)

1. ~~**Short-circuit `&&`/`||`/`??` and `?:`**~~ — SHIPPED (M2, print
   re-folded at M3): in split positions they build branch diamonds — the
   conditionally-evaluated side is a captured arm, distinct instructions to
   analysis. Since M3's expression layer the *print* folds the diamond back
   into its source operator (swallowing its single-use condition-side
   steps); the explicit-branch print remains for a diamond the fold cannot
   express — an arm step consumed outside the value graph (a temp embedded
   in an opaquely-rendered leaf). A `??` folds to GNU `l ?: r`, which reads
   its left side once, so a call there folds too. In non-split contexts (lambda bodies, register RMWs) no
   structure is built at all, and the owner-flow contract applies:
   **owner-typed values must not flow through folded conditional
   expressions — the ownership analysis errors**, it never guesses.
2. ~~**Sync `while`/`for`/`do` conditions**~~ — SHIPPED (M2; `do` at M3): a
   condition containing a call rewrites to
   `for (;;) { <c as TAC>; if (!(t)) break; }` (for-loops keep the
   incrementor in the header so `continue` stays correct, and brace-wrap
   the hoisted init to preserve scope). A `do`/`while` condition TACs at
   the loop tail instead: `continue` rewrites to a jump onto its
   synthesized label — what the block lowering prints — and the body keeps
   its own brace scope so the jump crosses no initialization (neither
   language lets the condition see body locals, so the tighter scope
   changes nothing). Trivial call-free conditions stay folded as a
   printing choice.
3. ~~**`else if` conditions (sync)**~~ — dissolved in M1:
   `GenerateEmbeddedStatement` braces split statements, so an else-if's
   temps evaluate inside the else branch.
4. ~~**goto/label bodies and switch sections**~~ — SHIPPED (M3, printer
   wrap): the blanket suppression dissolved. A statement in a jump scope
   whose lowering emits temps is brace-wrapped — `{ <temps> <statement> }` —
   so a case label or goto passes over a complete block instead of crossing
   an `auto&&` initialization (the loop-condition rewrites already confine
   their temps inside the `for (;;)` block they open). The honest remainder:
   a *local declaration* in a goto-carrying body keeps its initializer
   folded — braces would hide the declaration from the statements that
   follow, as its locals stay visible past the label. This is a permanent
   C++ printing constraint, not a coverage debt: a jump may not cross an
   initialized declaration, so the declaration cannot split in place and
   cannot be braced. (A declaration inside a *nested* block is not in the
   jump scope — the block's braces already stop the jump — so it splits
   normally; a switch section that declares locals no other section names, and
   has no `goto` or label of its own, is such a block.)
5. **By-ref locals never cross a suspension** — a frame slot is plain
   storage, not a re-seatable C++ reference, so framing a `ref` local would
   silently demote it to a value copy (writes through it after the resume
   mutate the copy, not the referent). Roslyn accepts the shape since C# 13
   ref-in-async, so the lowering rejects it itself at the framing decision;
   a `ref` local confined to one state segment keeps full reference
   semantics (it prints as a plain `T&` local of that state function, the
   same emission as a sync body).

6. **Evaluation order across an await** - the async decomposition spills
   the operands ahead of an await (not a string C# knows whole or a
   `nameof`, which is written as its value where it is used), an awaited
   call's arguments are taken
   in order ahead of the call like any other's, and a compound store
   whose target other code could change meanwhile spills the old value
   first (`total += await F()` on a field) - refused when the target
   would not read the same twice, since it prints for the read and again
   for the store. The *target* of an awaited store is reached ahead of
   the await, as C# reaches it: what its path goes through that could
   change meanwhile - a pointer that is not the task's own or that the
   value rewrites (a store, a step, a `ref` or `out` argument), an index
   that is not a constant or a local the value leaves alone - is held in the
   frame, and the store goes through that (`Reached`):
   `head.next = await F()` stores into the object `head` named before the
   await. A pointer or a view that leads into a by-value local of the body
   is not held so but refused: a frame slot is no alias the frame's
   liveness follows (`async-lowering/README.md`, slot coloring). An array that is a field is read when the value lands, which
   costs no slot and differs from C# only where the field is reassigned
   meanwhile. The rest of the expression an await stands in keeps its
   order: a call over an awaited value is made before the await that
   follows it and waits in the frame, and what resumes is split by the
   one splitter, the frame slots standing in for what they hold
   (`Waiting`) - `k = await F() + x.a + Bump()` reads `x.a` before `Bump`,
   and `F(1) + F(await G()) + F(2)` makes its calls as written. A call's
   receiver is reached ahead of the awaits among its arguments where
   another task could change it meanwhile: a pointer is held in the
   frame, what an extension copies is copied, and a place reached
   through one is refused. So is a `ref` or `out` argument ahead of an
   await among the arguments that follow it, unless the place is the
   task's own: only a value can wait in the frame. A native callee's arguments stay unsplit there as
   anywhere, so two that run code are refused. In a jump scope the
   declaration stays one expression (residue 4), and an order it cannot
   keep is refused.

   And the summary is coarse where it could know more: every constructor
   and every native method counts as running code, so a native call beside
   a field read as arguments of a native is refused until one is named in
   a local.

7. **Brace lists in operand position** - a parenthesized brace list is a
   GNU statement expression. Value-initialization is its own node
   (`CppBraces`, `{}`): it takes no parentheses and no `[CppType]` pin
   cast. A list of values - a collection expression, an array creation
   with its elements - is braces only where C++ says what they mean: the
   initializer of a static array, and what a native declaration takes.
   Anywhere else it is refused ahead of every route (`Lists.Validate`):
   bare, it would compile and mean something else - a span reads
   `{ 0, 2 }` as pointer and length - and there is no array to hold the
   elements. Ahead of an await it is refused for a native parameter too:
   the frame slot that would hold it is no longer that parameter.

8. **Register views** (`[RegisterFields]`) - the field values of
   `new R { A = a(), B = b() }` are the operands of one `|`, a `with`
   prints the register it reads beside them, and `reg.F = v()` prints its
   value inside the `MODMASK` that reads `reg`. None is ordered or
   checked: the debt. A check needs `EvaluationOf` to know a view's
   fields, conversions and locals for the masks they are, or it refuses
   what is sound.

## Roadmap

- **M1 (shipped)**: coverage above; every call an instruction; conditions
  split where sound; analyses unchanged but seeing finer refs.
- **M2 (shipped)**: loop-condition rewrite ✓, short-circuit/`?:`/`??`
  expansion ✓, per-instruction defs/uses replaced the interval heuristic in
  slot-coloring interference ✓ — a mid-state kill now splits a live range
  (values on either side of it can share a slot), and every framed
  parameter is a def at entry (the seeding stores), which also fixed a
  latent clobber: a parameter dead at entry could previously share the slot
  of an entry-live one and the seeding order overwrote it.
- **M3 (the inversion)** — expression layer SHIPPED: the splitter builds
  typed instructions (`TacIr.cs`: bin/un/cast steps, structured `call`
  steps carrying argument values, branch diamonds for `&&`/`||`/`??`/`?:`)
  and the printer renders them — linear steps as the debug-mapped temps,
  diamonds folded back into their source operator (single-use pure temps
  re-folded as a display decision; fold refused where it would drop or
  re-evaluate work, see residue item 1). This recovered M2's +4 B branch
  layout cost. State terminators SHIPPED: the framed lowering's closes are
  typed instructions (`DrJump`/`DrBranch`/`DrComplete`/`DrSuspend`, printed
  by `RenderTerm`), states entered by a suspension resume carry the resume
  tag, and the state CFG is DERIVED from the instruction stream (terminator
  targets + per-instruction linkage/jump edges) — build sites can no longer
  record an edge onto the wrong state. The goto/switch `auto&&`-jump
  constraint MOVED into the printer where it belongs (residue item 4: a
  splitting statement brace-wraps its temps; declarations in those scopes
  keep the fold until statement-level blocks land). Straight-line statement
  instructions SHIPPED: an await-free expression statement at state scope
  is a parts instruction the printer renders at statement level, a
  statement-position `return` closes its state as `DrComplete` and a
  `throw` as the typed `DrThrow` terminator (its value keeps the folded
  render, matching the in-control-flow throw — throw values are not in the
  split set). Statement-position local declarations are parts instructions
  (the for-init shape), and their initializers now actually split in async
  bodies — the deferral had kept them folded while sync bodies split them
  since M1, an unrecorded divergence — except in a jump scope, where the
  declaration stays one foldable statement (residue item 4 unchanged); the
  declaration instruction also restored the `using`-declaration rejection
  the async deferral was skipping. The statement disciplines ride the
  instruction (`Src`): the
  `#line` mapping and the jump-scope temp wrap apply to every parts/
  terminator render — which also closed a hole where a temp-flushing parts
  line or terminator in a jump scope emitted unwrapped — and `CHECK_REFS`
  now validates terminator operands like any parts line. Sub-state blocks
  SHIPPED for the await-free `if`: it lowers exactly like the awaiting one
  (branch, arms, join) into blocks — CFG states carrying a group tag — so
  the analyses see real control flow (an arm write kills on its path,
  liveness runs the ordinary fixpoint) instead of an atomic instruction
  with conditional refs; the framing decision counts distinct groups, so a
  local crossing blocks of one group stays a plain C++ local. The printer
  re-folds each group into structured C++ inside its root's state function
  (the join is recorded at build, not pattern-matched) — blocks cost no
  transitions and the emitted text matches the old deferred render.
  Arm-position blocks dissolve (the fold braces them, preserving C# scope);
  a BARE block statement dissolves into its own braced sub-state block
  (SHIPPED, the last block-scope construct — see the end of this section).
  In a jump-scope body the `if` also stays deferred: an opaque goto/label could
  re-enter mid-construct, which the block CFG cannot see. The await-free
  `while` dissolves the same way (header/body/after blocks): its backedge
  is a real CFG cycle, so the all-pairs backedge rule no longer applies to
  a dissolved loop — the rule tightened exactly as M2 anticipated — and
  only a loop still deferred inside a block flags that block. Plain
  break/continue in a dissolved body render as plain C++ bound to the
  printed loop, and their control transfer rides the CFG as edges on the
  deferred statement containing them (over-approximate for an internal
  break — conservative, never unsound). The printer keeps the deferred
  render's M2 condition shapes: call-free folds as `while (c)`, a call
  condition prints the for(;;)-rewrite with its TAC inside the loop.
  `for` and `do` dissolve the same way: a for's init is its own block and
  the print braces the whole construct (sibling loops may declare the same
  counter), the incrementors ride the inc block — the backedge path the
  analyses see — and render into the for(;;) header where plain `continue`
  runs them; the dissolved for always prints that rewrite shape
  (reconstructing the folded for-header from blocks is display sugar the
  printer does not attempt). A dissolved do keeps C++'s native do-while
  when its condition stays folded, else the M3 tail rewrite — body braced,
  continues become the synthesized-label goto, and a loop print pushes its
  own continue binding so a nested loop inside a rewrite-do never inherits
  the outer label. `foreach` dissolves with an opaque iteration: the
  header block carries the source expression as its branch operand — the
  CFG re-reads it per iteration, over-approximating the range-for's single
  evaluation (conservative) — and the print is the native range-for with
  the body chain braced. Plain gotos and labels at block scope are typed:
  a label is a block entry (its unique fallthrough jump prints the label
  at its source position; a label whose fallthrough is dead prints after
  the main chain, reached only by gotos) and a goto is a `DrGoto` jump —
  the CFG carries the real flow, so the state-scope backedge conservatism
  drops to gotos still rendered inside deferred statements (which carry
  their target edge). C# label scoping guarantees a goto never enters a
  construct's interior, so the structured folds stay single-entry. A
  goto/label pair crossing a suspension point — two C++ functions — now
  fails loud at the source; the deferred render used to emit that goto
  into a function with no such label. The structured dissolutions apply in
  goto-carrying bodies too — label scoping makes them single-entry — with
  the if-fold wrapping its flushed condition temps like any splitting
  statement, and a label's fallthrough jump emitted even after a close
  (the dead edge is conservative) so an arm-scoped label prints at its
  source position, inside the braces where its arm locals live. `switch`
  dissolves as an N-way `DrDispatch` over section blocks (the value
  evaluates once; sections never fall through in C#, so a section block
  simply ends; breaks and goto-cases ride the CFG as scanned edges,
  over-approximate like the loop ones), printed as a real C++ switch with
  goto-case targets keeping their `__case_*` labels; section statements
  dissolve under the jump-scope disciplines, since case labels jump over
  them, unless the section is a block (residue item 4). A BARE block
  statement — the last deferred block-scope construct — dissolves into its
  own sub-state the printer braces: its locals keep their
  C# block scope instead of colliding with a sibling block's same-named local
  in the flattened function scope (the collision that kept it deferred), and
  the analyses see the body's statements rather than one atomic instruction.
  The braces are a fresh scope no enclosing case label or goto can enter
  (C# forbids a goto crossing into a block), so the body is not itself
  jump-scoped — its declarations split like any state-scope declaration.
  What remains deferred at block scope: everything inside a deferred
  statement (atomic by construction); the jump-scope declaration fold stays a
  C++ printing constraint (a jump may not cross an initialized declaration)
  even under blocks. The SYNC lowering now builds the same per-body IR:
  a synchronous body routes through the async walk with framing off (one
  group, no await cut, a used parameter a real argument) and terminators
  printed as plain returns, so its control flow dissolves into the same
  structured shapes and every step is an IR node the analyses can read. The
  emitted text reshapes (the for prints the rewrite, an if braces its arm)
  but the -Os output is size-neutral (boot image `.text` unchanged, the
  optimizer folds the reshaping back). Every sync form builds the IR - no
  base-emitter fallback: a `[Packed]` return prints its pack2/memcpy shape as
  a terminator's verbatim parts, and a `stackalloc` local its array, with the view
  or the pointer that stands beside it. The
  WORKER lowering builds it too: a stackful worker runs linearly, so it takes
  the same framing-off walk with its awaits left INLINE (the `_wkYield`
  statement expression, never a state cut) and its terminators packing the
  worker result (`_ASYNC_RES(..., Complete)`); its expression body packs the
  value directly (the base path reparented it out of the tree and threw). The
  sync path is every synchronous body, not just methods: constructors, free
  and member operators, and property accessors run the same walk. FRAMELESS
  async is no longer a separate walk at all: every non-worker async body takes
  the framed-style walk (awaits are flow breaks; a bare-Task method's returns
  are typed forward closes), and the REALIZATION - frameless inline complete,
  direct tail-suspend return, forward passthrough, or frame + state machine -
  is derived from the built IR's continuation structure and only changes how
  the terminators render (docs/transpiler-architecture.md "Compiler phases").
  So EVERY body the transpiler emits
  OUT OF LINE - framed async, frameless async, worker, and every synchronous
  body - now builds one per-body IR. A deferred atom is always a leaf
  statement (`break`/`continue`/`goto case`/...): `unsafe` dissolves in the
  walk into the block it wraps, `try`/`using` are rejected loud at build,
  and the constexpr-ctor init-list hoist prints from the built IR too
  (skipping the hoisted leading assignments), so the IR path never renders
  a nested statement body from syntax - `GenerateBlock` and the compound
  statement renderer are DELETED (docs/transpiler-architecture.md "One
  path"), and no body of any kind renders outside it: header-inline
  bodies (class templates included) print from their built IRs like the
  out-of-line ones, `[ExternC]` bodies likewise (a single-`return`
  header-inlined body has no flow to model and lives in the shared
  expression layer). The inversion is
  complete; the IR persists, and its payloads carry no raw text of any kind
  - statement lines, assignments, declarations and decomposition values are
  typed records; punctuation is spelled at print
  (docs/transpiler-architecture.md "The payload rule"). Ownership/escape/
  read-before-write (memory.md Tier 0) land on that.

## Invariants (hold at every milestone)

- A split statement evaluates in C# order ("Evaluation order") and never
  evaluates anything the source would not (both-sides-unconditional nodes
  only; arms stay conditional).
- Folded is what C++ makes of it: correct where no two operands could tell
  an order apart, which is what the splitter proves before it leaves
  anything in place. A position may only be *added* to the split set with
  a soundness argument (this file).
- `-Os` output is byte-comparable before/after splitting changes that take
  nothing new (the optimizer folds temps back); the boot gate and
  size-compare enforce this in practice. A read taken ahead of a call is a
  real difference and may cost a register. Branch *expansion* may shift
  codegen by a few bytes (an if/else is not always laid out like the
  folded ternary - kernel: +4 B at M2); M3's printer re-folds where the
  difference matters (the +4 B came back at the M3 expression layer -
  kernel 668 B, the pre-M2 number).
