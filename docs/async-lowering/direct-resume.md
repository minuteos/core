# Direct resumption (Reference #2 — validated)

The args-once goal, achieved **universally** (native callers included), by
changing how a transpiled function is *called and resumed* rather than emitting a
second entry. Validated against a minimally-modified host scheduler:
`Reference6.DirectResume.prototype.cpp` → kernel `sanity` tests **30/31/32**, all
green.

## The idea

A transpiled async function presents the `async_once`-style signature
`async_res_t F(AsyncFrame& caller, args...)`. Because the first parameter is
`AsyncFrame&`, `__async_binding`'s `operator AsyncFrame&()` fires, setting
`contAfter == true`. In the `await` macro that selects the **`next2`**
continuation: on resume the caller checks the result and **never re-calls F** —
so F's arguments are evaluated exactly once, for *any* caller (transpiled or a
native macro caller). This is the whole win, and it rides the existing macro.

Unlike `async_once`, F owns a real frame and is independently resumable:

- **First call:** F allocates its own frame from its pool, records the caller
  frame pointer, and runs to its first suspension.
- **Suspend:** see the leaf rule below — the *leaf* transpiled frame registers
  its own resume on the task (`task->fn = GetDelegate(frame, &_frameResume)`) and
  captures the "return to top" resume once; intermediate transpiled frames just
  propagate the wait. The scheduler then resumes the leaf **directly** on wake —
  no top-down re-walk.
- **Complete:** F writes its result into the caller frame's `waitResult` (where
  the macro's `next2` reads it), frees its own frame, and either returns inline
  `Complete` (if it never suspended) or trampolines to its parent and returns
  `AsyncResult::Continue`.

## The leaf rule (the correction the deep chain surfaced)

Only the frame awaiting a **native** child is the real suspension leaf. It alone
registers the task resume. A frame awaiting a **transpiled** child must *just
propagate the wait* (`return wait;`) without touching the task — the child has
already registered itself as the leaf, and on completion the chain trampolines
back up through each transpiled parent via the `spec->resume` marker.

If every frame in the descent registered itself, the **outermost** frame would
win (it unwinds last) and the scheduler would wake the wrong frame, reading an
unwritten `waitResult`. This was exactly the test-31 failure (`result == 1`).

The generator knows callee nativeness from the semantic model, so it emits the
right suspend form per await site:

- await **native** child → on non-`Complete`: `state = N; return _drSuspend(self, wait);`
- await **transpiled** child → on non-`Complete`: `state = N; return wait;`

## Completion trampoline

When a transpiled frame completes after having suspended, `_drComplete`:

1. writes the result into `parent->waitResult` (`{ result, Complete }`),
2. frees its own frame via `self->spec->pool->Free(self)`,
3. inspects `parent->spec->resume`:
   - **non-null** (parent is transpiled) → `task->fn = GetDelegate(parent, &_frameResume)` — **O(1) direct parent resume**,
   - **null** (parent is native, or the top) → `task->fn = task.drReturn` — restore the saved top and re-walk,
4. returns `AsyncResult::Continue`, which makes the scheduler re-invoke the (now
   repointed) task fn immediately.

Each transpiled parent, when re-invoked, reads its child's result from its own
`waitResult` (it bound the child via `next2`, so it does not re-call), advances,
and trampolines again — so a pure-transpiled chain unwinds O(1) per level and a
native boundary is crossed exactly once via the saved top.

## The `spec->resume` marker (how a parent's kind is known)

A completing frame must know whether its parent is transpiled (direct resume) or
native (re-walk). The marker lives in `AsyncSpec` as a **5th field**
`async_res_t (*resume)(AsyncFrame*)`:

- Transpiled specs set it to the frame's step function.
- Native specs are built by `async_def` as a 4-field aggregate initializer, so
  the appended 5th field is **zero-initialized to null automatically** — no macro
  change, no per-frame cost, header offsets unchanged.

This sidesteps the open question from the earlier prototype (where to place a
per-frame "is transpiled" marker): it is per-*spec*, not per-frame, and native
code initializes it correctly for free.

## Scheduler delta (additive, backward-compatible)

1. `AsyncResult::Continue = 0x18` (new enum value, `async.h`).
2. `AsyncSpec` gains a 5th field `async_res_t (*resume)(AsyncFrame*)` (null for
   native specs via aggregate zero-init).
3. The active-loop call becomes a re-call loop:
   `do { res.p = task->fn(&task->top); } while (res.u.type == Continue);`
   Native code never returns `Continue`, so existing tasks are unaffected
   (verified: all prior sanity tests still pass).
4. `Task` hooks: `_SetResume` / `_GetResume` (repoint/read the resume fn) and a
   `drReturn` / `drReturnSet` pair holding the "return to top" resume captured the
   first time anything in the task suspends. Real integration would expose these
   as proper API rather than `_`-prefixed hooks.

## Runtime helpers a transpiled unit emits/links

Three small, generic helpers (shared across all transpiled functions, emitted
once per translation unit or into a support header):

- `_frameResume(AsyncFrame* f, AsyncFrame**)` → `f->spec->resume(f)` — type-erased
  resume dispatched through the spec.
- `_drSuspend(self, wait)` → captures `task.drReturn` once, sets
  `task->fn = GetDelegate(self, &_frameResume)`, returns `wait`. Called only at a
  **native-child** await on suspend.
- `_drComplete(self, parent, suspended, result)` → the completion trampoline above.

## What the prototype proves

- **30** native task → native `TopC` → transpiled `C` → native `Leaf` (sleeps):
  `result == 6` and `g_topArgEvals == 1` — args-once across a native caller
  through a real suspend/resume.
- **31** deep pure-transpiled `A→B→C→Leaf`: `result == 8` via O(1) direct parent
  resume (the `spec->resume` trampoline), proving the leaf rule.
- **32** native-sandwiched `TopN→MidN→Inner→Leaf`: `result == 8` via the re-walk
  fallback through the native mid-frame (`task.drReturn`).
