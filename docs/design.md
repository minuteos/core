# minuteOS 2 — the C#-first core

> Design narrative, originally written as the go/no-go record of the
> `minuteos2/` spike in the cs-transpiler repo; paths updated to this repo's
> layout. The claims below are all verified by `eng/check-boot.sh`.

The go/no-go gate for minuteOS 2.0: can the parts everyone assumes must be
native be authored in C#? First answer: **the startup can.** `components/` contains a
complete Cortex-M boot — vector table, reset handler, memory init — plus the
kernel, with the test payload in `samples/boot/`, written in the minute-cs
dialect with **no native .cpp or .S linked**.
`eng/check-boot.sh` transpiles it, links a bare-metal image, and boots it.

## Why startup isn't magical (on Cortex-M)

The hardware does the only privileged step: on reset the core loads SP from
`vector[0]` and jumps to `vector[1]`. `Startup.ResetHandler` therefore begins as
an ordinary function with a valid stack — the `.data` copy and `.bss` zero are
plain pointer loops (GCC recognizes them and emits `memcpy`/`memset`, the same
calls lib-arm's original makes explicitly). It mirrors `lib-arm`
`targets/cortex-m/startup.cpp`: a two-entry flash vector table (minuteOS moves
the real ISR table to RAM later), init memory, run main.

What it took in the dialect:

| piece | expression |
|---|---|
| vector table | `[Used, Section(".isr_vector")] static readonly void*[] Vectors = { StackEnd, (void*)(delegate*<void>)&ResetHandler };` — a non-constexpr static array table declares in-class, defines attributed in the `.cpp` |
| linker symbols | `[CppName("&__data_start"), Include("ld_symbols.h")]` — the address-of expression is the binding; `ld_symbols.h` is lib-arm's existing declaration header for the linker script |
| placement | `[Section("name")]` / `[Used]` / `[Weak]` → `__attribute__((...))` on the **definition** |
| handlers | ordinary static methods; addresses taken with `(delegate*<void>)&Method` |

The native floor that remains: the linker script (`targets/cortex-m/sections.ld`, with a machine's memory in its own `link.ld` — not code),
the vendor/lib-arm headers, and the semihosting test observer (inline-asm
`bkpt`, part of the harness, not the OS).

## Simpler than 1.x by construction: whole-program `[Init]`

minuteOS 1.x's design had to be *writable as reasonable C++* — so decentralized
init uses the only tools separate C++ files have: function-pointer arrays in
magic linker sections (`.rospec.hwinit.fn`), `__hwinit_start..__hwinit_end`
symbol walking, and the `__init_array` loop. The transpiler sees the **whole
program**, so 2.0 needs none of it: any file marks a method `[Init(order)]` and
the generated `os/__init.g.cpp` is just direct, ordered, inlinable calls —

```cpp
extern "C" void minuteos_init()
{
    Board::EarlyInit();   // [Init(-10)]
    Board::MidInit();     // [Init(0)]
    Program::LateInit();  // [Init(10)]
}
```

— no flash tables, no RAM, no indirection, deterministic order, and a build
error (not a silent skip) if a registration is malformed. `Board.cs` +
`Program.cs` exercise it across files; the boot test verifies the sequence ran
in order before `main` (and Renode reads the sequence counter out of modelled
RAM).

## Interrupts without asm: `[Handler]` + the generated vector table

The same whole-program trick, applied to the vector table. 1.x keeps a
two-entry flash table plus a full RAM table dispatched through a naked-asm
IPSR trampoline — because hand-maintaining a complete per-application table in
C++ is miserable. Generated code doesn't care: every `[Handler(slot)]` method
lands *directly* in a generated, complete flash table (`__vectors.g.cpp` —
initial SP, direct entries, default-handler fill, duplicate slots and a
missing reset handler are build errors). The hand-written `Vectors` array is
gone from `Startup.cs`; interrupts dispatch with **no RAM table, no
indirection, and no assembly**.

`Cortex.cs` is the first C#-*defined* register block (not a CMSIS binding):
`SysTickRegs` carries MMIO semantics via `volatile` fields, pinned at the
architectural address. The boot test configures it and **takes 3 SysTick
exceptions in a C#-authored ISR** (`[Handler(Vec.SysTick)]`, a `volatile`
tick counter) before reporting PASS — interrupt handling is now proven in the
dialect on both emulators, which is the last prerequisite for the scheduler.

**The dynamic tier keeps the 1.x trampoline.** Runtime-claimed IRQs (drivers
owning their interrupt as a `{method, instance}` delegate) will *not* use
generated per-IRQ thunks — that would spend ~1KB of flash re-encoding an index
the CPU already provides in IPSR. The 1.x naked trampoline (5 instructions,
~14 bytes, `ldmia {r0, pc}` loading the delegate argument and jumping in one
instruction — unwritable in C++) is the optimal dispatch and is retained
verbatim as the one legitimate assembly resident of the floor.

**Vector table placement is a per-image policy, not an architecture.** The
1.x scheme — an 8-byte flash table (SP + reset), the full table built in RAM
at reset, VTOR → RAM — is load-bearing, not legacy: with the table (and the
critical handlers, see `[Section(".ramfunc")]`) resident in RAM, interrupts
keep working through **flash erases** (OTA, EEPROM emulation), which a
flash-resident table makes impossible — the vector fetch itself would stall
on the busy bank. And a 2 KB first-stage bootloader on a 180-ISR part cannot
afford ~780 B of mostly-default flash table. So the `[Handler]` collection
serves three generated profiles: **bootloader** (table sized to the highest
registered slot — registering only reset yields exactly the 1.x 8-byte
table), **application/1.x** (static `[Handler]` entries become generated
*RAM-table initialization* — pre-placed slots, trampoline defaults, VTOR
moved in reset; lands with the kernel core), and **static** (the full
direct-entry flash table this spike boots with — only for images that never
touch flash at runtime and want the RAM back).

## Verification (`eng/check-boot.sh`)

1. **QEMU** (`lm3s6965evb`, semihosting): the image boots and `main` verifies at
   runtime that the reset handler's work actually happened — `.data` holds its
   value (the ELF loads `.data` at its *flash* address, so the value only
   appears in RAM if the C#-authored copy ran) and `.bss` reads zero, then both
   are mutated to prove they're RAM-backed. Prints `RESULT:PASS`.
   QEMU runs with `-icount shift=6,sleep=off`: emulated time advances with
   executed instructions (64 ns each, against the 80 ns SysTick clock), never
   with host time, so the kernel test's windows are budgets in instructions.
2. **Renode** (`RENODE=<Renode.dll>`, or the portable build's `renode`):
   the same image boots on the modelled Cortex-M and the script reads the
   test variables straight out of modelled RAM (`0xDEADBEF0` at the `.data`
   base, `2` in `.bss`) — no semihosting in the loop. The platform keeps
   QEMU's pace of 1.25 instructions per SysTick clock, which the kernel
   test's windows are budgeted in.

A driver has a gate of its own, `eng/check-usart.sh` (Renode only): the
`samples/usart` echo, built for an STM32L476, runs on Renode's model of one
(`eng/harness/l476.repl`) while the script feeds USART2 and compares what it
sends back - bytes in through the peripheral's interrupt, out through it
again, two pipes between. The model queues what it is fed, never raises
an overrun and ignores the divider: the gate measures the handler's and
the pumps' paths, not a line's timing. The port's clock and pins are its
owner's to switch on: there is no RCC or GPIO component yet, and Renode
asks for neither.

Both builds go through the **mn driver** with the same project; the two
toolchains are peers. The image links `-nostdlib` — no libc, libgcc or startup
objects — and the C#-authored `cs-libc` component (`[ExternC]` mem*/`__aeabi_` —
see `docs/emit-policy.md`) supplies the flat symbols the compiler emits calls
to. `gcc` (the `arm-none-eabi-` GNU toolchain) is the default dialect;
`targets/clang` flips it to stock clang/LLVM (`gcc.dialect: clang`, lld, the
three C++ header shims for an environment with no arm libstdc++). The bare-metal
link model — `-nostdlib`, the libc floor, the entry pinned in the shared linker
script — lives on the `cortex-m` targets and applies to both; only the compiler
binary and clang's self-sufficiency headers differ. `check-boot.sh` runs
whichever toolchains are installed, and the same QEMU/Renode gates apply to each
image.

Deliberately not `-ffreestanding`: the fake libc is libc-semantics-compatible,
so callers keep the builtin optimizations (small mem* calls open up into
loads/stores; the reset handler's copy loops fold into mem*/`__aeabi_` calls) —
only the `[ExternC]` definitions themselves compile with builtins off, so
memset's own loop cannot collapse into a call to memset.

## The kernel: the 1.x scheduler authored in C#

`components/kernel/` is the go/no-go answer: **the minuteOS cooperative tickless
scheduler runs, authored in the dialect**, scheduling real C# `async` methods.
`check-boot.sh` boots it on QEMU and Renode; PASS requires three spawned tasks
to complete — a mono-time-verified `await Async.DelayTicks`, a mask-wait
ping-pong between two tasks, a `WaitMask` resolving `true`, and an
**ISR-driven wake** (a task waiting on a word the SysTick wrap handler
advances). The whole image — boot, kernel, tasks, test — is **2620 B of code** (4216 B with data+bss) at the project's `-O3 -Os`.

The split:

- `components/kernel/native/minuteos/abi.h` — the ABI floor: the `async_res_t`
  register encoding, the `_drState` resumable-state shape and `_DrLink` frame
  linkage record, `Timeout` value semantics, and the size-class frame pools.
  Data shapes only — there is deliberately **no frame type**: generated frames
  are opaque heap activation records laid out entirely by the emitter.
- `components/kernel/native/minuteos/async.h` — the direct-resume runtime the emitted
  async code includes (`--async-include`/`--async-abi-include` transpiler
  options): `_drEnter/_drSuspend/_drComplete/_drPropagate`, the frameless
  `WaitMask` family (the wait subscription goes straight to the TCB), and the
  `_drTaskRun` spawn macro — every behavior a thin forward into the C# kernel.
- `components/kernel/Kernel.cs` — `TCB` + the scheduler, simplified from 1.x's
  shape: **two queues** (a delayed task IS a waiting task without a
  subscription, so delays and waits share the parked queue and one wake scan),
  the direct-resume `Continue` trampoline, one deadline decode (every time
  value is a **raw `Timeout`**, encoded at the await site by the constexpr
  factories — the ms/sec conversions fold at C++ compile time and the
  scheduler knows exactly two result kinds, `Sleep` and `Delay`), 1.x
  deadline-continuation chaining, and mask-wait checks with
  acquire/invert/timeout. Spawning parks the first suspension directly - no
  replay stand-in, no spawn bookkeeping in the TCB. A deliberate 2.0
  simplification: with every
  task root a transpiled method, the native `Delegate<>` machinery has no
  callers — a resume is a plain `{function pointer, frame}` pair, and the TCB
  is the **only kernel-visible activation type**: the scheduler never
  dereferences a frame; results ride registers (`fn(frame, in)`, with `TCB.res`
  carrying them across the completion trampoline and wait wakes).
- `components/cortex-m/native/minuteos/worker.h` — the worker context switch:
  `[Worker]` methods run their bodies **linearly on a private stack** (no
  state machine - the stack is the frame; see `docs/workers.md`), bridged by
  one static SVC handler dispatched on EXC_RETURN (from MSP = start, from
  PSP = yield/complete). The wcb is a `_DrLink`-headed opaque frame; results
  ride r0/r1 through the switch, so the context switch IS the result delivery.
- `components/platform-emu/Platform.cs` — the platform contract (`Mono()`/`PreSleep()`/
  `Sleep()`) for the emulation target: mono time over free-running SysTick
  (24-bit + wrap accumulator in the `[Handler]` ISR), sleep as a spin — the
  same call 1.x's `qemu-arm` platform makes (`PLATFORM_SLEEP()` empty).
  Real-silicon ports implement the same contract over an RTC/LPTIM compare +
  WFE (`stm32-rtc-timing` is the 1.x reference).

One boot-model dividend fell out of debugging: constant-initialized statics
originally needed `.init_array` (which 1.x's reset handler walks and ours
deliberately doesn't) — the pools are constexpr-constructed inline variables
and the heap watermark is an address constant, so the image has **zero dynamic
initializers**. Everything is `.data`/`.bss`; there is no CRT init to run or
miss. The property is enforced, not assumed: the linker script keeps
`.init_array` only to count it and fails the link when it is not empty. (It
was assumed first - a field initializer on a class with a static instance
turns that static's initializer dynamic, and the object silently stayed
zeroed.)

### Size vs 1.x (`eng/size-compare.sh`)

Same compiler, same target (cortex-m3), the project's blessed `-O3 -Os`,
stats/debug compiled out on both sides:

| unit | 1.x C++ | 2.0 C# (transpiled) |
|---|---|---|
| core scheduler loop (`Run` + wake scan + park/deadline) | 794 B | 426 B |
| spawn path | ~70 B (+ inline `_DrSpawn` in app TUs) | 86 B |
| platform (`Mono`/`Start`/wrap ISR) | uncounted (shim) | 76 B |
| **kernel text total** | **1424 B** | **668 B** |

Read as a parity check, not a race: the 2.0 loop is a declared subset (no
pre-sleep callbacks, `WaitMultiple`, ms/sec delay conversions, `onComplete`),
and the 1.x total carries `Reset`/`Switch`/`RunAll` and the native-frame
prolog/epilog machinery that 2.0 deleted by design (every task root is a
transpiled method, so a resume is a `{function pointer, frame}` pair instead
of a `Delegate<>`). Feature-adjusted, the comparable core is ~1050 B vs
~775 B — authoring the kernel in C# costs nothing, and the architectural
deletion is worth a couple hundred bytes.

## Split-state async (the emission)

The emission that makes continuations mean what they say — formerly the
`--split-async-states` experiment, now the only mode (the 1.x-interop
`switch(__state)` lowering is deleted). **Every state is a static member
function of the frame struct** (befriended by the class, so private access
survives) with the uniform `_drState` shape `async_res_t sN(void* frame,
async_res_t in)`, and:

- a resume target is always a **state function pointer** — passed as the call
  linkage when awaiting a child (`Child(&sN, frame, args)`, a return address)
  or registered on the TCB when suspending (`_drSuspend(&sN, frame, wait)`);
- `AsyncFrame`, `AsyncSpec`, the step thunk, and the frame-header result slot
  cease to exist — the incoming result (child completion or wait outcome)
  arrives in registers as the state's `in` argument, riding `TCB.res` across
  the completion trampoline. The value is one word, read as the awaited
  type where it is stored (`f.p = (C*)_ASYNC_RES_VALUE(__in);`), and it
  carries a pointer as it is: a `return` that would convert one (a derived
  class to its base) is refused. So is a value that is not one word of the
  32-bit target: only what the type mapper makes a pointer (`T?` of a class
  or of a class-constrained type parameter, `object`), or a `bool`, `char`,
  enum or integer of at most 32 bits (`nint` and `nuint` included, and
  `int?`, which maps to `int`) is one. A 64-bit or floating value would
  lose bits unseen; a struct, an object by value, an array or a string would
  fail in the C++ compiler; a bare type parameter or a struct bound to a
  native type has a width the transpiler cannot know, so a register view is
  refused too. The check runs where the word is written and read: an async
  method's declared result, the result of an awaited `[AsyncOnce]` native
  (it has no body here), and the value of a `throw`;
- transitions between states are **tail calls** (verified `b.w` in the image —
  loop backedges grow no stack), and GCC re-inlines states where profitable,
  so the split costs almost nothing: the same test sources compile to 1524 B
  (switch) vs 1552 B (split) at `-O3 -Os`;
- the task resume, the frame continuation, and (future) delegate ISR entries
  become the *same* two-word concept: a function and its context;
- and the whole emission is a **well-defined control-flow subset** — every
  resume point is a function entry, never a label inside a half-evaluated
  expression. The 1.x macro DSL's `goto *cont` into statement expressions had
  edge cases that confused GCC and that clang eventually refused outright;
  the generated 2.0 tree **compiles under clang unchanged** (`check-boot.sh`
  runs an armv7m clang syntax pass over every TU when clang is present).

**Compiler comparison** (full image, same sources, both boot & PASS in QEMU):
the driver picks the size flag per dialect (`GccFlags`) — gcc `-Os` (4170 B
text) vs **clang `-Oz` (3874 B, −7%)**. clang's `-Oz` (machine outliner, no
size-increasing loop transforms) is a real win over `-Os`; gcc has no useful
`-Oz`, so it keeps `-Os` (`-O3 -Os` is the historical spelling — the trailing
flag wins). The one flag that matters when mixing with the GNU toolchain is
`-fshort-enums` (arm-none-eabi's EABI default; without it the enum-size ABI
mismatch produces an image that links and then hangs).

**Build profiles.** The split emission's loop safety must not depend on the
optimizer, so every transition carries the backend's **musttail** statement
attribute (`[[clang::musttail, gnu::musttail]]` — one specifier, each
compiler enforces its own namespace and ignores the other's). Verified:
clang compiles every state→state transition to a plain `b` at `-O0`; the
only `bl`s into state functions are the bounded single-hop entry→s0 calls.
gcc enforces from 15 on — older gcc warn-ignores the attribute (the
generated preamble suppresses the noise) and degrades to optimizer-provided
tail calls, so on a pre-15 gcc the practical debug floor is `-Og`, which the
driver uses for `Debug` (`GccFlags`). `-Og` also omits the frame pointer the
worker svc asm needs freed — `-O0` keeps r7 and gcc rejects the asm outright
(`r7 cannot be used`), so `-O0` never was a valid profile here. A gcc-13 `-Og`
image boots and PASSes.

The same change grew the lowering: **awaits as loop/if conditions** now work —
`while (await Async.WaitMask(...))`, `for (...; await X(...); i++)`, including
`!await` — the awaited value is consumed directly as the branch (no temp
slot), and the false arm (e.g. a `Timeout` miss) is the loop exit. The boot
test's `TaskLoop` exercises both loops end-to-end, timeouts included, on QEMU
and Renode.

And the escalation: **general await-expression decomposition**. Any expression
containing awaits — `for (; await x < await y || await z && await q; )` —
lowers to a state sequence: awaits hoist into synthesized frame temps
(`__xN`), await-free operands to the *left* of a later await are hoisted too
(C#'s left-to-right side-effect order survives the suspension), comparisons
and arithmetic combine the temps, and `||`/`&&`/`?:` become branch states so
the right side's awaits run **only when the left doesn't decide**. Works in
statements too (`uint v = await X() + await Y();`, awaited call arguments,
`return` expressions), in both emission modes. The boot test's `TaskExpr`
runs the exact expression above for three rounds with side-effect counters
and requires `xCalls==3, yCalls==3, zCalls==2, qCalls==2` — the short-circuit
skipped `Z`/`Q` in round one and `Q`'s absence in no round, verified at
runtime on both emulators, with every operand a real framed async child
suspending mid-expression.

## What's next on the 2.0 path

The ABI rework per `abi-review.md` (transpiler-emitted target-dependent result
packing, transpiler-managed frame pools), the delegate IRQ tier (the RAM-table
vector profile + the retained 1.x trampoline), `Timeout`-carrying waits
end-to-end, exceptions (`_drThrow` is plumbed but untested), the `mn` build
driver (`build.md`, `components.md`), and then the v2 standard library —
**written fresh in the dialect, not ported from 1.x** — grows in `components/`. The
only asm anticipated anywhere: the IPSR-indexed interrupt trampoline (one
naked function in 1.x lib-arm today).
