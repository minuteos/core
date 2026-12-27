# Dynamic allocation — static ownership (specification)

**Status: Tier 0 landing.** The TAC IR inversion has shipped (`tac-ir.md` M3):
every body the transpiler emits builds one typed per-body IR over a derived
state CFG, and that doc closes with *"Ownership/escape/read-before-write
(memory.md Tier 0) land on that."* This file specifies the three ownership
tiers, the attribute vocabulary that pins them, and the diagnostics they owe.
**Tier 0 is implemented** (`TacEscape.cs`, sync + worker bodies — see that tier
below for what ships and what is still owed), and **Tier 1 is implemented
end-to-end** (slices 1–5: return-transfer with the placed release, sync and
async; field ownership with the recursive teardown; parameter transfer with
the lexical handoff; owned-return inference — see the slice list for scope
and per-slice debts); **Tier 2 — the collector — is wired end-to-end**
(slices 1–5: runtime and arena, `[Collected]` and its fences, the emitted
tables and frame maps, the awaitable allocation, and the boot-sample proof
under QEMU; see its list and `gc.md` for the open items). Companion to `abi-review.md`
(whose transpiler-managed frame pools, item 2 DONE, this composes with).

## The question

Can the dialect support C# `new` for heap objects — no GC — by mapping
allocation onto owned pointers and statically analyzing all ownership
transfers, **erroring on unsolvable cases**? The enabling observation: the
transpiler sees the *whole program* (closed world — one Roslyn compilation, no
reflection, no dynamic loading, single-threaded cooperative kernel), which is
the friendliest possible setting for global ownership inference.

## The core correction

The decision point is not `new` → `make_unique`. Smart pointers answer "who
calls delete", but the hard problem is **aliasing**: C# code freely stores one
reference in a field, a list, and a local. Unique ownership means proving that
at every moment exactly one alias owns and the rest are borrows that provably
die first. That proof is the whole problem — and once the analysis has it, the
generated code doesn't need `unique_ptr` at all: the transpiler controls every
emitted line, so it emits **raw pointers with statically placed releases**
(zero overhead, pool-aware). Smart pointers are a safety idiom for humans
writing C++ by hand; generated code skips the ceremony.

For reference (the C++ semantics this replaces): `unique_ptr` = one owner,
zero overhead, transfer by explicit move; `shared_ptr` = refcount, control
block + count traffic (atomic by default), **cycles leak silently**;
`weak_ptr` exists to break such cycles. Stock `shared_ptr` is unsuitable for
MCUs; and even a non-atomic refcount pays code at every assignment site and
still leaks cycles - which is why Tier 2 is a collector, not a count.

## The type axis this rides

For a `[ByVal]` class the dialect fixes reference semantics on the **declared
nullability** of the type (`dialect.md`, `CppTypeMapper.MapType`); a reference
class (`byref.md`) is always the second case, however it is spelled:

- **non-nullable `T` = by-value C++ class.** A `new T(args)` bound to a `T`
  location is already a stack/field value (`T(args)`); no pointer, no owner,
  nothing to allocate. This is the value world and the analyses leave it
  alone.
- **`T?` = `T*`.** A pointer. `new T(args)` bound to a `T?` is the only shape
  that needs an allocator, and today there is none — the value lowering
  (`CppCodeGenerator.Creation`) emits `T(args)`, which does not
  type-match a `T*` target. So heap `new` is *unimplemented*, exactly as the
  question frames it, and every tier below is about giving `new … → T?` a
  statically-owned backing.

Declared types decide, not flow state (`dialect.md`). The analyses therefore
key on the **`new`-expression whose static type is a pointer** (`T?`, `object`
excepted — it is `void*` with no managed identity). Escape and ownership are
questions about *those pointer values* and the locations they reach.

## The analysis substrate (where the tiers live)

The tiers are middle-end analyses at the `TacLiveness` seam: target-independent
passes over the same per-body state CFG the frame-slot analysis already uses,
reading the same substrate and nothing about C++ types or frame layout.

- **CFG:** per-state successor sets (`succ`), `backedgeStates` (intra-state
  re-execution — order-free), and `resumeStates` (states entered by a
  suspension resume; their live-in is exactly what survives the suspension).
- **Per-instruction refs:** `FrameRef(Name, Write, Cond)` — the raw slot a
  step touches, whether the store is definite, whether it sits under await-free
  conditional control flow. Ownership needs two derived relations layered on
  this substrate, computed the same backward-fixpoint way as liveness:
  - **points-to** — for each pointer-typed value, the set of `new`-sites it
    may hold (a finite closed-world flow set; merges at CFG joins).
  - **escape edges** — a `new`-site value assigned into a location that
    outlives the allocating scope: a field of a longer-lived object, a
    returned value, a `by-value` call argument the callee retains (per its
    ownership summary, below), a capture, or a value **live into a
    `resumeState`** whose owner is not itself frame-owned or static.

Because the compilation is closed, points-to and the escape relation are
whole-program: a call is resolved to its concrete target(s) and summarized,
not treated as opaque.

## Ownership signatures (the whole-program glue)

Every function, and every class field of pointer type, carries an inferred
**ownership summary** — the interface that keeps the analysis modular enough to
report errors at a stable location and to stop one edit from re-coloring a
distant file (the "error drift" hazard). A summary states, per pointer
parameter / return / field, one of:

- **`owns`** — the callee/field takes ownership; the caller's alias is dead
  after the call/store. The release obligation moves with it.
- **`borrows`** — the callee/field observes for no longer than the call
  (parameters) or than the owner (fields); the caller keeps ownership and the
  borrow must provably die first.
- **`shared`** — Tier 2 only; a `[Collected]` type, reclaimed by tracing.

Summaries are **inferred** by default (whole-program, bottom-up over the call
graph, fixed-point on recursion) and **pinnable** by the attribute vocabulary
below. A pin is an assertion the analysis must satisfy or reject at the pin
site — it never loosens a proof, only stabilizes and localizes it.

