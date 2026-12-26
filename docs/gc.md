# A precise collector for the ownership residue — design study

**Status: the Tier 2 decision (`memory.md`), built and wired (slices 1 to 5 below).** Instead
of non-atomic refcounts for the lifetimes Tier 1 fails loud on, a precise,
non-moving, stop-the-world mark-sweep collector covering exactly that
residue. The runtime lives in the kernel floor (slice 1, below); the host
test in `docs/gc/` runs that same header; the numbers below are real.

## Why this kernel makes GC unusually cheap

Conventional collectors spend their complexity on the machine stack: stack
maps, register scanning, conservative root guessing. Here that problem does
not exist:

- **There is no stack to scan.** At scheduler scope every task is parked;
  its entire state is its frame chain (pool-allocated, layouts statically
  known — `ComputeFrameSlots` already derives them). The only machine stack
  is the scheduler's own.
- **Roots are already enumerated.** The kernel walks the TCB lists today
  (`WakeScan`); the collector walks the same lists, then each frame chain
  through the same `_DrLink` linkage the scheduler resumes through.
- **The closed world emits exact metadata.** One Roslyn compilation, no
  reflection, no dynamic loading: per-type and per-frame pointer-offset
  tables are a small extension of what the middle end already computes.
- **No finalizers, no threads, no barriers.** The dialect has no
  destructors, so sweep is trivial; single-threaded cooperative means
  stop-the-world is "run it in the scheduler"; the heap is too small for
  generations to pay.

## The lowering audit: no interior pointers can be frame-resident

Precise marking needs every root and field pointer to be a *base* pointer.
Audited against the current lowering (each shape pushed across an `await`):

| carrier | outcome |
| --- | --- |
| raw pointers / stackalloc | impossible — `await` in an unsafe context is CS4004 (Roslyn) |
| heap arrays (`new T[n]`) | impossible — fail-loud, unsupported |
| `ref` locals | **rejected by the lowering** since the by-ref framing fix (`tac-ir.md` residue item 5); confined-to-one-state refs keep reference semantics |
| `T[]` locals | frame-resident as `TypedSpan<T>`, but can only alias *static tables* (no heap arrays exist) |
| span locals | impossible — a `ref struct` live across an `await` is refused by Roslyn (`byref.md`, views) |
| `object` locals | frame-resident as `void*` — an erased pointer, the one untyped carrier |
| `[CppType]` nint-as-pointer params | by design on the kernel async ABI — native trust boundary |

So base-pointer-only marking holds today, preserved by four declaration-site
fences (all `OwnedContract`-shaped validation, the same aliasing hygiene
Tier 1 already enforces for `[Owned]`):

1. no `[Collected]` pointer converted to `object` or a native pointer
   (reference equality's `object?` operand conversion is not a store and is
   exempt);
2. no spans/arrays over `[Collected]` storage, and no `C?` as a **type
   argument** at all — a `Span<C?>`, a user generic, and in particular a
   `Task<C?>`: an async result in flight sits in `TCB.res` as an untyped
   scalar, which the root walk cannot interpret (the one in-flight collected
   value the walk *does* root is the block the dispatch itself delivers,
   tagged `AsyncResult::Allocated` precisely so the walk can tell it apart);
3. no `[Collected]` types through native/`[CppType]`/`Ptr`/`Unsafe`
   surfaces, and no address taken inside a collected object or of a
   collected slot (an interior pointer, or a store no fence would see);
4. **the collected domain is closed**: a collected class is a non-static
   class whose base chain is collected and whose pointer fields point only at
   collected objects; collected pointers live only in frames (a local or
   parameter of a framed body — never a `[Worker]`'s, whose state lives on
   its own machine stack), statics and collected objects. In particular an
   `[Owned]` or Tier-0 object may not hold a collected pointer — pool objects
   are not traced, so a reference through one would be invisible to marking;
   and a collected object may not hold `[Owned]` pointers, nor may a
   collected pointer sit in any `[Owned]` location — nothing would place a
   release, and a collected object has no owner. A collected type never
   travels by value: a copy would be an untraced object.

