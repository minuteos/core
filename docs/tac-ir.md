# The TAC IR — one substrate for flow analysis

Status: PROGRAM STARTED — milestone 1 (splitter coverage) shipped; the typed
IR and printing separation are the roadmap below. Companion to `memory.md`
(whose ownership/escape/read-before-write analyses are the main customer)
and `emit-policy.md`.

## Purpose

TAC emission exists **primarily to make flow analysis predictable** — the
debugger line:column mapping is a welcome side effect, not the reason. The
whole-program analyses this tree is building (framing/liveness, slot
coloring, can-throw today; ownership, escape, read-before-write next) want
one uniform substrate where every def and use is explicit and every
evaluation step is one instruction. Upstream already took this turn ("TAC
emission is the emission"); this document pins the end state so coverage
gaps are debts, not design.

## Current state (after milestone 1)

The per-body IR is the recorded instruction stream: per state, a list of
`Instr` (deferred syntax or parts) each carrying its ordered refs
(name, read/write, conditional flag), over the structural state CFG
(successor edges + backedge marks). The analyses run on that. The TAC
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
pure prefix unary, casts, and (M1) invocations. Constants never split.

## The folded residue (deliberate, with analysis contracts)

1. **Short-circuit `&&`/`||`/`??` and `?:`** — control flow inside an
   expression. Expanding them into explicit branches is the *async*
   decomposition's job when awaits force it; for await-free expressions,
   expansion inside one state would either force temps into frame slots
   (if split into states) or need sub-state basic blocks (see roadmap).
   Until expanded, the analysis contract is the memory.md philosophy:
   **owner-typed values must not flow through folded conditional
   expressions — the ownership analysis errors** ("rewrite as if/else"),
   it never guesses. Non-owner dataflow through the folded residue is
   handled conservatively (all refs, no kill).
2. **Sync `while`/`for` conditions** — hoisting a temp above the loop
   breaks per-iteration re-evaluation. The M2 rewrite keeps semantics:
   `while (c)` → `for (;;) { <c as TAC>; if (!t) break; body }`, and
   `for (i; c; inc)` → `i; for (;; inc) { <c as TAC>; if (!t) break; body }`
   (the header incrementor keeps `continue` correct). Only needed when the
   condition contains a call or owner flow; trivial conditions may stay
   folded as a printing choice.
3. **`else if` conditions (sync)** — hoisting above the `else` evaluates
   unconditionally; expansion needs the nested-`else { if }` print shape.
   M2, same rewrite family.
4. **goto/label bodies and switch sections** — C++ forbids jumping over
   `auto&&` declarations, so splitting is suppressed there today. This is a
   *printing* constraint, not an IR one; it dissolves in M3.

## Roadmap

- **M1 (shipped)**: coverage above; every call an instruction; conditions
  split where sound; analyses unchanged but seeing finer refs.
- **M2**: loop-condition rewrite; `else if` nesting; short-circuit/`?:`
  expansion for await-free expressions *within* a state (sub-state
  structured emission — plain C++ `if/else` around TAC, temps stay locals);
  per-instruction defs/uses replace the interval heuristic in slot-coloring
  interference.
- **M3 (the inversion)**: a typed instruction set (`assign`, `unop/binop`,
  `call`, `branch`, `suspend`, `resume`, `complete`, `throw`) over sub-state
  basic blocks; states become resume-tagged block groups; all three
  lowerings (framed, worker, sync) build the same IR; **emission becomes a
  printer** that re-folds single-use pure temps for readability — folding is
  a display decision, analysis never loses structure. The goto/switch and
  `auto&&`-jump constraints move into the printer where they belong.
  Ownership/escape/read-before-write (memory.md Tier 0) land on this.

## Invariants (hold at every milestone)

- Splitting never changes evaluation order or evaluates anything the source
  would not (left-deep, both-sides-unconditional nodes only).
- Folded is always correct; split is analysis precision. A position may
  only be *added* to the split set with a soundness argument (this file).
- `-Os` output is byte-comparable before/after splitting changes (the
  optimizer folds temps back); the boot gate and size-compare enforce this
  in practice.
