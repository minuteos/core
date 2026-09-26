# A precise collector for the ownership residue — design study

**Status: measured prototype, not wired.** This is the Tier-2 *alternative*
contemplated in `memory.md` ("refcount fallback (possibly never)"): instead
of non-atomic refcounts for the lifetimes Tier 1 fails loud on, a precise,
non-moving, stop-the-world mark-sweep collector covering exactly that
residue. Sources and tests in `docs/gc/`; the numbers below are real.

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
| `T[]`/span locals | frame-resident as `TypedSpan<T>`, but can only alias *static tables* (no heap arrays exist) |
| `object` locals | frame-resident as `void*` — an erased pointer, the one untyped carrier |
| `[CppType]` nint-as-pointer params | by design on the kernel async ABI — native trust boundary |

So base-pointer-only marking holds today, preserved by four declaration-site
fences (all `OwnedContract`-shaped validation, the same aliasing hygiene
Tier 1 already enforces for `[Owned]`):

1. no `[Collected]` value converted to `object`;
2. no spans/arrays over `[Collected]` storage;
3. no `[Collected]` types through native/`[CppType]`/`Ptr` surfaces;
4. **the collected domain is closed**: collected pointers live only in
   frames, statics and collected objects. In particular an `[Owned]` or
   Tier-0 object may not hold a collected pointer — pool objects are not
   traced, so a reference through one would be invisible to marking; and a
   collected object may not hold `[Owned]` pointers — nothing would place
   their release.

## Shape

- **Own arena.** Collected objects live in a dedicated region, so
  membership is one range check; frames, pools, statics, stack and MMIO all
  fall outside. Frames and Tier-0/1 objects stay manually managed — their
  lifetimes are already proven; the collector covers only the residue.
- **One header word per object**: type index + mark bit when live, block
  stride + free bit when free — the arena sweeps linearly from either form.
  Reclaimed blocks join per-size-class freelists, rebuilt from scratch each
  sweep, never coalescing (the `MemPool` discipline). `GC_CLASSES` is a
  transpiler-emitted constant sized by the largest `[Collected]` type.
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

- `_gcTypes[]` — per-`[Collected]`-type payload size + ref-field offsets
  (6 bytes + 2/ref, flash).
- Per-frame-type `GcFrameMap`s + **one added word in `_DrLink`** (the map,
  stored by `_drEnter`, where the frame type is statically known) — this is
  how a headerless pool frame identifies itself to the root walk.
- `_gcStatics[]` — addresses of static collected-pointer slots.
- `GC_CLASSES`, arena bounds (linker region).
- The four fences, validated program-wide pre-build like `OwnedContract`.

## Measured: 424 bytes of code, 76 bytes of RAM

`arm-none-eabi-g++ -mcpu=cortex-m3 -mthumb -O3 -Os -fno-exceptions
-fno-rtti` over `gc.cpp` (the `size-compare.sh` flags):

    200  GcCollect   (root walk + inlined sweep)
    120  GcAlloc     (freelist pop / bump / collect-retry, ref-slot nulling)
     76  Mark        (typed depth-first)
     28  GcInit
    ---
    424  collector core          (+68 of test-only introspection)

RAM: 64 B freelist heads + 12 B arena bounds = 76 B static; 4 B header per
collected object; 4 B map word per frame; per-type flash as above. For
scale: the whole C# kernel is 668 B of text — the collector is ~64% of a
kernel, or ~5 memcpys.

Against the refcount alternative it replaces: RC emits code at *every*
assignment site, needs the acyclicity analysis anyway (or a cycle
collector — more code than this), and still cannot reclaim cycles. The
collector is a fixed 424 B, zero per-assignment cost, and reclaiming an
unreachable cycle is `test_host.cpp` check #4.

Correctness (host, `test_host.cpp`, all green): live lists through static
and frame-chain roots survive; garbage reclaims; blocks recycle without
arena growth; shared (diamond) objects mark once; **unreachable cycles
collect**; exhaustion collects and stays bounded; fresh ref slots are null.

## Open items (deliberate, before any wiring)

- **Mark recursion depth** = object-graph depth on the scheduler stack.
  Production wants a bounded mark stack or pointer-reversal; both fit in
  ~100 extra bytes.
- **WCET**: an awaited alloc can now take a collection's worth of time.
  Bounded by live-set size (microseconds here), but "allocation may
  suspend" must be a documented dialect fact — which the awaitable-alloc
  surface makes syntactically visible (`await`).
- Statics enumeration and TCB-list walk are modeled, not wired.
- The fail-loud philosophy stands: `[Collected]` is an opt-in purchase per
  type. The static tiers remain the default; an unsolvable lifetime stays a
  compile error unless the type explicitly buys the collector.
