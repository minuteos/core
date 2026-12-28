# Hardware and platform support

*Last checked against the code: 25 December 2026.*

minuteOS 2 is written for ARM Cortex-M microcontrollers. The `core` repository
holds the architecture support (startup, the vector table, the system timer,
the interrupt controller) and one emulated machine. Code that knows a chip
vendor or a part, meaning register definitions and drivers, lives in a second
package, [`pal`](https://github.com/minuteos/pal).

**In short:** everything runs on emulators today, a Cortex-M3 board in QEMU and
a model of an STM32L476 (Cortex-M4) in Renode; no document in either repository
records a run on a physical chip.

## What works

| Capability | State | Notes |
|---|---|---|
| Cortex-M startup written in C# | 🟢 works | Vector table, reset handler, the copy of initialised data and the zeroing of the rest. No assembly or C++ startup file is linked. Checked on every CI run. |
| Linking without a C library | 🟢 works | Images link with `-nostdlib`. The `cs-libc` component, written in the C# dialect, supplies the `memcpy`-style helpers a compiler calls on its own. Works with gcc and clang. |
| `cortex-m3` and `cortex-m4` targets | 🟢 works | Compiler flags for the two cores. The Cortex-M4 target sets no FPU flags, so code is soft-float. Nothing in `core` builds for Cortex-M4; `pal`'s Renode check does. |
| `qemu-lm3s6965` machine (in `core`) | 🟢 works | QEMU's `lm3s6965evb` board, a Cortex-M3 with 256 KB flash and 64 KB RAM. CI boots the sample on it with gcc and with clang. A machine is a `target.yaml` plus a `link.ld` that names FLASH and RAM. |
| Boot sample on Renode (in `core`) | 🟢 works | An optional part of `eng/check-boot.sh` (`RENODE=<path>`): the same image runs on a Renode Cortex-M4 model and the script reads four result variables out of RAM. Not part of `core`'s CI. |
| Emulation platform (`platform-emu`) | 🟢 works | The component that gives the kernel its clock and its sleep call. Time comes from the SysTick timer. Sleep returns at once. Meant for QEMU and Renode only. |
| System timer and interrupt controller | 🟢 works | `core` defines the SysTick registers and the calls that enable or pend an external interrupt. A handler is a C# method marked `[Handler]`; see [`async.md`](async.md). |
| `stm32l4` target and `renode-stm32l476` machine (in `pal`) | 🟢 works | A project adds `packages: [pal]` and a `sources:` entry to get them. The machine has 1 MB flash and 96 KB RAM and uses `platform-emu` for its clock. Its Renode model has a CPU, an interrupt controller, memory and USART2. |
| STM32L4 USART registers (`hw-stm32l4`, in `pal`) | 🟢 works | Generated C# for the USART block: 11 registers, 115 fields, five instances with their interrupt numbers. Against ST's header for the STM32L476, 97 fields match exactly; the other 18 are named or split differently, and none sits at a different place. |
| Register generator (`hw/generate.sh`, in `pal`) | 🟡 partial | Writes register blocks in C# from the vendor's SVD file, an XML description of a chip's registers, fetched at a pinned revision and checked by hash. Nine more blocks were generated and checked by hand; only the USART is checked in. The generator has no automated test. |
| SVD layouts the generator cannot write exactly | 🛑 refused | Register arrays, clusters, registers that share an offset, derived registers or fields, and a few more. It stops with a message, because a block at the wrong offsets is worse than none. |
| STM32 USART driver (`stm32-usart`, in `pal`) | 🟡 partial | A serial port between two pipes (byte streams, see [`io.md`](io.md)): an interrupt handler and one task per direction. 8 data bits, no parity, 1 stop bit only. Its echo test passes on Renode with gcc and clang. Line timing, the baud-rate divider and the chip's own overrun flag are unmeasured. |

## Known limitations

| What you will hit | What happens | What to do instead |
|---|---|---|
| Running on a real chip | Nothing here has been run on one. The only platform component is the emulation one: its sleep does nothing, so the idle kernel spins. | Use the QEMU or the Renode machine. A port needs its own platform component with `Mono`, `PreSleep` and `Sleep`. |
| Clocks and pins | There is no clock-control (RCC) or GPIO component. The USART driver leaves both to its caller. Renode asks for neither, so the check does not notice. | On a real board the application would have to set them up itself. |
| Any chip other than the STM32L476 | `pal` has one family target and one machine. The QEMU used here (8.2) has no STM32L4 machine, so `pal` uses Renode. | Add a machine target with its own `link.ld`, and register blocks through `hw/generate.sh`. |
| Trusting the USART check | Renode's USART model queues whatever it is fed, never raises an overrun, is never busy sending and ignores the divider. The check shows that bytes move through the handler and the tasks, and that a full 32-byte receive ring drops bytes and counts them. | Treat line timing, overrun handling and back-pressure as untested. |
| Floating point on Cortex-M4 | The target sets no FPU flags. | Stay soft-float. |
| Errors in a vendor's SVD file | The file can differ from the chip. One known case: `RCC.ICSCR.HSITRIM` is 7 bits in the file and 5 on the STM32L476. There is no way to patch a file yet. | Check a generated field against the vendor's header or datasheet before relying on it. |
| `docs/hardware-support.md` | It records an earlier experiment that bound ST's own C headers (`[Peripheral]`, register field views, `tools/hwgen`). No driver is built on it. | Use `pal`'s generated blocks. |

## Not there yet

| Item | Notes |
|---|---|
| A platform component for a real chip | Time from the chip's own clock, and sleep with a wake-up timer. A check that a target supplies one at all is deferred too; see [`build.md`](build.md). |
| Clock (RCC) and GPIO components | Listed as owed in `pal`. |
| Generator: patches for SVD errors, an automated test | Both owed. There is no patch format yet. |
| Clock-enable bits tied to their peripheral, and DMA request numbers | An SVD file does not carry them in usable form. |
| USART: other frame formats, DMA, stopping a receiver on a silent line | Owed. |
| `platform-emu` and the QEMU machine in `pal` | They still live in `core`. `pal`'s README says they "have yet to move". |

## How it is checked

- `core` CI, job `boot`: installs `gcc-arm-none-eabi`, `qemu-system-arm`, `clang`, `lld` and `llvm`, runs `eng/check-boot.sh`, and fails unless it prints an `OK` line for gcc and one for clang.
- Before the sample prints `RESULT:PASS` it has checked that initialised data arrived in RAM, that the rest reads zero, that three init steps ran in order, and that the kernel test set all 16 of its result bits and counted 19 finished tasks.
- QEMU runs with `-icount`, so emulated time follows executed instructions and not the speed of the host.
- The Renode part of `eng/check-boot.sh` runs only when `RENODE` is set. `core`'s CI does not set it.
- `pal` CI, job `hw`: runs `hw/generate.sh` again and fails if the checked-in register blocks differ from its output.
- `pal` CI, job `usart`: downloads Renode 1.15.3, builds the echo sample for `renode-stm32l476` with gcc and clang, feeds USART2 320 bytes (13 every 2 ms) and then 40 at once, and requires 352 bytes back in order and 8 dropped bytes counted.
- No check runs on physical hardware.

## Read more

- [`../design.md`](../design.md): startup in C#, and the "Verification" section on the two emulators.
- [`../components.md`](../components.md): how targets and components compose.
- [`../hardware-support.md`](../hardware-support.md): the earlier CMSIS-header experiment; its section "Where chip support went" points to `pal`.
- [`build.md`](build.md): building for a target with `mn`.
- [`async.md`](async.md) and [`io.md`](io.md): interrupts and tasks; pipes and the byte ring a driver uses.
- [`minuteos/pal`](https://github.com/minuteos/pal): `README.md`, `docs/hw.md` (the register generator), `docs/drivers.md` (the USART driver and its check).