## Shape

- **Own arena.** Collected objects live in a dedicated region, so
  membership is one range check; frames, pools, statics, stack and MMIO all
  fall outside. Frames and Tier-0/1 objects stay manually managed — their
  lifetimes are already proven; the collector covers only the residue.
- **One header word per object**: type index + mark bit when live, block
  stride + free bit when free — the arena sweeps linearly from either form.
  Reclaimed blocks join per-size-class freelists, rebuilt from scratch each
  sweep, never coalescing (the `MemPool` discipline). `GC_CLASSES` is fixed
  (strides of 8..120 bytes: payloads up to 116); a `[Collected]` type that would exceed it is
  rejected at validation rather than sized around — large collected objects
  are a case that must pay for itself first.
- **Alloc nulls the ref slots** — the dialect zero-inits nothing, but a
  collection between allocation and the constructor's stores must never
  trace garbage (the GC-land analog of the `[Owned]` definite-assignment
  rule).
- **Non-moving**, permanently: DMA buffers and the dialect's address-taking
  (`&f.__own_n`, register views) disqualify motion.

### The safepoint contract — allocation is awaitable

The no-stack-to-scan premise means a collection may only run where every
collected pointer is framed or static. A synchronous alloc that collects on
exhaustion would run mid-task, with live collected locals sitting in state-
function locals — invisible roots. The kernel-native resolution: **exhausted
allocation suspends**. `Gc.Alloc<T>()` is awaitable; when the arena is
full the task parks, the scheduler collects at its scope, the task resumes
and retries. The framing analysis then places every collected local live
across the alloc into the frame *automatically* — the suspension is the
safepoint, and the root set is complete by construction, enforced by the
machinery that already exists. A sync-context alloc may bump but never
collect.

## What the transpiler emits (the integration contract)

- `GcTables::types[]` — per-`[Collected]`-type payload size + ref-field
  offsets (6 bytes + 2/ref, flash; the offsets of every type lie in one
  flat `GcTables::refs[]` each entry points into). The tables are static
  members of `GcTables` because C# fields default to private: every class
  they describe emits `friend struct GcTables;`, and a definition's
  initializer has its class's access. (A local extension would not do —
  friendship is not inherited.)
- Per-frame-type `GcFrameMap`s + **one added word in `_DrLink`** (the map,
  stored by `_drEnter`, where the frame type is statically known) — this is
  how a headerless pool frame identifies itself to the root walk.
- `GcTables::statics[]` — addresses of static collected-pointer slots.
- The strong `_gcDispatch` (a three-line forward to `_gcDispatchImpl`) —
  the link-time fact that the program has collected types; see below.
- The four fences, validated program-wide pre-build like `OwnedContract`.

## Where it lives (slice 1 — shipped)

- `components/kernel/native/minuteos/gc.h` — the collector, **pure**: no
  kernel or ABI dependency, so `docs/gc/test_host.cpp` runs the kernel's
  header verbatim on the host. Marking from typed base pointers, the
  frame-chain walk (`GcMarkChain(leaf, sentinel)` through the
  `_DrLink`-mirroring `GcFrameLink`, stopping at the TCB the spawn root links
  to), the sweep, and `GcTryAlloc`, which never collects on its own.
- `minuteos/abi.h` — `AsyncResult::Collect`, the `map` word in `_DrLink`
  (asserted layout-identical to `GcFrameLink`), the arena's linker symbols.
