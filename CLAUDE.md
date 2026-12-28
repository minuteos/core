# minuteOS 2 — working conventions

## Commits

- Conventional commits: `type(scope): summary`. Types in use: `feat`, `fix`,
  `refactor`, `docs`, `test`, `chore`. Scope names the area (`tac`,
  `transpiler`, `kernel`, `abi`, `driver`, `cli`). Imperative, lower-case
  summary.
- The body explains WHY the change exists — the problem or design pressure —
  not a narration of the diff. Reference the governing design doc
  (`docs/*.md`) where one applies.
- Anything touching the transpiler or emitted code ends the body with a
  `Verified:` paragraph listing actual gate results (test count, boot result,
  kernel bytes).
- One commit per logical unit. Review fixes amend the commit; don't stack.

## Verification gates

Run all of these before committing transpiler/emission changes:

1. `dotnet test` — all suites. The shapes gate in it (`docs/shapes.md`)
   compiles what the transpiler emits and the run gate (`docs/runs.md`) runs
   it beside the C#, so it needs a host GNU `g++` (`CXX` names another binary
   of it).
2. `eng/check-boot.sh` — QEMU boot `RESULT:PASS` on every installed toolchain
   (gcc `arm-none-eabi-` and/or clang/LLVM; both build the same `-nostdlib`
   image through mn).
3. Host g++ `-fsyntax-only` over a transpiled `components samples/boot` tree
   (same include set as check-boot).
4. `CHECK_REFS=1` transpile of the same tree — the ref self-validation
   harness must not throw.
5. `LIB=<v1 checkout> eng/size-compare.sh` — kernel text is tracked in commit
   messages; pure splitting changes must be `-Os` byte-comparable
   (`docs/tac-ir.md` invariants), and any size shift needs an explanation,
   not a shrug.
6. mn e2e: `mn new` scratch project + the `samples/boot` payload
   (components `kernel` and `io`) + `qemu-lm3s6965` target with a qemu
   Run step → `RESULT:PASS`.

## Design records

`docs/*.md` are contracts, not commentary. A change to lowering, emission or
analysis updates the governing doc in the same commit; coverage gaps are
recorded there as debts (see `docs/tac-ir.md` "folded residue"), never left
implicit.

## Code

- Comments state WHY or a contract, never what the next line does.
- Fail loud: an unsupported construct throws `TranspileException` with the
  source location — silently commenting out emits code that compiles and
  misbehaves.
- Code is a liability: the smallest honest change, no speculative layers.
- Emitted-text behavior is pinned by exact-string assertions in
  `tests/MinuteOS.Transpiler.Tests`; new emission behavior ships with a test
  that would catch its regression.
- A shape you compile to see what it does becomes a row in
  `tests/MinuteOS.Transpiler.Tests/Shapes` (`docs/shapes.md`): pinned text can
  still fail to compile. One that does not compile is recorded there as a
  `gap`, never only in prose.
- A shape you run to see what it does becomes a row in
  `tests/MinuteOS.Transpiler.Tests/Runs` (`docs/runs.md`): what compiles can
  still do something else than the C#. One that does is recorded there as
  `differs`.
