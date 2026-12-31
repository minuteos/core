# Async lowering design

How the transpiler will lower C# `async`/`await` into minuteOS coroutines —
emitting a hand-written frame state machine instead of expanding the
`async()`/`await()` macros. This doc records the validated ABI contract and the
staged plan. `Reference1.LoweredAsync.cpp` is the **validated** reference.

## Why not the macros

The macros are general: they carry the `next/next2` continuation dance, the
`contAfter` binding, and runtime destructor selection because a human can't tell
the compiler what each call site knows. g++ does not always fold that away. A
transpiler has full semantic context, so it can emit a flat, specialized state
machine and auto-pick the `once`/`lite`/sync specializations the macros expose
as hand-annotations.

This is **not** C++20 coroutines — no `<coroutine>`, no promise type, no
`co_await`. It is the standard async-state-machine transform emitted as plain
C++ that targets minuteOS's existing scheduler ABI.

## The current contract (v2 — dissolved frames)

The shipped emission (`CppImplementationGenerator` + `minuteos/abi.h`/`async.h`
+ the C# kernel). Frames are **opaque**: no `AsyncFrame`, no `AsyncSpec` — the
kernel's only view of an activation is the TCB.

- A resumable state is `async_res_t sN(void* frame, async_res_t in)`
  (`_drState`); every generated state function and every task-level resume
  target has this shape. `in` delivers the incoming result — a child's
  completion value/exception or a wait outcome — in registers (`TCB.res`
  carries it across the trampoline and wait wakes).
- An async method is `async_res_t M(_drState __ret, void* __retf, args...)`:
  the caller's resume state + frame ride the call as its **linkage** (a return
  address). The method allocates its frame (`_drEnter(MemPoolGet<F>(), __ret,
  __retf)` — the pool is statically known at every site), seeds the `_DrLink`
  record at its head ({ret, retf, suspended} — the only glue<->emitter
  convention), and runs state 0.
- Completion frees the frame and delivers the result **in registers**: by
  plain return while the caller is on the stack, else `_drComplete/_drPropagate`
  trampoline the task to the linkage target (`AsyncResult::Continue`, result in
  `TCB.res`). Suspension registers the resume state via `_drSuspend(&sN, frame,
  wait)`; transitions are tail calls forwarding `in`.
- **A task is no object.** The call is the activation, and it needs a
  linkage: a call that yields a task is accepted only as the operand of an
  `await` or as what a method that is not `async` returns (a forward).
  Anywhere else — a statement, a local, an argument — it is refused
  (`AsyncClassifier.ValidateTasks`), and so are an `async` instance method
  of a struct, whose frame would outlive the struct it points at, and
  `async void`, which yields nothing to await. Nothing holds a task
  either: a local, field, parameter,
  property or operator whose type is a task or contains one (an array, a type
  argument; a delegate that returns one holds none) is refused where it is
  declared, and so is any other expression of such a type that is neither
  awaited nor forwarded. `KernelTask.Run` takes the method, not a call, and
  that method is one of the object it is given - an instance method named
  through that object, or a static one of its type: the emitted spawn calls
  it on that object. It reaches the object once, where C# reaches it for
  itself and again for an instance method of it, so the object of one is
  a name - `this`, a local, a parameter, a field - and anything else is
  refused.
- **Whoever returns a suspension has registered the task's resume.** A method
  with no frame registers its call linkage, `_drSuspend(__ret, __retf, wait)`:
  a tail suspend, a forwarded intrinsic, a forwarded wait. The last registers
  even when the wait completes inline, which is harmless: a resume is read
  only after a suspension. So an await of a transpiled callee never registers
  — it cannot know which body ran (a virtual call, a forwarder with two ends)
  — and a task's root, whose linkage is `{_Terminate, tcb}`, needs no awaiter.
  A frame registers its own state only where nothing transpiled stands
  between it and the scheduler: an intrinsic, a native wait, a collected
  allocation. After a `Sleep` the scheduler re-runs
  the resume with the task's last result, so a resume reads `in` for what its
  suspension delivers and no more; the exception check after a transpiled
  await is sound because a task that was delivered an exception does not live
  on (nothing catches one).
- The wait family (`WaitMask` &co) is **frameless**: the subscription (word,
  mask/expect, mode bits, raw timeout) goes straight into the TCB at prepare
  time, and the outcome comes back through `in`.
- `async_res_t` packs `{ intptr_t value; AsyncResult type; }` in registers.
  `type == Complete` means done; sleep/delay/wait types suspend; `type < 0` is
  an exception.
