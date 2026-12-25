# ABI review — `components/kernel/native/minuteos/abi.h`

The seed shipped the spike's 1.x-derived ABI floor verbatim; the review below
reworked it item by item (each verified against the full gate set). Reviewed
items and their verdicts:

## Rework (open)

1. ~~**`Packed` result encoding → transpiler-emitted, target-dependent.**~~
   **DONE.** `async_res_t` is encoded directly in the floor: one 64-bit scalar
   on 32-bit targets (AAPCS returns fundamental 64-bit types in r0/r1, where a
   composite would go through memory), the plain `{value, type}` struct on
   64-bit hosts (a register pair under SysV/AAPCS64 anyway) - selected by a
   width check, no template machinery. `[Packed]` user-class returns emit a
   self-contained two-word helper (`__minute_packed2`/`__minute_pack2`) in the
   generated header. `minuteos/packed.h` - the last v1 code in the tree - is
   deleted. Verified: QEMU boot green (32-bit branch), host syntax pass
   (64-bit branch), kernel text unchanged at 850 B.

2. ~~**Frame pools → transpiler-managed.**~~ **DONE** (for the heap-backed
   model). The fixed 8-items-per-frame-type arenas are gone: the floor pools
   by **size class** exactly like v1 — allocation sizes round up to
   `MEMPOOL_GRANULARITY` (`#ifndef`-overridable, default
   `4*sizeof(intptr_t)`), one shared pool per rounded size — growing on demand
   from a shared watermark over the linker-provided
   `__heap_start`/`__heap_end` region. With frame dissolution (item 4) the
   pool is **statically known at every alloc/free/throw site**
   (`::MemPoolGet<Frame>()` emitted in place; `AsyncSpec.pool` no longer
   exists). Heuristic per-pool *sizing* only matters for a future fixed-arena
   (no-heap) target profile — deferred until such a target exists.

3. **No pre-clearing of pool memory.** Zeroing frames on allocation wastes
   cycles in most cases and has repeatedly bred code that silently relied on
   zeroed state (and it contradicts the dialect rule that fields are
   uninitialized unless explicitly initialized). `Alloc` has never cleared in
   v2, and results-in-registers (item 5) removed the whole stale-result-slot
   class; frame slots are governed by the emitter's framing + slot-coloring
   liveness. Still open: promoting that analysis to a checked *guarantee* of
   no read-before-write (the memory.md Tier-0 program).

4. ~~**Wait state → TCB.**~~ **DONE.** The whole task waits for external
   stimuli, not the single frame — so the wait subscription (watched word,
   mask/expect, mode bits, raw timeout) is stashed straight into the current
   TCB by wait preparation (`_drPrepareWait*` → `Kernel::_StashWait`), instead
   of staging through frame fields the scheduler copied out and cleared one
   step later. The frame union keeps only `{children, callee}` and
   `waitResult` (the await result delivery channel, read by emitted code);
   `_abiWaitPtr`/`_abiWaitTimeout`/`_abiClearWaitPtr` are gone, and the
   scheduler's capture path no longer decodes type bits or fixes up
   byte-signal alignment — both happen at prepare time. (The waitResult
   delivery channel described here was subsequently dissolved too — item 5.)

5. ~~**Dissolve `AsyncFrame`/`AsyncSpec` entirely.**~~ **DONE.** Frames are
   opaque heap activation records laid out by the emitter; the only shared
   convention is the `_DrLink` linkage record at the head of every frame —
   a return address + saved frame pointer ({ret, retf, suspended}) passed
   into every async call as arguments (`M(_drState __ret, void* __retf,
   args)`). Results ride registers: every state is `async_res_t sN(void*
   frame, async_res_t in)`, the scheduler resumes `fn(arg, res)` with the
   incoming result in `TCB.res` (written by the completion trampoline and
   wait wakes — `_abiSetWaitResult` and the frame result slot are gone).
   `AsyncSpec` is deleted wholesale: `start`/`exit`/`frameSize` were dead 1.x
   shape compat, `resume` served only the (also deleted) switch/debug
   emission, `pool` became site-static, and the root sentinel became the
   `_Terminate` linkage target (no synthetic root frame; the TCB lost
   `root`/`retFn`/`retArg`/`retSet`/`frame`). The 1.x-interop machinery died
   with it: the `AsyncFrame**` native-await path (loudly rejected now), the
   switch-mode emission, `--split-async-states` (split is the only mode),
   `_async_epilog`, and `contptr_t`. The TCB — authored in C# — is the only
   kernel-visible activation type; nothing outside a frame's own generated
   code reads it. Kernel text: 752 B (from 814 pre-dissolution; v1: 1412).
   The switch-mode `-Og` debug fallback died too; in its place every
   transition carries the backend-emitted musttail attribute
   (`[[clang::musttail, gnu::musttail]]`) — enforced by clang (any -O) today
   and by gcc 15+, warn-suppressed and optimizer-dependent on older gcc
   (see design.md build profiles).

## Settled (by design, documented here so they don't get re-litigated)

- **`mono_t` is uint32, enforced.** At the canonical 32768 Hz RTC-crystal
  rate the counter wraps at ~36.4 h and a single timeout spans up to ~18.2 h
  (31 bits after Timeout's absolute/relative tag bit); even at a
  hypothetical-extreme 1 MHz that's still ~71.6 min / ~35.8 min. An
  absolute timeout spans half of that (~9.1 h / ~17.9 min): the tag takes the instant's
  top bit, so the scheduler reads it as a distance from now within 2^30
  ticks either way (`Kernel.FromNow`, 1.x `Timeout::Relative`). Nothing on an
  MCU should ride mono time longer — such designs must use a different
  mechanism. The wraparound figures belong in user-facing docs as a notice.

- **`Timeout` raw is THE time encoding.** The 1.x per-unit
  `Delay*`/`Sleep*` result kinds are collapsed to `Delay` and `Sleep`, both
  carrying a raw `Timeout` encoded at the await site by the constexpr
  factories (`Timeout::Milliseconds(x)` folds at C++ compile time) - the
  scheduler decodes exactly one format, shared with wait timeouts
  (`DeadlineOf`). This also fixed the latent ms/sec-treated-as-ticks bug in
  the seed's Delay branch.

- **`Timeout` encoding stays.** One register-passable word; 0 = infinite,
  ≤ `MONO_SIGNED_MAX` = relative ticks, else absolute with the top bit as tag;
  constexpr, branch-cheap, wrap-correct. Its known edges get *compile-time
  guards in the transpiler* instead of an encoding change:
  - a constant zero given to `Ticks`/`Ms`/`Sec` aliases `Infinite` — refused
    at transpile time (`AsyncClassifier.ValidateTimeouts`). A computed zero is
    not caught; flow analysis for it is not built. A *delay* cannot hang on
    one: `Delay` with raw 0 parks due-now (`Kernel.ParkFor`), as 1.x's
    `DelayTicks(0)` did before the result kinds were collapsed;
  - `Seconds`/`Milliseconds` unit conversion can overflow `mono_t` silently —
    constant-fold and reject overflowing literals.
