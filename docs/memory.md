# Dynamic allocation — static ownership (design sketch)

**Status: substrate program started** — the analyses below consume the TAC IR
(`tac-ir.md`), whose milestone 1 (calls-as-instructions, condition/compound
coverage) has shipped; the ownership tiers land on its M3 typed IR.
Previously: This records the agreed
direction so the design survives until the transpiler work frees up; nothing
here is implemented. Companion to `abi-review.md` (whose transpiler-managed
frame pools this composes with).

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
MCUs; a non-atomic refcount is cheap in a cooperative single-threaded kernel
if ever needed.

## Prior art (feasibility evidence)

- **Lobster** — compile-time ownership inference over a whole program;
  statically eliminates ~95% of refcount operations.
- **Perceus (Koka)** — precise static reference counting with reuse.
- **MLKit region inference** — allocation by inferred lifetime region with
  bulk free; regions ≈ pools, a natural MCU fit.
- **Rust** — chose annotations over inference because of *modular compilation*
  and API-stability concerns (inference across module boundaries has poor
  error locality). We are whole-program by construction, so inference is
  defensible where Rust's constraints made it not.

## Alignment with the pool plan

`abi-review.md` item 2 already moves frame pools into the transpiler (sizes
statically known, heuristic sizing). Ownership inference composes directly:
every inferred allocation site gets a **typed pool**, and the statically
placed release is a pool `Free`, not a heap `free()`. That answers the real
MCU objection to dynamic allocation — fragmentation and nondeterminism — not
just leaks.

## Tiered design

1. **Tier 0 — escape analysis (first, cheap, big win).** C# syntax forces
   `new` even for objects that never escape a method or an async frame.
   Non-escaping → stack value / frame slot. No ownership machinery involved.
   Likely covers the majority of `new` in kernel-style code.
2. **Tier 1 — unique ownership inference.** Alias graph per allocation site;
   single-owner-plus-borrows patterns (owner in a field/frame/local, borrows
   provably shorter-lived) → typed-pool alloc + release at the owner's death.
   The release placement must cover the async-exception unwind path
   (`_drThrow`): frame-owned objects free when their frame unwinds.
   Ownership *transfer* is the analysis proving the old alias is dead after
   the handoff — no visible move machinery.
3. **Tier 2 — refcount fallback (possibly never).** Genuinely shared
   lifetimes get a non-atomic RC pointer, with **static cycle detection over
   the type graph** (possible cycle → error, or demand a weak edge). Start by
   making shared lifetimes an error and measure how far the OS gets without
   them.
4. **Everything else — a transpile error, loudly and legibly.** The
   "error on unsolvable" stance is what makes this tractable. The usability
   battle is diagnostic quality: name the conflicting aliases and their
   locations. A small attribute vocabulary — `[Owned]`, `[Borrowed]`,
   `[Shared]` — acts as *assertions that pin inference* (not requirements),
   which also stabilizes inference at package boundaries.

## Known hard cases (design these in, don't bolt on)

- **Borrows across `await`** — a borrow held over a suspension while the
  owner's task may complete is a use-after-free. The analysis must model
  frame/task lifetimes; the conservative rule (borrows do not cross a
  suspension unless the owner is frame-owned or static) is safe and probably
  livable.
- **Intrusive collections** — the kernel's `SelfLinkedList` idiom is exactly
  the aliasing pattern unique ownership rejects. Acceptable while that
  machinery lives in the native floor; the v2 stdlib needs blessed collection
  types whose ownership contract the analysis understands natively.
- **ISR-reachable data** — objects reachable from `[Handler]` code must be
  static or pool-resident; an easy extra rule with a large safety payoff.
- **Error drift** — whole-program inference means an edit in one file can
  surface an error in another. Mitigate with per-signature/per-field
  ownership summaries (report at the signature) and the attribute pins.

## Sequencing

Tier 0 is worth implementing as soon as transpiler work reopens. Tiers 1+ are
a substantial compiler project: spec first (ownership signatures, diagnostics,
attribute vocabulary), designed with the transpiler agent once the current
fix wave lands. Platform contracts (`components.md`, deferred) and the stdlib
collection design intersect this and should be co-designed.