- Exception propagation is pay-per-use: a whole-program can-throw closure
  (`ThrowAnalyzer` - seeded by `throw` statements, propagated over the
  await/forward graph, conservative for dynamic dispatch) decides per await
  site whether the callee can ever deliver an exception result; throw-free
  awaits emit no `IsException` checks at all.
- A frame, its states and its entry are written for one method of one class.
  A generic class's type parameters reach them, as the class is a template;
  a generic method that returns a task is refused, as each would have to be
  a template of its own (open).

## The 1.x scheduler ABI (historical — the seed's starting point)

From 1.x `kernel/async.h` + `Scheduler.cpp`; the sections below and the
`Reference*.cpp` archives are written against it. Retained as the validation
record — none of the frame-header machinery survives in v2.

- An async function was `async_res_t fn(AsyncFrame** __pCallee, args...)`.
- Every frame began with the `AsyncFrame` header — the
  `{children,callee}`/`waitResult` union, then `cont`, then `spec` — and the
  scheduler indexed those offsets directly.
- `_async_prolog(pCallee, spec)` allocated from `spec->pool`;
  `_async_epilog(res, pCallee)` freed the frame.

## The lowering (validated — Reference #1)

Per async function the transpiler emits:

1. A frame struct: `AsyncFrame __async;` first, then `int state;`, then the
   **arguments**, then the hoisted **locals**.
2. A `static const AsyncSpec` with `MemPoolGet<Frame>()`, `sizeof(Frame)`,
   `start = nullptr` (unused — we dispatch on `state`), `exit = &_async_epilog`.
3. A **first-call entry** `fn(AsyncFrame**, args...)`: detects first call
   (`*pCallee == nullptr`), runs `_async_prolog`, copies args into the frame on
   first call only, then dispatches `switch (state)`.
4. A **resume entry** `fn__resume(AsyncFrame**)`: prolog + dispatch, **no args** —
   used by a lowered parent to resume this function without re-evaluating
   argument expressions.
5. Body: each suspension point is a state; `await Foo(a,b)` becomes "call
   `Foo(&callee, a, b)` first time / `Foo__resume(&callee)` on resume, propagate
   its wait up via `_async_wait_or_rethrow` if not Complete"; `return e` becomes
   `_async_epilog(_ASYNC_RES(e, Complete), pCallee)`.

Locals and loop counters live in the frame; **parameters live in the frame too**
(copied on first call), which both removes argument re-evaluation on resume and
makes parameters survive suspensions.

### What Reference #1 proves (runs in the kernel `sanity` suite, all green)

- **10** lowered leaf is step-for-step identical to the macro (`async_res_t`
  sequence, frame allocation, teardown/slot-null).
- **11** lowered parent+child match the macro across descent → suspend → resume →
  completion.
- **12** the macro re-evaluates an await argument on resume (2×); the lowered form
  binds args exactly once (first entry 1×, resume entry 1×).
- **13** a **macro** task awaits the **lowered** parent under the real
  `Scheduler` and completes correctly — interop + integration, **zero scheduler
  changes**.

Reference #1 uses the existing re-walk resume model (the scheduler re-calls the
top fn, each level re-enters its child). It needs no minuteOS change and is the
shape a lowered function must always present at a native interop boundary.

## Built into the generator (direct resumption)

`CppImplementationGenerator` emits the **direct-resume** lowering (Reference #2,
below) — no macros, args evaluated once for any caller. Per async method it
produces three pieces:

1. A frame struct (file-local): `AsyncFrame __async;` first, then `AsyncFrame*
   __caller;` and `bool __suspended;` (the completion trampoline reads both), then
   — for an instance method — `Class* __self;` (so the static step thunk can
   recover the object), then the framed parameters and locals. State lives in the
   `AsyncFrame.cont` slot, so it costs no word of its own.
2. A `static const AsyncSpec` with `MemPoolGet<Frame>()`, `sizeof(Frame)`,
   `start = nullptr`, `exit = &_async_epilog`, and the 5th field `resume =
   &Class::_M_step` — the marker that tells a completing child this parent is
   transpiled.
3. The **public entry** `async_res_t M(AsyncFrame& __caller, args...)` (allocates
   and seeds the frame, snapshots used parameters, runs the body from state 0), a
   **body** `_M_body(AsyncFrame*, int __state)` (the `for(;;) switch(__state)`
   state machine), and a static **step** `_M_step(AsyncFrame*)` thunk installed as
   the spec's resume. Body and step are members so the body reaches instance
   members and the step recovers `__self`.

Per await site the body branches on whether the callee is **transpiled** (defined
in source) or **native** (imported from a reference assembly):

- transpiled child → bound via `AsyncFrame&` (`contAfter == true`, `next2`), so
  arguments are evaluated once; on suspend just propagate the wait (the child is
  the leaf), on resume read the result from `waitResult`.