- `minuteos/async.h` — the glue: `GcAllocOnce` (the awaitable allocation as
  an async_once: the block, or a `Collect` result carrying the type index)
  and `_gcDispatchImpl` (statics + both queues' chains, sweep, retry).
  `_drEnter` seeds the map word (the frame type's map, or null);
  `_wkEnter` seeds null — a worker's state lives on its own stack and is
  never a root.
- `minuteos/gc_hook.h` + `Kernel.Run` — the size gate. `Kernel::Run`
  cannot include `async.h` (that header includes the kernel), so the hook it
  calls on a `Collect` result is declared TCB-opaque and **weak** there; the
  generated `__gc.g.cpp` of a program with collected types defines it
  strongly (slice 3), any other program leaves it undefined and the dispatch
  finds a null address. Nothing of the collector is instantiated in such an
  image: the whole slice costs the kernel **84 bytes** — the `Collect`
  handling in `Run` (a requester stays active with the request pending in
  its result word, so the pass does not sleep; the next pass dispatches it
  at the loop head, at scheduler scope, and resumes the task with the
  block), the wake scan keeping a pending request, and the spawn case (a
  first run that returns `Collect` parks due-now with the request kept —
  never collected inside the spawner, whose registers may hold collected
  pointers) — and the boot image is otherwise byte-identical.
- `targets/cortex-m/sections.ld` — a 2 KB arena under the reserved stack,
  the pool heap ending where it starts.

## The `[Collected]` surface (slice 2 — shipped)

- `[Collected]` (`AttributeUsage(Class)`) in the injected attribute set;
  `MemberMarkers.IsCollected`/`IsCollectedPointer` are the single predicate.
- `OwnedContract.ValidateCollected` runs program-wide before the `[Owned]`
  contracts (an `[Owned]` pin on a collected type is a domain error before
  it is an ownership one) and before any body builds: the declaration
  fences at each type declaration, the position fences at every name of a
  collected type (by value / type argument / array / untraced field or
  property / `[Owned]` location / worker local or parameter), the conversion
  fence at every expression, the `Ptr`/`[CppType]`/address-of fences at
  their sites. Every diagnostic names the fence it enforces.
- A `new` of a collected type fails loud ("awaitable collector alloc, not
  yet supported") until slice 4 lowers it.
- `tests/MinuteOS.Transpiler.Tests/CollectedTests.cs` pins each fence by its
  message, plus the well-formed shape (collected class, static root, framed
  local and parameter, collected-to-collected field).

## The emitted tables (slice 3 — shipped)

- `__gc.g.cpp` (`CppEmitter.GenerateGcUnit`, beside `__init.g.cpp` and
  `__vectors.g.cpp`): the type table in **type-index order = ordinal order
  of the qualified name** (`CollectedTypes` is the one source of that
  order; the allocation lowering names the same index), a derived type's
  entry tracing its inherited fields too; a `static_assert` per type that
  it fits the largest size class; the static root table over every static
  collected-pointer field in the program; the strong `_gcDispatch`.
  Nothing is emitted for a program without collected types.
- Frame maps (`CppImplementationGenerator.WriteStates`): a framed body
  whose frame holds a collected-pointer slot (a slot's members share one
  C++ type, so a slot is collected for all of them — the coloring is
  untouched) gets `__frame_X_gcrefs[]`/`__frame_X_gcmap` beside its frame
  struct and passes the map to `_drEnter`; one without passes nothing.
- **Entry nulling.** A pool frame starts as garbage and the root walk reads
  every mapped slot regardless of liveness, so each collected slot no
  parameter seeds is nulled at entry. A slot that goes dead keeps its last
  pointer until overwritten — a retention, never a misread: a freed block's
  header says free, a recycled one is simply kept alive one cycle longer.
- Auto-properties of collected pointer type are fenced (their backing field
  is storage the tables cannot name); a field is the same thing, traceable.

## The awaitable allocation (slice 4 — shipped)

- **The surface is plain `new C(args)`** inside an async method's own body.
  The lowering treats it as a suspension point exactly like an `await`
  (`BodyIrBuilder.IsCollectedNew` joins `AwaitExpressionSyntax` in every
  "does this contain a suspension" question: statement lowering, expression
  decomposition, loop/break binding), so the framing analysis parks every
  collected pointer live across it — the root set completes by construction,
  as the safepoint contract requires. The dialect fact that follows:
  **allocating a collected type may suspend the task**; it is why the
  allocation is legal only where a suspension is (below).
- **Emission** (`GcAllocPart` + `GcNewPart`, the async_once shape): the
  state opens `{ __async_res_t __r { GcAllocOnce(/* C */ idx) };`, the
  standard suspend check parks on a `Collect` result registering the resume
  state, and the consumer is `target = new ((void*)block) C(args)` with the
  block from `__r.u.value` inline or `_ASYNC_RES_VALUE(__in)` on resume —
  the placement-construct runs on whichever path delivers, once. A
  discarded `new C()` still constructs. The constructor arguments render on
  the constructing path, so their refs belong to both states. A temp for an
  argument-position `new` is a `C?` slot (the expression's type is `C`; the
  temp is annotated so it maps to the pointer and the frame map lists it).
- **Where it is legal** (validated at the declaration, `ValidateCollectedBirth`,
  and backstopped in the plain translator): the body of an `async` method
  that is not a `[Worker]`, outside any lambda or local function, not in a
  field initializer or a sync method or constructor. Rejected forms, each
  by name: an awaited constructor argument (hoist it), a `ref`/`out`
  argument, constructor arguments whose order C++ does not promise (they
  print side by side in the placement construct - `tac-ir.md`, Evaluation
  order), an object initializer, a `new C()` as an argument of an awaited
  call (the existing "awaited argument to an awaited call" rule — hoist it),
  a `new C()` in a return or a condition.
- The type index is `MiddleEnd.CollectedTypes` — the same list the emitted
  table is in, so the header word a block carries is the one the table
  describes.

## The boot-sample proof (slice 5 — shipped)

`samples/boot/KernelTest.TaskGc` (verdict bit 256) runs under QEMU on both
toolchains alongside the six other kernel test tasks — a `[Worker]` among
them, so the chain walk crosses a map-less worker block:

- a three-node list reachable only through the static root `keep`, and a
  second only through the task's own frame (`mine`);
- an awaited child, `Churn(200)`, that allocates two nodes per round, links
  them into a cycle and drops them — 400 blocks of a 16-byte stride through
  a 2 KB arena of 128, while the parent frame (holding `mine`) is a link in
  the chain the root walk follows;
- the churn completes **only if** collections run and reclaim the cycles —
  an arena still exhausted after a full collection ends the task with
  `GcExhausted`, and the completion count falls short;
- the verdict requires both lists to sum correctly afterwards and
  `_gcCollectionCount()` (a diagnostics counter in the glue, bound through
  `[CppName]`) to report at least three collections;
- `Spawned` (verdict bit 512), spawned from `TaskGc`, allocates until a
  collection happens, so its synchronous first run necessarily ends on a
  `Collect` result returned through the **spawn path** rather than the run
  loop — the request must survive the due-now park and be dispatched at
  scheduler scope, never inside the spawner's state function (whose
  registers may hold collected pointers);
- `Hog` (verdict bit 1024), spawned from `Spawned`, keeps every node it
  allocates, so the arena fills with **live** objects and a full collection
  cannot make room: the kernel resumes the allocation with `GcExhausted`,
  which unwinds `HogInner`'s frame and — through the await — `Hog`'s, and
  ends the task. `Spawned` then requires the count to have stopped short of
  the arena's 128 blocks, the line after `Hog`'s await never to have run,
  and its own next allocation to succeed (the list died with `Hog`'s
  frames). It is also the first boot-level exercise of exception
  propagation through `_drPropagate`.

**Debt — the due-now park anchors the next delay.** The spawn path parks a
`Collect` (or `Sleep`) first run with `until = now`. The wake scan keeps
that as the chain anchor, so the task's next relative delay counts from the
park, not from when it is requested. The run loop sets no anchor for the
same results. `Spawned` therefore waits with `DelayUntil`: with
`DelayTicks`, `Hog`'s synchronous fill used up the window, and the check
failed on a slower CPU.

## Hardening (shipped)

**Marking is iterative over a fixed stack.** The first cut marked
recursively, so a collection was as deep on the scheduler stack as the
longest list — unbounded by anything but the arena. `_gcScan` now walks
from a marked object over a `GC_MARK_STACK`-entry array in its own frame
(16 words by default, no static RAM): an object is marked when discovered
and scanned when popped, so a list needs one entry and depth grows only
with fan-out. When the stack is full a discovered object stays
marked-but-unscanned and sets `_gcOverflow`; `_gcMarkDrain` — run by
`GcSweep` before it sweeps, so a caller cannot sweep a half-done mark —
rescans the arena for marked objects until a pass overflows nothing. Each
extra pass is caused by a newly marked object, so it terminates; the worst
case is quadratic in the arena, reached only by graphs wider than the
stack. Pointer reversal would need no stack at all, but it borrows object
fields while marking; this design writes header bits only, so an interrupt
reading the graph mid-collection sees it intact. `test_host.cpp` checks 9
and 10 (a long list; a binary tree) pass at any stack depth —
`-DGC_MARK_STACK=1` forces the drain, and removing the drain fails
check 10.

**Exhaustion is the requesting task's exception, not a kernel hang.** When
a full collection leaves no room, `_gcDispatchImpl` returns
`AsyncResult::GcExhausted` (the kernel's own exception; value = type
index) instead of a block. The allocation's resume state checks for it
like any awaited call's (`AwaitCheck.ExcResume`, releasing owed Tier-1
owners first), so it propagates through the task's awaits and ends the
task, dropping what its frames rooted; every other task runs on. The
price is per site: a method that allocates a collected type "can throw"
(`ThrowAnalyzer`), so its awaiters carry the exception checks. The inline
path cannot throw — the alloc returns a block or a `Collect` request.

## The interrupt fence (shipped)

**Decision: a collection never masks interrupts.** The minuteOS concept is
that an interrupt does the least work that hands off to a task; masking
interrupts for a mark phase whose length follows the live set would trade
that away for something far less robust. So the marker runs with interrupts
enabled, and must be sound against whatever a handler can do in the middle
of it.

What a handler could do wrong is narrow. Marking writes header bits only
(the reason it uses a stack and not pointer reversal), so a handler
*reading* collected objects sees the graph intact and changes nothing the
marker depends on. A handler that *stores* a collected pointer is the
hazard: copy a pointer out of a slot the marker has not reached into one it
has already passed, clear the first, and a live object is never marked -
the sweep frees it under its new owner. And a handler cannot be allowed to
allocate: the freelists are not interrupt-safe, and the allocation may
suspend.

`InterruptContract.Validate` makes that a whole-program, fail-loud rule,
run before any body builds in every program with collected types:

- **Roots**: every `[Handler(slot)]` method except slot 1 - reset is thread
  mode, the program's own entry, and everything is reachable from it.
- **The walk**: statically bound calls (methods, accessors, operators,
  user conversions, constructors with their type's instance initializers
  and the base constructor - the one named, or each that takes no
  argument), a method group anywhere in the body (so
  `KernelTask.Run(obj, M)`, which binds the call synchronously, reaches
  `M`), and for a virtual call every override in the program. Lambdas and
  local functions count as part of the body that holds them. A native
  (`[CppName]`) callee is a leaf: native code is the trust boundary, and
  fence 3 keeps collected types off it.
- **Rejected in that code**: an assignment whose target is a
  collected-pointer slot - a static, a collected object's field, a `ref`
  or `out` parameter; a by-value local or parameter is a register, not a
  slot - including a store of `null` (one rule, no flow analysis); a `new`
  of a collected type; and any call the walk cannot follow - a delegate, a
  function pointer, interface dispatch. Soundness over precision, as in
  the throw analysis: an unfollowable call in interrupt context stops the
  proof, so it is an error rather than an assumption.
- **Diagnostics** name the store and the path that puts it in interrupt
  context: ``[Handler] `W.Tick` -> `W.Push` -> `W.Link` ``.

The way to do such work is the way minuteOS does all interrupt work: the
handler sets a word, a task waits on it and stores the pointer there.
`tests/MinuteOS.Transpiler.Tests/InterruptFenceTests.cs` pins the rule.

## Measured: 790 bytes of code, 81 bytes of RAM (linked, in the boot image)

The study's out-of-line build measured 424 B; wired in (the boot sample
with `TaskGc`, `-O3 -Os`), the collector as linked is:

    clang   gcc
      112   116  _gcScan           (the mark stack walk)
      108    96  GcSweep
      112   112  GcTryAlloc        (freelist pop / bump, ref-slot nulling)
       92   132  _gcDispatchImpl   (root walk; gcc inlines GcMarkStatics)
       76    72  _gcMarkDrain      (overflow rescan)
       52    48  _gcVisit          (range + header test, mark)
       52    76  GcAllocOnce       (the awaitable alloc; gcc inlines GcInit)
       52     -  GcInit
       48    48  GcMarkChain
       32     -  GcMarkStatics
       28    32  _gcBlockStride
       22    18  _gcMark
        4     8  _gcDispatch       (the strong hook)
      ---   ---
      790   758  collector + glue