## Tier 0 — escape analysis (first, cheap, big win)

**Goal.** For every pointer `new`-site, decide *does the allocated object
escape its allocating scope?* Non-escaping objects need no ownership machinery
at all — they are materialized in place.

**Input.** points-to + escape edges above, restricted to "escapes the
allocating method/frame". A site escapes iff any value that may point to it
reaches an escape edge on some CFG path.

**Lowering.**

- **Non-escaping.** Materialize the object as a **frame/stack slot** and let
  the pointer be its address. The slot is an ordinary frame-slot-analysis
  candidate: it colors and interferes like any other, and for an async body it
  lands in the frame the state machine already carries — so its lifetime is the
  activation's, freed with the frame on normal completion *and* on the
  `DrThrow` unwind, no extra release site. A `new T()` bound to a `T?` local
  that never escapes thus costs exactly what the by-value `T` form costs; the
  pointer is `&slot`.
- **Escaping.** Deferred to Tier 1 (single owner) or Tier 2 (shared). Under a
  Tier-0-only build, an escaping site is the loud error of the "everything
  else" rule below.

**Why first.** C# syntax forces `new` and pointer types (`T?`) even for objects
whose pointer never outlives the method or async frame — iterator state,
scratch builders, a node handed to one call and dropped. Tier 0 alone is
expected to cover the majority of `new` in kernel-style code, at zero runtime
cost and with no new heap.

**Shipped (`TacEscape.cs`).** A `T? x = new T(args)` local whose pointer is
proven non-escaping materializes as a backing value bound by address, zero heap
(C++17 guaranteed elision constructs even a non-movable `T` in place). The
backing takes the **created** type (`new Derived()` → `Derived __own_x`, not the
declared base — else it slices, and fails to compile for an abstract base) while
the pointer keeps the declared type (the backing address upcasts to it). It
applies to **sync bodies, workers** (which own a real stack, so their locals
persist across inline yields), and **async bodies**. Where the backing lives
follows the pointer's framing (`ComputeFrameLocals`, known once the walk is
done): a pointer that stays within one state function keeps a plain local
(`T __own_x = T(args); T* x = &__own_x;`), and one live across an `await`
becomes a **frame slot** — the backing a dedicated frame field storing in place
(`f.__own_x = T(args); f.x = &f.__own_x;`), reclaimed with the frame on
completion **and on the `DrThrow` unwind**, exactly as the pool teardown already
frees the frame (no per-object release — these value objects are trivially
destroyed). The backing store and the address-of render adaptively from the
framing decision. Escape analysis is syntactic: a use is a
borrow if it is a field read/write on the receiver, a null guard, a **method
call on the pointer whose callee keeps its receiver caged**, a **property or
indexer access on the pointer** whose getter/setter keeps it caged (an accessor
is a method call, analyzed like any other), or the pointer **passed to a
parameter the callee keeps caged**, or initializing a **borrow local** that
itself only borrows (`byref.md`, mechanism C); a return, an alias store, a cast, a capture,
or a ref/out/by-value argument is an escape — sound by over-approximation. The call
cases consult a memoized, whole-program **escape summary**
(`MiddleEnd.Escapes(method, position)`, position −1 the receiver, 0.. a
parameter): does the value passed there leave the callee's body? A field
access is a borrow; a nested call recurses (the receiver or the target
parameter); a value returned, stored, or captured escapes. It is inferred
bottom-up over the call graph and cycle-broken as a least fixpoint — a
virtual call is the join over every
implementation of its slot (`byref.md`, mechanism C), and a native,
interface-dispatched or otherwise unanalyzable target escapes conservatively (the analysis never
guesses across an opaque edge). An escaping site, and a `new` whose construction
itself spans a suspension (an awaited constructor argument), fail loud with the
source location.

Two more names of the object are followed, because its own uses do not show
them. **The constructor that builds it** is asked through the same summary:
its receiver, the constructor its initializer names, and without one the join
over the base constructors that take no argument. One that may keep `this`
gives the object a name that outlives the storage, so a `new` it builds fails
loud wherever that storage is reclaimed - a local, a site, a temporary, an
instance inline member, a pool block - and stays legal only for a
`[Collected]` object or a static inline member. A native type's constructor
is not read and may keep it; an auto-property's accessor only reaches its
backing field and borrows its receiver, in a constructor as anywhere, and a
constructor's assignment to its own get-only auto-property is a store to that
field (`_prop_X = v`), with no accessor to ask.
**A `ref` whose operand mentions the object** may reach into it: taken by a
`ref` local it is one more name (the release hoist, the handoff check and the
loop-site rule see it, like a borrow local), whose own `ref` uses classify the
same way; anywhere else - a `ref` return, a `ref` assignment - it is an
escape, in a callee as in the body that built the object, so a method that
hands out a `ref` into its parameter's object lets that parameter escape.

**Owed (recorded debts, not silent gaps).**
- *Holes found reviewing `byref.md` step 2, open.* Each predates that step.
  - *A `return` that reads an owner inside a `switch` section* declares its
    hoist temp in braces the `return` is outside of, and does not compile.
  - *A pointer operand spilled across an await* (`Use(n, await G())`) gets a
    frame temp of the pointee's value type, and does not compile.
- *A constructor that keeps `this`, building a by-value object.* The check
  above covers the objects a pointer names; `T x = new T(...)` and a by-value
  field are not asked, and a kept `this` names a value that is copied and
  dies with its scope.
- *`Unsafe.AsPointer(ref x.f)`* hands out a pointer into the object that no
  name follows: it is read after an owner's release.
