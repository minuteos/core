# Where minuteOS 2 stands

*Last checked against the code: 25 December 2026.*

minuteOS 2 is early. The whole sample image, written in C#, builds with
gcc and with clang and boots under QEMU on every CI run, and under Renode
when that check is run by hand. A first driver runs on a modelled STM32.
Nothing has been run on a real chip yet.

Each page below has the same three tables: what works, the known
limitations, and what is not there yet.

| Effort | In short |
|---|---|
| [The transpiler and the dialect](transpiler.md) | Builds the whole sample image, and that image boots with gcc and clang. The dialect is a deliberate subset of C#, and what the OS itself uses is what is well tested; off that path there are holes, 93 of them on record. |
| [Memory: ownership and the borrow checker](memory.md) | Stack objects, objects embedded in others, single-owner pool objects and the owned slot are built and run in the boot test. Linked structures and collections of owned objects are not built. Null safety is not checked. |
| [The garbage collector](gc.md) | Opt-in per class, wired end to end, and passes its host test and the boot test. Small and strict: a fixed 2 KB arena, and firm rules about where a collected reference may be kept. |
| [Async, the kernel and workers](async.md) | The core path works: tasks, delays, waits on a word, interrupt handlers, workers. Timeouts have sharp edges, and user exceptions do not build yet. Preemption and interrupt handlers registered at run time are not built. |
| [Byte streams](io.md) | The pipe and the byte ring both run in the boot test. The pipe is small (128 bytes) and has the part of the 1.x surface that the sampled drivers call. |
| [The build driver](build.md) | `mn` builds a project for the emulated machines, checked in CI with both toolchains. One defect can delete source files. Flash, debug and trace came with the earlier tool and have unit tests only. |
| [Hardware and platform support](hardware.md) | Everything runs on emulators: a Cortex-M3 board in QEMU and a model of an STM32L476 in Renode. Chip support lives in [`pal`](https://github.com/minuteos/pal). |

## How to read a status page

The tables use three words.

| Word | Meaning |
|---|---|
| `works` | Tested, and used by the test suite or the boot image as described. |
| `partial` | Usable, with holes that the notes name. |
| `planned` | Decided or designed, and not built. |
| `refused` | Deliberately unsupported. The tool stops with an error that names the place, so that nothing wrong is built in silence. |

Two more terms come up often.

- A **gate** is a check that must pass before a change goes in: the
  test suites, and a boot of the sample image under QEMU.
- A **gap** is a known hole of one particular kind: code the transpiler
  accepts whose C++ then fails to compile. Every known gap is a row in a
  test file, so the list cannot go stale
  ([`../shapes.md`](../shapes.md)).

The pages say what was measured and how. Where something was only run
by hand, or only on an emulator, they say so.