Bounded marking is 290 B of that (scan, drain, visit, mark, most of the
stride helper) against the recursive mark's 84 — about 200 B for a stack
use that no object graph can grow. The rest of the difference from the
study is the glue the study did not have: the
awaitable-alloc entry, the lazy arena bind, the scheduler-scope dispatch
with the in-flight-result root. Tables for the sample: 18 B (one type, one
static root); frame maps: 12 B per framed body with collected slots.

RAM: 64 B freelist heads + 12 B arena bounds + 4 B collection counter +
1 B overflow flag = 81 B static; 4 B header per collected object; 4 B map
word per frame; the mark stack is 64 B of the collecting stack frame. For
scale: the whole C# kernel is 756 B of text — the collector is about one
more kernel — and an image without collected types links none of it (the
weak hook; `size-compare.sh` shows the kernel unchanged).

Against the refcount alternative it replaces: RC emits code at *every*
assignment site, needs the acyclicity analysis anyway (or a cycle
collector — more code than this), and still cannot reclaim cycles. The
collector is a fixed 424 B, zero per-assignment cost, and reclaiming an
unreachable cycle is `test_host.cpp` check #4.

Correctness (host, `test_host.cpp`, all green): live lists through static
and frame-chain roots survive; garbage reclaims; blocks recycle without
arena growth; shared (diamond) objects mark once; **unreachable cycles
collect**; exhaustion collects and stays bounded; fresh ref slots are null.

