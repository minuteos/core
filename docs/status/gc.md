# The garbage collector

*Last checked against the code: 25 December 2026.*

minuteOS 2 normally frees memory without a collector: the transpiler finds one owner for each object at build time (see [memory.md](memory.md)). Some objects have no single owner, for example nodes that point at each other. For those, a class can opt in with `[Collected]`. Its instances then live in a small memory region of their own (the arena) and are reclaimed by a mark-and-sweep collector that runs inside the scheduler. The collector is precise: it knows exactly which words are references, from tables the transpiler emits, and never guesses.

**In short:** the collector is wired end to end and passes its host test and the boot test on gcc and clang; it is small and strict, with a fixed 2 KB arena and firm rules about where a collected reference may be kept.

```csharp
[Collected]
public class GcNode { public GcNode? next; public uint v; public GcNode(uint v) { this.v = v; } }

// inside an async method
GcNode? a = new GcNode(1);   // may park the task while a collection runs
GcNode? b = new GcNode(2);
a.next = b;
b.next = a;                  // a cycle: reclaimed once nothing reaches it
```

## What works

| Capability | State | Notes |
| --- | --- | --- |
| Opt-in per class | works | Put `[Collected]` on a class. Its instances may be shared freely and may form cycles; a cycle that nothing reaches is reclaimed. A collected class may derive from another collected class. Every other class keeps build-time ownership. |
| Allocation with plain `new` | works | `new C(args)` in the body of an `async` method. It takes a recycled block or fresh arena space. If the arena is full, the task is parked, the scheduler collects, and the allocation is tried again. |
| Exact roots, no stack scanning | works | The collector starts from static fields and from the locals and parameters of async methods that are alive across a suspension, and follows the fields of collected objects. The transpiler emits a table for each. |
| Collection in the scheduler, interrupts enabled | works | A collection runs only when every task is parked, and never masks interrupts. Objects never move. A handler may read collected objects, and write their non-reference fields, while one runs. |
| Fixed stack use | works | Marking uses a 16-entry stack inside the collector. A graph too wide for it is finished by rescanning the arena, never by using more stack. Only the host test, built with a 1-entry stack, runs the rescan. |
| Running out of memory | works | If a full collection still leaves no room, the allocating task receives the kernel exception `GcExhausted`, which ends that task. Every other task runs on. |
| No code when unused | works | A program with no `[Collected]` class links no collector code and no tables. Three costs remain: 84 bytes in the kernel for the call into the collector, one word per async frame reserved for it, and the 2 KB of RAM the linker script sets aside for the arena in every image. |

What it costs when used, measured in the boot image ([`../gc.md`](../gc.md), "Measured"): 790 bytes of code with clang, 758 with gcc; 81 bytes of static RAM; a 4-byte header on each collected object.

## Known limitations

"Refused" means the transpiler stops with an error that names the place and the rule.

| What you will hit | What happens | What to do instead |
| --- | --- | --- |
| `new C()` anywhere but an async method's own body: in a synchronous method, a constructor, a field initializer, a lambda, a local function or a `[Worker]` method. Also with an awaited argument, as an argument of an awaited call, or with an object initializer | Refused. The allocation may suspend the task, so it is legal only where a suspension is. | Allocate in an async method, into a local, and pass the reference on. |
| A collected reference kept where the collector cannot see it: a field of a class that is not collected, an auto-property of any class, an `[Owned]` field or parameter, an array, a span, a generic type argument (including `Task<C?>` as a return type), a local of a `[Worker]`. Turning it into `object`, a raw pointer or a native value is refused too | Refused. | Keep it in a static field, in a local or parameter, or in a field of another collected object. |
| A collected class that holds a reference to a class that is not collected, or inherits from one (or the other way round). `[Collected]` on a struct or a static class. The type written as `C` and not `C?`, or as `var` | Refused. Fields of plain value types such as integers are fine; a `string` or an array field is refused. | Make the referenced class `[Collected]` too. Spell every collected reference `C?`. |
| Code an interrupt handler can reach that stores a collected reference (even `null`), allocates one, or calls through a delegate, a function pointer or an interface | Refused, in any program that has collected types. The message shows the call path from the handler. | Let the handler set a word. A task waits on that word and does the store. |
| An object larger than 116 bytes | The generated C++ does not compile: a `static_assert` names the class. | Split the object. |
| The arena is 2 KB, set in the shared linker script. A freed block is reused only for objects of the same rounded size | When live objects fill the arena, the allocating task is ended by `GcExhausted`. Nothing can catch it, and nothing is logged. | Keep few collected objects alive at once. Watch for the task's missing completion. |
| `new` of a collected type is a suspension point, though no `await` is written | Other tasks may run before the object exists, and the allocation can take as long as a collection. | Do not rely on shared state staying the same across such a `new`. Keep it out of time-critical paths. |
| A task whose very first run, inside `KernelTask.Run`, stopped on a full arena, and which then calls `DelayTicks` | The delay counts from when the task was parked, not from the call. This is a recorded debt. | `DelayUntil(Platform.Mono() + ticks)`, which has a limitation of its own; see [async.md](async.md). |

## Not there yet

| Item | Notes |
| --- | --- |
| Objects above 116 bytes | The size classes are fixed. The design record leaves larger objects out until a real case needs them. |
| Arrays and containers of collected references | None may hold one today. Collection types are to be designed together with the standard library. |
| Interrupt handlers registered at run time | The interrupt rule starts from the `[Handler]` methods known at build time, which is every handler today. Handlers registered at run time will have to join it. |
| A report when a task dies | A task ended by `GcExhausted` leaves no trace. minuteOS 1.x logged this; version 2 has no log yet. |

## How it is checked

- **Host test**, [`../gc/test_host.cpp`](../gc/test_host.cpp): 10 numbered checks. It compiles the kernel's own `gc.h` unchanged with the host `g++`. It covers live lists, garbage, block reuse, shared objects, an unreachable cycle, exhaustion, and graphs deeper and wider than the mark stack. It passes with the default stack and with `-DGC_MARK_STACK=1`. It is run by hand; CI does not run it.
- **`CollectedTests.cs`**: 39 test cases. Most of the rules above are pinned by their error messages; the emitted tables, frame maps and allocation code are pinned as exact text.
- **`InterruptFenceTests.cs`**: 16 test cases for the interrupt rule.
- **Boot test** (`samples/boot/KernelTest.cs`, run by `eng/check-boot.sh` under QEMU, on gcc and clang), three checks:
  - `TaskGc` keeps one list through a static field and one through its own locals, while a child drops 200 two-node cycles through an arena that holds 128 such nodes. Both lists must survive, and at least 3 collections must have run.
  - `Spawned` hits the full arena during its first run inside `KernelTask.Run`.
  - `Hog` keeps every node it allocates and must be ended by `GcExhausted` before it reaches 128 nodes. After that the arena must serve another task again.
- **Size**: the per-function table in [`../gc.md`](../gc.md) is taken from the linked boot images.

## Read more

- [`../gc.md`](../gc.md): the design record: why a collector is cheap on this kernel, the rules, the measurements, the open items.
- [`../memory.md`](../memory.md), "Tier 2": why shared objects get a collector and not reference counts.
- [`../dialect.md`](../dialect.md): the `[Collected]` and `[Handler]` rows of the attribute table.
- [`../../components/kernel/native/minuteos/gc.h`](../../components/kernel/native/minuteos/gc.h): the collector itself, about 300 lines.
- [memory.md](memory.md): the status of build-time ownership, the default for every other object.
- [async.md](async.md): tasks, suspension and the scheduler the collector runs in.