- *By-value copies, devirtualization, indexer writes.* Passing the pointer to a
  **by-value** parameter would be a copy (hence a borrow), but the argument
  emission does not deref a `T?` into a `T` parameter - it emitted broken `f(n)`,
  now a **loud rejection** (`TranslateArguments`, `dialect.md`); supporting it
  (emit `f(*n)`) would enable the borrow and is an open design choice, so it
  stays a conservative escape for now. An interface call stays
  conservative; a virtual one joins its slot's implementations and is not
  narrowed to the created type. An
  indexer *read* now borrows (its getter is analyzed like any accessor); a
  *write* through a ref-returning indexer or property stays a conservative
  escape: it goes through the ref the getter hands out. The
  summary is the borrow half of Tier 1's parameter-direction ownership summaries
  (`owns`/`borrows`), which extend it with the release obligation.
- *Awaited construction.* A `new` whose constructor argument awaits would
  interleave the object's construction with a suspension; materialization stores
  the whole object at one site, so this fails loud rather than split the
  construction across states.
- *Other `new` positions.* The local-declaration shape is materialized -
  both `T? x = new T(...)` and the target-typed `T? x = new()` - and so is an
  argument to a parameter the callee only borrows, as a temporary
  (`byref.md`, mechanism C). A `new`/`new()`
  flowing into any other pointer (`T?`) target — a return, a field/assignment, an
  argument the callee keeps — is escaping-by-construction (Tier 1) and **fails loud** (via
  `TargetIsPointer`, for `new T(...)` and `new(...)` alike) rather than
  emit a value where a pointer is required. A later `x = new T(...)` of a
  non-escaping local, or a choice of `new`s, is not such a target: it is a
  birth site with storage of its own (`byref.md`, per-site storage).

**Read-before-write rider (`TacInit.cs`).** The dialect leaves fields raw
(`dialect.md`: fields are uninitialized unless explicitly initialized; pool
memory is not pre-cleared, `abi-review.md` item 3), so a field of a materialized
owned object read without any initialization is an uninitialized read - flagged
loud with the field name and the read location. Construction that initializes a
field is a field initializer, the invoked constructor (and its `this(...)`
chain), or an object initializer; the body assigning a field anywhere also backs
it. The shipped check is the **sound, order-free subset** - a field neither
initialized by construction nor written anywhere - which needs no dataflow and
is over-inclusive on writes, so it never false-positives. The *path-sensitive*
case (a field written on some paths but read before them) needs per-field
definite-assignment over the state CFG - the recorded refs are slot-level, not
field-level, so this is real dataflow, not the free rider the sketch imagined;
it is a debt (a missed diagnostic, never a wrong one). Inherited fields, and
fields read only through an accessor body, are likewise out of the subset, and
so is a local with a borrow name or a rebirth (`byref.md`, mechanism C): the
check follows one name and one object, and would miss a write through the
other name or take a read of the later object for one of the first. The
objects born at a per-site birth are not checked at all.

## Tier 1 — unique ownership inference

**Goal.** An escaping site with exactly one live owner at every program point
gets a typed-pool allocation and a statically placed release; every other
alias is a borrow that provably dies before the owner.

**Analysis.** Build the alias graph per `new`-site from points-to. The site is
Tier-1-solvable iff there is a single **owning location** (a field, frame slot,
or local) such that, at every program point, all other aliases are borrows
whose live range is dominated by the owner's — i.e. no borrow is live at or
after the owner's death, across calls (checked against callee summaries) and
across suspensions (the borrow rule below).

**Allocation & release.** The site allocates from a **typed pool**
(`abi-review.md` item 2's size-class pools — `::MemPoolGet<T>()` emitted in
place, no pre-clear, deterministic, non-fragmenting) and the release is a pool
`Free` placed at the owner's death, **not** a heap `free()`:

- owner is a **frame slot / local** → release at the end of the owner's live
  range, and on **every `DrThrow` unwind path** that abandons the frame
  (`ThrowAnalyzer` already marks these; the release rides the same terminator
  the frame teardown does). Frame-owned objects free when their frame unwinds —
  the async-exception path is a first-class release site, not an afterthought.
- owner is a **field** → release in the owning object's own teardown (which is
  itself a placed release when that object is owned).

**Transfer** is not a runtime move — it is the analysis proving the source
alias is dead after a handoff into an `owns` location, so ownership (and the
release obligation) relocates with no emitted machinery. A handoff into a
`borrows` location transfers nothing.

### Implementation (grounded in the real primitives)

**Pool ABI.** A Tier-1 object uses the same size-class pool a frame does
(`abi-review.md` item 2; `Kernel.cs`'s `MemPool` = `void* Alloc()` /
`void Free(void*)`): allocation is `::MemPoolGet<T>()->Alloc()` — raw, un-cleared
memory — with the object **placement-constructed** into it (`Ptr.Construct<T>`,
the pattern `KernelTask` already uses for a TCB), and release is
`::MemPoolGet<T>()->Free(p)`. `::MemPoolGet<T>` resolves to the size class
statically, so every alloc/free site names its pool in place — no runtime
handle. This is exactly the frame lifecycle: `_drEnter` allocates the frame,
`_drComplete`/`_drThrow`/`_drPropagate` free it. A Tier-1 object is a
frame-shaped lifetime that is not a frame.

**Ownership summaries — the `owns` half.** The borrow half is already built:
`MiddleEnd.Escapes(method, position)` answers "does the value passed here leave
the callee's body?" The location a value escapes *into* is where ownership
transfers — Tier 1 refines the boolean to a direction: `borrows` (escapes
nowhere persistent — the Tier-0 result), `owns` (escapes into exactly one
persistent location: a field of the receiver, or the return), or ambiguous
(two persistent locations, or a shared one — a Tier-1 failure → Tier 2).
Inferred bottom-up over the same call graph, pinned by `[Owned]`/`[Borrowed]`.