- native child → `AsyncFrame**` ABI, re-called on resume; this frame is the leaf,
  so it registers its resume via `_drSuspend`.

`return e` becomes `_drComplete(&f.__async, f.__caller, f.__suspended, e)`.

Verbatim transpiler output compiles and runs under the real scheduler in the
kernel `sanity` suite: `Reference7.GeneratedDirectResume.cpp` drives the generated
shape from a native task — test 33 (a transpiled-child chain, no suspension) and
test 34 (the native-await pattern suspending and resuming a native caller). The
older `Reference1b`/`Reference2`/`Reference3` are frozen snapshots of the previous
single-entry lowering and are retained only for history.

**Supported now:** awaits at statement level (`x = await F(a);`, `await F(a);`,
`return await F(a);`) anywhere in the body, including inside `if`/`else`,
`while`, and `for` — control flow is lowered to a state CFG (below).

**Not yet:** `foreach`, `do`/`switch`/`try`, and awaits inside a
condition/sub-expression (e.g. `while (await F())` or `x + await F()`). The
generator **fails loudly** (`TranspileException`) on these rather than emit
wrong code.

## Control-flow lowering (CFG -> states)

Control flow containing awaits is lowered to a flat state machine. Each state is
a `case` in `for(;;) switch(__state)`; control flow becomes state transitions
(`__state = N; continue;`). Await-free control flow stays ordinary C++ within a
single state (so only code that actually crosses a suspension is decomposed).

The walk runs twice. Pass 1 allocates states and records, per variable, the set
of states that reference it. **A variable referenced in >= 2 states must be
framed** — it cannot live in a single `case` scope; one confined to a single
state stays a plain C++ local. (This is the exact, simple liveness rule for the
case-per-state shape; it subsumes the data-flow analysis and correctly frames
loop counters and await-argument temporaries.) Every local that what an
awaited call holds until it ends lies in - a `ref` argument, a receiver
held by value, what a view it is given leads to (`byref.md`, views;
`Views.Kept`) - counts as referenced in the state the call resumes in.
Pass 2 emits with framing known.