**Erased slots are `may_alias`.** The collector reads and writes pointer
slots it does not know the static type of - object fields, frame slots,
static roots, the freelist link in a dead payload - through `gcslot_t`, a
`may_alias` pointer type. Those same words are accessed elsewhere as the
typed fields they are; through a plain `void**` the compiler may assume
the two never overlap and reorder across them once the code meets in one
function. The pool allocator's freelist link was miscompiled by clang in
exactly that way (`memory.md`, Tier 1 executed), which is why the collector
does not rely on its functions staying out of line.

## Open items

- **Runtime-registered interrupt handlers.** The interrupt fence (above)
  roots its walk at the static `[Handler]` methods, which is every handler
  v2 has today. When delegate-style runtime registration lands
  (`design.md`), every method that can be registered must join the roots -
  or the fence is silently incomplete.
- **An unhandled exception is silent.** `GcExhausted` ends its task like
  any kernel exception, and v2 has no log for a task that dies that way
  (1.x logged it); a program that must notice has to observe the missing
  completion.
- **WCET**: an awaited alloc can now take a collection's worth of time.
  Bounded by live-set size (microseconds here), but "allocation may
  suspend" must be a documented dialect fact — which the awaitable-alloc
  surface makes syntactically visible (`await`).
- The fail-loud philosophy stands: `[Collected]` is an opt-in purchase per
  type. The static tiers remain the default; an unsolvable lifetime stays a
  compile error unless the type explicitly buys the collector.