**Release placement — total or it is an error.** The single owner's death is
where the `Free` lands, and every exit path must free exactly once:
- *owner a local / frame slot* — every `return`/fall-off and every `DrThrow`
  unwind (the terminators `_drComplete`/`_drThrow` already free the frame at;
  the object `Free` rides the same ones, `ThrowAnalyzer` supplying the throw
  set). A borrow live past the owner's death is the analysis error.
- *owner a field* — the containing object's teardown, itself a placed release
  when that object is owned; the recursion bottoms out at a stack/frame owner
  or a static.
Totality is a checked invariant: a `new` whose owner death the placement cannot
cover on some path is an internal error, never a silent leak. This is why Tier 1
is spec-first — the correctness is in the placement, not the allocation.

**Vertical slices (each a shippable, TDD-first increment).**
1. **Return transfer, sync.** `[Owned] T? Make()` pool-allocates and returns;
   a caller `T? n = Make()` keeping `n` a single non-escaping owner frees it at
   scope end. The minimal end-to-end alloc + transfer + placed free — and it
   flips today's "`return new` fails loud" into the real path for `[Owned]`
   methods. Split in two so the delicate half lands alone:
   - **1a — producer + guarded receipt (shipped).** A `new` (or target-typed
     `new()`) returned from an `[Owned]` member emits
     `new (::MemPoolGet<T>()->Alloc()) T(args)` — the pool alloc + placement
     construct handing the caller an owner; a pass-through `return Make()`
     between `[Owned]` members transfers ownership onward untouched. Every other
     receipt of an owned result — bound to a local, stored, passed, discarded —
     fails loud (`CheckOwnedReceipt`, guarding both the direct and the
     hoisted-operand render routes): sound, never a silent leak, until 1b emits
     the release. `[Owned]` is the pin (`MemberMarkers.IsOwnedReturn`).
   - **1b — consumer release placement (shipped).** `T? n = Make()` makes `n`
     the single owner; `::MemPoolGet<T>()->Free(n)` lands on every exit of the
     body — each `return` after the receipt and the fall-off (a sync throw is
     already rejected wholesale, so these ARE the exit set). `Free` overwrites
     the block's first word (the freelist link), so a return value that reads
     the owner is hoisted into a typed temp (`__ret`) before the frees.
     Placement soundness is bought by scope, every violation failing loud:
     the owner sits **in a block of a plain sync body** (lexical order =
     dominance; a nested block releases at its own exits - `byref.md`,
     mechanism C), non-escaping (`TacEscape`, reassignment included), not in a
     goto-carrying body, and a deferred statement hiding a method-exit
     `return` from the placed frees is rejected. Two riders shipped with it,
     because a real `Free` makes them reachable:
     - **The producer contract** (`OwnedContract`, validated program-wide
       before any body builds): an `[Owned]` member is a method - an
       accessor marked so is refused, since nothing receives an owner from
       a read. Every return of an `[Owned]` member is a
       fresh `new` of the **exact** return type or a pass-through `[Owned]`
       call of the same type — pools are per-type size classes, so a covariant
       `new Derived()` behind a `Node?` return (or a forwarded producer of a
       different type, or `null`, or a borrowed pointer) would have the
       consumer free through the wrong pool. The contract also makes `[Owned]`
       returns non-null, so the placed `Free` needs no guard.
     - **The receipt type pin**: the consumer local's declared type must equal
       the producer's return type — the release names the pool by it.
     Debts (each fails loud today): worker/packed
     bodies, goto scopes, a consumer re-transferring its owner
     (`return n` from an `[Owned]` member), and a discarded owned result
     (`Make();` — an immediate-free placement, trivially placeable later).
2. **The unwind release (shipped).** The same receipt in an async (framed)
   consumer — the release rides every frame-teardown exit, which async
   widens beyond returns:
   - each `return` (value hoisted into an `intptr_t` result-word temp when it
     reads an owner — the cast happens anyway), incl. both completion paths
     of `return await`, and a `return` whose value awaits in any other
     shape (`return (await N());`, `return F(await N());`), which the
     expression decomposition lowers;
   - the `DrThrow` close (a statement-position `throw`), its value hoisted
     under the same rule;
   - **every awaited child's exception-propagate path**: the `ExcInline` and
     `ExcResume` checks brace the frees in before `_drPropagate` unwinds the
     frame. Owners received *after* an await do not free on that await's
     paths (lexical order is dominance; the owner is top-level).
   The placed release is itself a use, recorded as a synthetic read ref at
   each exit: an owner whose last source read precedes a suspension is still
   frame-resident, because the late `Free` reads it — the framing and slot
   coloring see the release through the same `FrameRef`/`LocalStates`
   channel as source uses, and CHECK_REFS validates the rendered slot
   accesses against them. Workers and bare-Task forwarders stay rejected
   (debts): a worker completes by packed result with no frame teardown to
   ride, and a forwarder's returned task outlives the body.
