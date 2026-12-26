# Workers — stackful segments of async tasks

Status: MVP IMPLEMENTED — `[Worker]` linear lowering (emitter), the Cortex-M
SVC context switch (`components/cortex-m/native/minuteos/worker.h`), stack
pool, and the KernelTest worker gate (QEMU-proven: switch-in, awaits from the
worker stack, register result delivery, timed-wait timeout). Decisions taken:
`[Worker]` attribute lowering (not an Await API); workers are awaitable by
nature (the entry has the standard async ABI - also spawnable through any
async method); real SVC switch under QEMU (no synchronous fallback). One
spelling correction vs the sketch below: `[Worker]` methods are written
`async Task<T>` like any async method (C# requires it for `await`) - the
attribute switches only the lowering, and on a method that is not `async` it
is refused. Still open: preemption slices (PendSV),
per-worker stack sizes, MPU guard.

## What the 1.x worker is

A worker runs **ordinary synchronous code on its own stack**, inside the
cooperative kernel. It exists for the one thing a cooperative scheduler
cannot do: call long-running or third-party blocking code (crypto, FS,
vendor libs) without rewriting it as async.

Mechanism (cortex-m): `await(Worker::Run, fn, args...)` allocates a stack,
seeds a fake exception frame (PC = fn thunk, LR = `WorkerDone`), and
`Task::Switch`es the *awaiting task* to `RunWorker` — the worker **borrows
the caller's task**, it is not a new one. `RunWorker` context-switches in
via `SVC` (PSP + r4-r11/FP callee state below PSP); the worker runs until:

- **`Worker::Yield(res)`** — `svc #0` with an `async_res_t` in r0/r1: the
  handler saves the worker state and returns to the scheduler *with that
  result* — the task then sleeps/waits exactly as if an async method had
  returned it. On task resume, `RunWorker` svc's back in and the worker's
  `Yield` call returns.
- **`Worker::Await(asyncFn, args)`** — the reverse bridge: calls an async
  function from worker context (under a critical section), and if it
  suspends, yields the wait; 1.x then *re-calls* the async fn on resume
  (the re-walk ABI) until Complete, reading `waitResult` for async_once.
- **preemption** — SysTick at a low priority forces `Yield(SleepTicks(0))`
  time slices (`noPreempt` opts out); `PLATFORM_CRITICAL_SECTION` masks it
  around async-world reentry.
- **completion** — falling off the function lands in `WorkerDone` →
  final `svc` → `RunWorker` frees stack + worker and returns the result
  (exceptions ride the same `async_res_t` channel: `Worker::Throw` is just
  `Yield` with a negative type).

Support machinery 1.x needed: `WorkerFnWithArgs` C++ template capture
(std::tuple/apply), `MemPoolAllocDynamic`, weak-symbol synchronous
fallbacks, `WorkerOptions` (stack size/allocator, adjustResult, noPreempt,
trySync).

## Why the dissolved ABI makes this smaller

The v2 rework left exactly the shapes a worker needs:

1. **A resume target is `_drState`: `async_res_t fn(void* frame, async_res_t
   in)`.** The worker's context-switch shim is just another state function
   — `_wkResume(wcb, in)` — registered like any leaf
   (`_SuspendLeaf(&_wkResume, wcb)`). No `AsyncSpec`, no special task kind:
   the wcb (worker control block) is one more opaque "frame".

2. **Results ride registers.** The `in` argument a resumed state receives is
   r0/r1 — and the SVC context switch moves r0/r1 between the handler and
   the worker's stopped frame. **The context switch IS the result
   delivery**: a wait outcome or a child's completion value flows
   scheduler → `_wkResume(wcb, in)` → worker registers, with zero
   staging memory. (1.x needed the frame `waitResult` slot and the
   re-call/re-walk loop; both are gone.)

3. **Await-from-worker composes with the call linkage.** The worker calls a
   transpiled method as `M(&_wkResume, wcb, args)` — its OWN switch shim as
   the return address. If M completes inline, done. If M suspends, M has
   already registered its leaf on the (borrowed) TCB; the worker yields the
   wait, the async chain runs *on the main stack* while the worker stack is
   parked, and M's completion trampolines straight into `_wkResume` with
   the result. The dissolved ABI's linkage-as-argument was built for
   frames; it bridges stacks for free.

4. **The wait family is frameless.** `WaitMask(...)` from worker context
   stashes the subscription into the current TCB — the worker's task —
   and returns the wait; the worker yields it. Immediate matches never
   leave the worker. No worker-specific wait code at all.

5. **Exceptions**: the can-throw closure treats `Worker.Run` as throwing iff
   the worker body (or anything it awaits) can throw — same analysis, and
   the result channel is already uniform.

## The v2-native surface: `await` without a state machine

Workers make a second *lowering* of the same dialect possible: a method
running in worker context has a real stack, so `await` needs **no frame, no
states, no slot coloring** — the stack is the frame:

```csharp
[Worker]
async Task Reindex()                 // async surface, real stack
{
    var k = Crypto.DeriveKey(...);   // plain blocking call - the point
    await Flash.Erase(sector);       // lowers to call + yield, linearly
    if (!await Async.WaitMask(ref rdy, 1u, 1u, Timeout.Ms(50))) return;
}
```

The transpiler already classifies every method; a `[Worker]` method emits
linear C++ where each await is `res = Callee(&_wkResume, wcb, args); if
(suspends) res = _wkYield(res);`. Same source syntax as async methods, a
different (much simpler) lowering — and the whole-program analyzers
(can-throw, later liveness) apply unchanged. This replaces 1.x's
`Worker::Await` reflection-flavored API with the language itself.

`Worker.Run(obj, Method, args...)` call sites are monomorphized by the
emitter (it sees the concrete signature), replacing the
`WorkerFnWithArgs`/std::apply template capture with a generated seed of the
initial stack frame (args land in r0-r3/stack slots directly).

## The native floor residue

Genuinely irreducible asm/machine pieces (→ `components/cortex-m/native/`):

- the SVC start/stop pair (naked, r4-r11 + FP below PSP, PSP<->MSP), the
  `WorkerDone` landing pad, `_wkYield` (svc with res in r0/r1);
- initial stack seeding constants (xPSR thumb bit, frame layout);
- optional MPU stack guard (1.x `CORTEX_WORKER_MPU_STACK_GUARD`).

Everything else — wcb bookkeeping, stack pool, run/complete/free, the
CanAwait check — is C# in the kernel component, behind a platform contract
(`platform-emu` gets the honest fallback: no stack switch → run the body
synchronously at spawn, 1.x's weak-symbol behavior — or we implement the
real switch for armv7m QEMU, which supports SVC/PSP fine; preference:
**real switch under QEMU**, it's the whole point and the gate can prove
context switching works).

Stack allocation: a `WorkerStack` size-class pool (freelist recycling,
heap-backed) with the size as an `#ifndef` define; per-worker sizes and
custom allocators can wait.

## Preemption

Two mechanisms, one policy knob:

- **voluntary**: `await`/`Worker.Yield()` — MVP.
- **forced slices**: any ISR pends the stop path; 1.x used SysTick, but the
  emu platform owns SysTick for mono time. v2 should use **PendSV** (it
  exists for exactly this) pended from whatever tick the platform has;
  wiring it is platform work and ships after the MVP. `noPreempt` stays the
  per-worker escape hatch either way.

## MVP cut

1. wcb + stack pool + SVC switch pair (cortex-m native), `_wkResume` /
   `_wkYield` glue, kernel-side run/complete/free in C#.
2. `[Worker]` method lowering in the emitter (linear awaits) +
   `Worker.Run(obj, Method)` (argless first; monomorphized args next).
3. Gate: KernelTest task awaits `Worker.Run` of a body that (a) computes
   synchronously, (b) awaits a delay, (c) loses a timed mask-wait — proving
   switch-in, yield-through-scheduler, result-in-registers and timeout
   delivery on a real stack. Renode/QEMU both.
4. Not in MVP: preemption slices (PendSV), per-worker stack options, MPU
   guard, `adjustResult` (dead — result already rides one channel),
   `trySync` (revisit if spawn latency ever matters).

## Open questions

1. `[Worker]` attribute-driven lowering (awaits allowed in a sync-shaped
   method) vs an explicit `Worker.Await(...)` API — the former is proposed
   above; it is more emitter work and more dialect, but it makes worker
   code read exactly like async code.
2. Should `Worker.Run` be awaitable only (borrow the caller's task, 1.x
   semantics), spawnable via `KernelTask.Run` composition, or both? 1.x
   composes: `KernelTask.Run(() => await Worker.Run(...))`-equivalent.
3. QEMU target: real SVC switch (preferred) vs synchronous fallback.
