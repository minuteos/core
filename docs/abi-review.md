# ABI review — `os/native/minuteos/abi.h` is provisional

The seed ships the spike's ABI floor verbatim because it is emulator-proven
and keeps the boot gate green. It is **not** the final ABI. Reviewed items and
their verdicts:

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

2. **Frame pools → transpiler-managed.** The pools exist to be a super-fast
   allocator for the (varying but statically known) frame sizes. The transpiler
   knows every frame size in the whole program and can lay out the pools
   itself, choosing pool sizes by heuristics (overridable where the developer
   knows better).

   *Interim step DONE:* the fixed 8-items-per-frame-type arenas are gone. The
   floor now pools by **size class** exactly like v1 — allocation sizes round
   up to `MEMPOOL_GRANULARITY` (`#ifndef`-overridable, default
   `4*sizeof(intptr_t)`), one shared pool per rounded size — and pools grow on
   demand from a shared watermark over the linker-provided
   `__heap_start`/`__heap_end` region. Only the granularity is configurable
   for now; transpiler-chosen layout/sizing remains the end state.

3. **No pre-clearing of pool memory.** Zeroing frames on allocation wastes
   cycles in most cases and has repeatedly bred code that silently relied on
   zeroed state (and it contradicts the dialect rule that fields are
   uninitialized unless explicitly initialized). Instead, the emitter's
   liveness analysis must guarantee no frame slot is read before it is
   written.

4. ~~**Wait state → TCB.**~~ **DONE.** The whole task waits for external
   stimuli, not the single frame — so the wait subscription (watched word,
   mask/expect, mode bits, raw timeout) is stashed straight into the current
   TCB by wait preparation (`_drPrepareWait*` → `Kernel::_StashWait`), instead
   of staging through frame fields the scheduler copied out and cleared one
   step later. The frame union keeps only `{children, callee}` and
   `waitResult` (the await result delivery channel, read by emitted code);
   `_abiWaitPtr`/`_abiWaitTimeout`/`_abiClearWaitPtr` are gone, and the
   scheduler's capture path no longer decodes type bits or fixes up
   byte-signal alignment — both happen at prepare time.

   The agreed end state beyond this (feeds items 2/3): retire `AsyncSpec`
   entirely — `start`/`exit`/`frameSize` are dead 1.x shape compat, `resume`
   is switch-mode-only, `pool` is statically known at every call site once
   pools are transpiler-managed, and the root sentinel can be an address
   comparison against the TCB's root frame. `AsyncFrame` then dissolves into
   transpiler-laid-out frame slots (the union is just hand-done slot
   coloring), leaving the TCB — already authored in C# — as the only
   kernel-visible activation type.

## Settled (by design, documented here so they don't get re-litigated)

- **`mono_t` is uint32, enforced.** At the canonical 32768 Hz RTC-crystal
  rate the counter wraps at ~36.4 h and a single timeout spans up to ~18.2 h
  (31 bits after Timeout's absolute/relative tag bit); even at a
  hypothetical-extreme 1 MHz that's still ~71.6 min / ~35.8 min. Nothing on an
  MCU should ride mono time longer — such designs must use a different
  mechanism. The wraparound figures belong in user-facing docs as a notice.

- **`Timeout` encoding stays.** One register-passable word; 0 = infinite,
  ≤ `MONO_SIGNED_MAX` = relative ticks, else absolute with the top bit as tag;
  constexpr, branch-cheap, wrap-correct. Its known edges get *compile-time
  guards in the transpiler* instead of an encoding change:
  - literal `Ticks(0)` aliases `Infinite` — reject/warn at transpile time,
    flow-warn on computed-zero paths;
  - `Seconds`/`Milliseconds` unit conversion can overflow `mono_t` silently —
    constant-fold and reject overflowing literals.