3. **Field ownership (shipped).** `[Owned]` instance field `T? f` on a class:
   the pointed-to object belongs to the containing instance, and the
   container's teardown frees it — a type carrying owned fields emits its
   own release, and the release a consumer places for the container is one
   call to it (`C::__release(c)`), on every exit slice 1b/2 already covers.
   `__drop` frees the members (each through its own type's `__release` when
   that type carries owned fields, then the base chain's through the base's
   `__drop`) and `__release` drops and returns the object's block. The
   members are the class's to name: C# fields default to private, and the
   first cut's flattened list in the consumer (`Free(c->f->g); Free(c->f);
   Free(c);`) did not compile for one. The teardown made this contract
   load-bearing (`OwnedContract.ValidateOwnedFields`, program-wide pre-build;
   everything outside it fails loud):
   - **Definite assignment.** The dialect zero-inits nothing and `Free` takes
     neither garbage nor null, so every constructor assigns each own `[Owned]`
     field exactly once, as a top-level statement (`f = ...`/`this.f = ...` —
     lexical dominance, no conditional assignment, no `return` ahead of it,
     no `: this(...)` delegation, no use of the field before the assignment
     completes, RHS included), from a fresh `new` of the exact field type (pool-allocated and
     placement-constructed like a producer return), an owner handed over
     (slice 4) or an `[Owned]` producer
     call of the exact type. A type with owned fields and no constructor is
     rejected. Teardown then frees unconditionally — no guard, no null.
   - **Storage of its own.** Not in a `[Union]`: teardown would free whatever
     was last written to the shared storage.
   - **Borrow-only everywhere else.** A write outside the constructor would
     leak the current value; a read classifies through the Tier-0 use rules
     (`TacEscape.PointerUseEscapes`) — member access and caged arguments
     borrow, as does a borrow local (`byref.md`, mechanism C); a
     stored alias, a capture or a ref would outlive the teardown and fails
     loud. The one
     way out is a borrowed return: a non-virtual sync member may `return f;`
     its own receiver's field, and its callers then treat the result as a
     use of the receiver (`byref.md`, mechanism C).
   - **No by-value travel.** A value copy of a type carrying owned fields
     (directly or via its base chain) duplicates the ownership and
     double-frees: by-value locals, parameters, returns, property types, and
     fields of such a type are rejected, as is `[Owned]` on a non-class type.
   - **Tier-1 births only.** `new C()` of such a type is legal only as an
     `[Owned]` producer return or a constructor owned-field assignment — a
     Tier-0 materialization has no teardown to free the ctor-allocated
     fields.
   - **Acyclic owns-graph.** The emitted teardown flattens the ownership tree,
     so a cycle (checked over type symbols, whole-program) fails loud until
     Tier 2's `[Borrowed]` edge exists to break it.
   - **Inline members count** (`byref.md`, mechanism A). A `readonly` field
     constructed in place holds its object for the container's life exactly
     as an owned field does, without the block: the use rules above govern
     it, and "carries owned fields" is now "needs a drop" - a type with
     `[Owned]` fields or with an inline member whose type needs one. The
     container's `__drop` descends into such a member with the member
     type's `__drop`; an inline member is a third legal birth of a type
     that needs a teardown.
   - **A slot is the exception** (`handoff.md`). An `[Owned]` field
     declared `T?`, with `T` a reference class, starts empty and may change
     what it holds: `f = source;` refills it and releases what it held,
     `f = null;` empties it, `Own.Take(ref f)` hands what it holds back as
     an owner that may be nothing. Its teardown and that owner's release
     are checked. What reads it is a borrow that ends when any slot may
     empty.
   Debts: static `[Owned]` fields (a static inline member is the shipped
   static bottom-out: immortal, never torn down), owned
   arrays/collections, partial classes assumed single-declaration.
4. **Parameter transfer (shipped).** `[Owned]` parameter: the callee assumes
   the argument's release obligation.
   - **An owner is not made across a suspension.** `Make(await N())`, or
     one with a `[Collected]` `new` among its arguments, is refused unless
     it is itself the argument of an `[Owned]` parameter
     (`Sink(Make(await N()))`): the lowering renders such a call apart
     from whatever else receives it, where no release is placed. And an
     argument that hands an owner over is followed by no suspension among
     the arguments after it (`Sink2(Make(1), await N())`, `Sink2(Make(await
     N()), await N())`): made where C# makes it, it would wait in the
     frame, and if the wait fails nothing releases it. An await after the
     call is no such wait: the call is made, and takes the owner, ahead
     of it.
   - **Callee side is free.** The parameter joins the owner list from entry,
     and the whole placement machinery of slices 1b–3 applies verbatim: freed
     (with its recursive field teardown) on every return, fall-off, `DrThrow`
     and exception-propagate path, framed when it crosses a suspension.
     Placement scope as before — sync or framed async block bodies, a
     constructor's included (its initializer is not: an `[Owned]` parameter
     named in `: base(...)` or `: this(...)` is refused);
     workers/forwarders/packed/goto bodies, accessors, operators,
     local functions and virtual/abstract members fail loud. A native-mapped
     callee ([CppName]/[ExternC]) is a trust boundary: the attribute documents
     that the native side frees.
   - **Caller side is a legality check** (`OwnedContract.ValidateOwnedParams`):
     an argument to an `[Owned]` parameter must actually carry ownership —
     a fresh `new` of the exact parameter type (pool-allocated at the call
     site: the sink pattern `q.Push(new Item())`, awaited callees included),
     an `[Owned]` producer call of the exact type, or a **sanctioned lexical
     handoff** of an existing owner. Borrowed pointers, `null`, owned fields
     (their release belongs to the container's teardown), ref/out, params
     arrays and defaulted `[Owned]` parameters fail loud. So does an
     `[Owned] this`: a receiver is no argument, and none of this would
     check it.
   - **The handoff** (`SanctionedTransferStatement`, shared between validation
     and the builder so they cannot drift): a top-level expression statement
     that does not suspend that gives a receipt local or the member's own
     `[Owned]` parameter away - as an argument to an `[Owned]` parameter, or
     as the source of `f = x;` into an owned field of the object the body
     runs on (a slot, `handoff.md`; or a constructor's one assignment of a
     field that is full for life, which takes no owner that may be
     nothing) - with **no use of the owner after it, and no other in the
     statement**: a second sink would release it twice, and a borrow passed
     beside it is read by a callee that has let it go. Lexical
     order is dominance, so exits before the statement still free the owner
     and exits after it do not — the walk drops the owner as it crosses the
     statement. A conditional or awaited handoff (leak on the untaken path /
     needs resume-aware placement) fails loud — the awaited handoff is a
     recorded debt.
   - In the caller's escape analysis an `[Owned]`-parameter argument is an
     unconditional escape, which keeps Tier-0 stack backings out of callee
     frees for free.
   - **Handing back.** A sync producer's `return x;`, where `x` is a receipt
     local or its own `[Owned]` parameter of the exact return type, gives
     the owner to the caller: that exit releases every owner but `x`. It
     may stand in a branch - each exit is its own - and it is the one
     escaping use an owner has besides the handoff.
5. **Summary inference (shipped — returns).** `MiddleEnd.OwnsReturn`: a method
   whose every own return is a fresh `new` of the exact return type, a call
   to an owning method of the same type or an owner of that type handed
   back by name **is a producer, no pin needed** —
   bottom-up over the call graph, memoized, sharing the exact conformance
   predicate with the pinned-producer validation
   (`OwnedContract.ConformsAsOwnedReturn`) so the two cannot drift. The
   inference is deliberately narrower than the pin:
   - **Pessimistic on cycles** — recursion is not inferred; the explicit
     `[Owned]` pin breaks the cycle (and reads as documentation where the
     shape is non-obvious). Since a non-inferred `return new` fails loud
     exactly as before, inference only ever legalizes programs that
     previously failed — it never changes a compiling program's meaning
     (verified: the kernel boot tree is byte-identical under it).
   - Sync ordinary methods and local functions only — no accessors (a
     property that allocates should say so at its declaration), no
     virtual/abstract (unverifiable dispatch), no native (trust needs a
     visible pin).
   - **The pin is the slot's.** A virtual or interface member is a producer
     by its `[Owned]` alone, and so is everything that overrides or
     implements it, marked or not: each is held to the producer's returns,
     since a caller that knows only the declaration releases what it is
     handed. An override may not add a pin its declaration lacks - that
     caller would never release. A member a base class declares, that only
     a derived class makes an interface's, cannot know: it is marked itself.
     Nothing with another declaration is inferred a producer: the pin is
     written where every caller can read it.
   The inferred producer is a first-class owned source everywhere the pinned
   one is: receipts, `[Owned]`-parameter arguments, owned-field constructor
   assignments, transfer chains, pass-through returns. **Parameters and
   fields stay pinned by design**, not as debt: a parameter's ownership has
   no callee-side signal (a borrow body and an own body look identical —
   the frees are ours to emit), and an owned field rewrites its whole type's
   contract (teardown, no-by-value travel) — a change that must be visible
   at the declaration, never inferred in from a distance. The pins double as
   the package-boundary assertions the tier promised.

**Executed (`byref.md` step 0).** Until that step the boot sample used
neither Tier 0 nor Tier 1 and the tests pinned emitted text, so nothing had
put a pool allocation through a C++ compiler, let alone run one.
`KernelTest.TaskTiers` now does, under QEMU on both toolchains: a stack
backing, a producer and its placed release, a container releasing private
members, an owner handed to a callee, and the frame-resident forms of the
backing and the owner across an inline completion and a real suspension.
The values prove the objects; the proof that every release ran is the pool
watermark, which 70 rounds may not move. Compiling and running found seven
defects, all fixed:

- *Compile errors.* A unit that pool-allocates without an async method
  never included the allocator's header (now included wherever pool code
  lands); a consumer's release read private owned fields from outside the
  class (the class now releases its own); a one-line producer emitted in
  the header named a class declared further down as an incomplete type
  (such bodies are now defined after every type in the header).
- *A leak.* A one-line method with an `[Owned]` parameter was emitted
  through the header's inline shortcut, which renders the bare return
  expression and dropped the release the callee owes - every call leaked
  its argument. The watermark caught it: 16 bytes per round.
- *A clang miscompile.* The pool wrote its freelist link through a plain
  `void**`. Inlined next to a pending read of the freed object's field,
  clang ordered the read after the link store, since the two "cannot
  alias": `a->v + b->v` followed by the release of `a` and `b` returned
  the link as `b->v`. The link is now a `may_alias` access (and so are the
  collector's erased slots, `gc.md`).
- *A frame-slot clobber.* The liveness walk did not record the constructor
  arguments of a Tier 0 backing as reads, so a variable whose last use was
  one looked dead and a later variable could be colored into its slot
  before the `new` read it. Found by CHECK_REFS the moment the boot tree
  contained the shape.
- *A silent non-initialization.* A field initializer on a class with a
  static instance makes the static's initializer dynamic, and this image
  runs no static constructors: the object stayed zeroed without a word.
  The linker script now counts `.init_array` and fails the link on one.

One more, found reviewing `byref.md` step 2 and present since Tier 0 first
materialized in async bodies: a backing was framed only when its pointer was
live across a suspension *by name*. A statement that awaits holds what it
read before suspending under no name at all - the argument of the awaited
callee (`await Use(n)`, where `n` is not named again), an operand the
splitter spilled - and the object sat on a state function's stack that had
already returned. A backing is now framed whenever a statement that awaits
names any name of its object. `TierRoundAsync` lends a stack object to a
callee that parks; without the fix the parked round reads garbage.

Debt: the release on an exception path is still not executed - the v2
floor defines no user exception type to throw (`DECLARE_EXCEPTION` is
emitted but not defined), so only the kernel's `GcExhausted` propagates
today, and no owner is live across it in the sample.

## Tier 2 — the collector (shipped)

**Decision: Tier 2 is the precise collector of `docs/gc.md`, not refcounts.**
Genuinely shared lifetimes — no single dominating owner, the shapes Tier 1
fails loud on — get a `[Collected]` type: allocated in a dedicated arena and
reclaimed by a precise, non-moving, stop-the-world mark-sweep that walks the
parked tasks' frame chains and a statics table. The study measured it at 424
bytes of code and 76 of RAM; as linked in the boot image, with its scheduler
glue and bounded marking, it is 790 bytes of code and 81 of RAM (`gc.md`),
with a 4-byte header per collected object and one added `_DrLink` word per
frame.

Why the collector beats refcounts on this kernel's own terms:
- **Fixed cost, not per-site cost.** Refcounts emit inc/dec at every
  assignment and parameter boundary — code size at each site, in a 668-byte
  kernel. The collector is one block of code, zero per-assignment overhead.
- **Cycles.** Refcounts cannot reclaim a cycle; the refcount plan needed a
  static acyclicity analysis *and* `[Borrowed]` weak edges to avoid leaks.
  The collector reclaims unreachable cycles outright (`test_host.cpp`
  check 4), so the type-graph cycle check and the weak-edge vocabulary are
  unnecessary for Tier 2 (they remain in Tier 1, where the recursive
  teardown genuinely needs acyclicity).
- **Roots are already known.** No machine stack to scan at scheduler scope,
  frame layouts statically derived, TCB lists already walked — the costly
  parts of a conventional collector do not exist here.

What stays true: **shared lifetimes remain a loud Tier-1 error** until a type
opts in with `[Collected]`. The static tiers are the default; the collector
is a deliberate purchase per type, never ambient forgiveness, so the
fail-loud surface is untouched.

The wiring, as shipped (each a slice of its own, same discipline as Tier 1;
the integration contract is in `gc.md`):
1. **Runtime + arena (shipped).** The collector is `minuteos/gc.h` in the
   kernel floor — pure, host-tested verbatim by `docs/gc/test_host.cpp`;
   `async.h` holds the glue (`GcAllocOnce`, `_gcDispatchImpl`), `abi.h` the
   `Collect` result and the `_DrLink` map word, the qemu target a 2 KB arena.
   `Kernel.Run` dispatches a `Collect` result through a **weak** hook
   (`minuteos/gc_hook.h`) that only a program with collected types defines
   (its generated `__gc.g.cpp`, slice 3): any other image instantiates no
   collector code at all — the kernel pays 84 bytes for the `Collect`
   handling (a pending request in the result word, dispatched at the loop
   head at scheduler scope — after a run or after a spawn's first run).
   Marking is iterative over a fixed stack, so no object graph can grow
   the collection's stack use (`gc.md`, hardening).
2. **`[Collected]` + the four fences (shipped).** `OwnedContract`-shaped,
   program-wide pre-build, ahead of the `[Owned]` contracts: no `object` or
   native-pointer conversion, no spans/arrays/type arguments over collected
   pointers (a `Task<C?>` result in flight is an untyped scalar the root
   walk cannot see), no native/`[CppType]`/`Ptr`/address-of surfaces, and
   the closed domain — a non-static class on a collected base chain whose
   pointer fields are collected, its pointers only in framed locals and
   parameters (never a worker's), statics and collected objects, never by
   value or in an `[Owned]` location. Births fail loud until slice 4.
   The dispatch found one more root while the fences were drawn: the block
   it delivers through `TCB.res` to a task that has not yet resumed — now
   tagged `Allocated` and rooted explicitly (`test_host.cpp` check 8).
3. **Emitted tables (shipped).** `__gc.g.cpp` — the per-type ref-offset
   table in qualified-name order, the statics root table and the strong
   `_gcDispatch`, as `GcTables` members every described class befriends
   (C# fields default to private) — and per-frame maps off the slot
   coloring, passed to `_drEnter`, with the unseeded collected slots nulled
   at entry (a pool frame starts as garbage). Emitted only for a program
   with collected types; the boot image is byte-identical without.
4. **Awaitable allocation (shipped).** A plain `new C(args)` in an async
   method's body is a suspension point of the lowering: it emits the
   async_once-shaped await of `GcAllocOnce(idx)` and placement-constructs
   the block on the inline or the resumed path — bump when space allows,
   park on `Collect` and retry on exhaustion. The suspension is the
   safepoint, and framing completes the root set by construction. A sync
   body, a worker, a lambda or a field initializer cannot allocate a
   collected type; the diagnostic says so at the `new`.
5. **Boot-sample proof (shipped).** `KernelTest.TaskGc` holds one list
   through a static root and one through its own frame, then awaits a
   child that churns 200 dropped two-node cycles through the 2 KB arena
   (128 blocks of that node) while the parent frame sits in the chain and
   six other tasks (a worker among them) run alongside. The churn completes
   only if collections run and reclaim the cycles, and the verdict requires
   both lists intact and at least three collections; a task it spawns hits
   the full arena on its synchronous first run, proving the spawn path's
   `Collect`; and a task that keeps everything it allocates fills the arena
   with live objects and is ended by the kernel's `GcExhausted` exception
   while the rest run on. `RESULT:PASS` on gcc and clang.

## Everything else — a transpile error, loudly and legibly

The "error on unsolvable" stance is what makes this tractable, and it inherits
the dialect's fail-loud contract (`CLAUDE.md`: an unsupported construct throws
`TranspileException` with the source location; silently degrading emits code
that compiles and misbehaves). The usability battle is **diagnostic quality**,
which is a hard contract here, not a courtesy:

- name the `new`-site and the escape edge or conflicting aliases **with their
  source locations** (the alias that forced the failure, and where);
- report at the **owning signature/field** (its ownership summary), not at some
  incidental downstream use, so the error is stable under distant edits;
- when a single pin would resolve it, **say which** (`[Owned]` here, or a
  `[Borrowed]` weak edge there).

## Attribute vocabulary (inference pins)

A small vocabulary of assertions that **pin** inference — they do not request a
behavior, they assert an ownership summary the analysis must prove or reject at
the pin, and they stabilize inference at package boundaries. They join the
dialect attribute table (`dialect.md`); style matches the existing markers.

| attribute | meaning |
|---|---|
| `[Owned]` | on a pointer parameter, return, or field: asserts this location **takes ownership** (summary `owns`). Rejected if inference proves an alias outlives it. |
| `[Borrowed]` | asserts this location **only borrows** (summary `borrows`). Rejected if the value provably escapes through it. (Its earlier second role — the weak edge breaking a Tier-2 refcount cycle — is gone with the refcount plan; the collector reclaims cycles.) |
| `[Collected]` | Tier 2: on a class, opts the type into the collector (`docs/gc.md`) — its instances live in the collected arena and may be freely shared; the four domain fences apply. The explicit spelling of "I need sharing here." |

Pins are optional everywhere inference already succeeds; they earn their keep
at signatures the analysis can't localize and as executable documentation of
an owner's contract.

## Known hard cases (designed in, not bolted on)

- **Borrows across `await`.** A borrow held over a suspension while the owner's
  task may complete is a use-after-free. The analysis models this directly: a
  borrow **live into a `resumeState`** is rejected unless the owner is
  frame-owned or static (the conservative rule — safe, and expected livable).
  This is not a special case; it falls out of the escape relation keying on
  `resumeStates`.
- **Intrusive collections.** The kernel's `SelfLinkedList` idiom (native C++
  floor) is exactly the multi-alias pattern unique ownership rejects.
  Acceptable while that machinery stays in the native floor; the v2 stdlib
  needs **blessed collection types** whose ownership contract the analysis
  understands natively (an element is `[Owned]` by the container, iteration
  yields `[Borrowed]`), co-designed with `components.md`. `handoff.md`
  proposes the owned slot such a type would be built on.
- **ISR-reachable data.** Objects reachable from `[Handler]` code
  (`dialect.md`: whole-program vector registration) must be **static or
  pool-resident** — never a frame slot that unwinds under them. An extra rule
  keyed on reachability from `[Handler]` entry points, cheap in the
  whole-program graph, large safety payoff. The collector's half of it is
  shipped: handler-reachable code may read collected objects but never
  store their pointers or allocate them (`gc.md`, the interrupt fence -
  collections run with interrupts enabled, by decision). The reachability
  walk it built (`InterruptContract`) is the one the Tier 0/1 rule needs.
- **Error drift.** Whole-program inference means an edit in one file can
  surface an error in another. Mitigated by the ownership summaries (report at
  the signature/field, per-summary) and the attribute pins — the two together
  are the localization contract, not optional polish.

## The larger arc — byref-default without a GC

The tiers above were written as opt-in: a class was a value by default, and only a
`T?` (pointer) allocation engaged this machinery. The default has since flipped
(`byref.md`, step 4): every `new` of a class not marked `[ByVal]` engages it. The intended destination
inverts that (`dialect.md`, "Value vs reference"): a class becomes **by
reference** by default — every instance a pool/stack object under static
ownership — with `[ByVal]` the explicit opt-out for value types (registers,
packed/hardware structs, small PODs), and `?` demoted to meaning only
nullability. That is C#'s own reference model, delivered without a GC: escape
analysis keeps a non-escaping object on the stack/frame (Tier 0, zero heap), a
single-owner escaping object in a typed pool with a placed release (Tier 1), and
only a genuinely shared object collected (Tier 2, `[Collected]`). Seen this way the tiers are
not a bolt-on for `T?`; they are what makes a reference-default language
tractable on an MCU.

The flip is **gated on Tier 1**. By-reference makes most objects escape (into
fields, returns), so without the pool + placed-release path they would all be
errors — the default must stay value until Tier 1 lands and proves robust, and
`[ByVal]` joins the pin attributes then. What is already shipped (Tier 0: escape
→ in-place/frame materialization) is precisely the part that makes the eventual
by-reference default *cheap* rather than allocation-heavy; the friction it
removes for `T?` today is the same friction it removes for every reference then.

The design pass is `byref.md` (a proposal, not yet a contract). It measured
the tiers against everyday reference-style code before designing anything:
10 of 21 ordinary idioms compile, a pool-owned member costs half again the
code and three times the RAM of an embedded one, and the flip itself is not
a migration (the corpus already names classes as `T?`). Its sequence puts
the missing mechanisms first - inline members, stored borrows, everyday
borrow flow - and the default change last. Inline members and static
storage are shipped (its step 1), and so is everyday borrow flow (its
step 2); 21 of 22 idioms compile, the last being a stored borrow.

## Sequencing

1. **Tier 0 + read-before-write** — escape analysis + non-escaping
   materialization is the first, cheapest, highest-coverage step and touches no
   heap. *Shipped* (`TacEscape.cs` + `MiddleEnd.Escapes`: sync/worker local
   declarations, with the cross-body escape summary so owned objects can be
   used through their own methods, passed to functions that only borrow them,
   allocated in async bodies whether or not they cross a suspension — a
   frame-resident backing when they do — and used through borrowing
   property/indexer accessors; plus the read-before-write diagnostic,
   `TacInit.cs`); the remaining `new` positions, awaited
   construction, and path-sensitive read-before-write are the recorded debts
   under Tier 0 above.
2. **Tier 1** — the substantial compiler project: ownership summaries + alias
   graph + placed releases (including the `DrThrow` unwind sites) over the
   existing size-class pools. *Shipped* in the five slices listed under
   Tier 1, each with its recorded debts; the blessed collection types are
   still to be co-designed with the stdlib work.
3. **byref-default + `[ByVal]`** — *shipped* (`byref.md`, step 4, with what a
   reference class is still owed) — the payoff of Tier 1 (see "The larger arc"):
   once escaping objects have a sound pool + placed-release path, the class
   default can flip from value to reference and `[ByVal]` becomes the opt-out.
   A migration in its own right (every current value class earns a `[ByVal]`),
   sequenced *after* Tier 1 proves robust, never before.
4. **Tier 2 — the collector** (`docs/gc.md`). *Shipped* ahead of the flip,
   in the five slices listed under Tier 2 plus the hardening pass (bounded
   marking, exhaustion as an exception, the interrupt fence). A shared lifetime is still a loud
   Tier-1 error unless its type buys the collector with `[Collected]`.

Platform contracts (`components.md`, deferred) and the v2 stdlib collection
design intersect Tiers 1–2 (the blessed intrusive types) and are co-designed
with them.