Parameters are treated as locals **assigned in state 0**: a parameter read in any
other state is framed and snapshotted once (`f.p = p;` in state 0), so its value
is stable across suspensions regardless of whether the caller re-supplies it; a
parameter used only in state 0 stays a bare parameter with no frame slot. This is
both a correctness fix (C# parameters hold their value across an `await`, even
when the caller's argument expression is non-constant) and the natural way to
keep single-state parameters out of the frame.

Example — `for (int i = 0; i < 4; i++) { int s = await F(i); total += s; }`
becomes states: init -> header(`if (f.i < 4)`) -> body(await, suspend/resume) ->
accumulate -> increment(`f.i++`) -> back to header; with `i`, `total`, `s` all
framed because each is referenced across states.

## Frame size

Frames come from a `MemPool`, so every word counts. Two measures:

1. **State in the `cont` slot (done).** The scheduler treats `AsyncFrame.cont`
   as opaque, so the generated state machine stores its integer state there
   instead of adding a `__state` field — one word saved per frame. `spec.start
   == nullptr` encodes the initial state 0; the entry reads the state from the
   prolog result (`(int)(intptr_t)__pr.u.cont`), a synchronous advance updates a
   local, and a suspension persists the resume state to `f.__async.cont`.

2. **Liveness-driven frame allocation (done).** Only variables whose value must
   survive a suspension are framed; a variable born and consumed within one state
   stays a plain C++ local, and a parameter used only before the first await
   stays a bare parameter. The "does it cross a suspension" question is answered
   by Roslyn's `SemanticModel.AnalyzeDataFlow` — `DataFlowsIn` over the region
   after an await is exactly the written-before / read-after set. A no-await
   async therefore gets an empty frame (just the `AsyncFrame` header). Example:
   `Measure(int a) { int x = await F(a); await G(x); return x; }` frames only
   `x` — `a` is used only before the first await, so it stays a parameter.

3. **Slot coloring (done).** Same-typed framed variables whose live ranges never
   overlap share one frame slot. After a dry emit pass builds the state machine, the
   CFG (successor edges + per-state reads/writes) is recovered from it, backward
   liveness is solved to a fixpoint, and an interference graph is greedily colored;
   the frame is then re-emitted with the assigned slot names. Interference is
   conservative — two variables conflict if simultaneously live at a state boundary
   *or* both referenced within one (multi-statement) state — so it never merges
   variables that overlap, at the cost of missing a few merges. A use of an
   alias - a `ref` local, a view, a pointer - is a use of the by-value
   locals it leads into (`Views.Named`), for framing and for coloring: they
   are in the frame where it is used, and their slots are theirs while it
   is. Only a local is such an alias: a pointer or a view that leads into
   a by-value local or parameter is not evaluated ahead of an await into a
   frame slot, but refused.
   Example: in
   `x = await R(a); u = x+1; y = await R(u); return y+2`, `a` (used only for the
   first await) and `y` (born at the second) never overlap and share a slot
   (`_a_y`). Validated against the scheduler (Reference10).

4. **Frameless specialization (done).** A method that needs no persistent state
   allocates no frame at all — the automatic equivalent of the hand-picked
   `once`/sync macro variants. Two shapes qualify (`AsyncClassifier`):
   - **no-suspend** — no reachable await: run synchronously, `return
     _ASYNC_RES(v, Complete)` inline;
   - **tail suspend** — a single suspend-intrinsic await as the whole last
     statement (a void `await Delay(...);`): `return _drSuspend(__ret, __retf,
     _ASYNC_RES(arg, Kind))`, the linkage as the resume — no frame needed
     because nothing runs after the suspension.
   - **forward** — a method *not* marked `async` that returns a `Task` (a thin
     forwarder, e.g. `Task<int> Read(int r) => ReadImpl(r);`): it gets the async
     ABI and forwards frameless, passing its caller frame straight through
     (`return ReadImpl(__caller, r);`). The child links directly to the original
     caller, so a suspending child trampolines past the forwarder. `Task.FromResult(v)`
     / `Task.CompletedTask` become `_ASYNC_RES(v, Complete)`. Branching/multi-statement
     forwarders work too (each `return` forwards). Validated against the scheduler
     (Reference9).

     Forwarding to a **native** async child (one from a reference assembly, which
     needs a callee slot) can't be frameless, so such a forwarder is **framed**: its
     `return NativeChild(args)` is lowered exactly like `return await NativeChild(args)`
     - the validated framed native-await path.

   `PeriodicWakeup::Next` lowers to exactly the frameless form the hand-written
   `async_once` produces, and passes the original's sanity test with no pool
   allocation. A frameless method emits no frame struct, no `_body`/`_step`, and no
   `MemPool` include — just the entry.

## Reference #2 (validated): direct resumption

This **supersedes** the single-entry lowering above. Transpiled functions present
the `async_res_t F(AsyncFrame& caller, args...)` signature, so a caller binds them
with `contAfter == true` and resumes via `next2` — **args evaluated once,
universally**, including native macro callers. F owns its frame, registers its
resume on the task when it suspends (so the scheduler resumes it directly), and on
completion trampolines to its parent via a new `AsyncResult::Continue`.

The full validated contract — the leaf rule, the completion trampoline, the
`spec->resume` marker, and the scheduler delta — is in `direct-resume.md`. It is
proven by kernel `sanity` tests 30/31/32 (`Reference6.DirectResume.prototype.cpp`):
native↔transpiled args-once, a deep pure-transpiled chain (O(1) direct resume),
and a native-sandwiched chain (re-walk fallback). The runtime delta is additive
and backward-compatible: native code never emits `Continue`, and native specs
zero-init the new `resume` field to null, so all prior sanity tests still pass.

Interop (there is a large native async codebase):

- transpiled ↔ transpiled: direct O(1) parent resume via `spec->resume`.
- transpiled awaiting native child: that frame is the leaf; it registers the resume
  and re-calls the native child on wake (Reference #1 shape at the call site).
- native awaiting transpiled child: the `AsyncFrame&`/`next2` binding gives
  args-once; on completion the child reaches the native parent via the saved top
  (`task.drReturn`) re-walk — cheap, because intervening transpiled awaits are
  `next2` (skipped, never re-called).

## Reproducing the validation

The references are kernel sanity tests. To run them against real minuteOS on host:

1. Fetch `minuteos/lib`, place it as `lib/` under a project root.
2. Apply the runtime delta from [`runtime/`](../../runtime) (the direct-resume
   patch + `kernel/async_transpiled.h`).
3. Project `Makefile`: `TARGETS = host` / `COMPONENTS = kernel` / `include lib/Base.mk`.
4. Drop the `Reference*.cpp` files from this directory into
   `lib/targets/all/kernel/tests/sanity/`.
5. `make test TEST_COMPONENTS=kernel TEST_SUITES=sanity` (needs `g++`).

All sanity tests must pass - the original native ones (proving the delta is
non-breaking) plus the generated-code checks: the historical single-entry
references (10-24), direct resumption (30-32), verbatim generator output
(33-34), suspend intrinsics (35), frameless forwarders (36), slot coloring (37),
and async_once interop (38-39).
