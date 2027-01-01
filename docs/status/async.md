# Async, the kernel and workers

*Last checked against the code: 28 December 2026.*

C# `async` methods are the tasks of minuteOS 2. The transpiler turns each one into a block of memory for its locals (its frame) and a few plain C++ functions (its states). There is no `Task` object and no .NET runtime on the device. A cooperative kernel, itself written in C#, runs the tasks and sleeps until the next deadline; it is tickless, meaning no periodic timer interrupt drives it. A task waits for time to pass or for a word in memory to change, which is also how an interrupt handler wakes a task. A `[Worker]` method is the escape hatch: it runs on a stack of its own, so it can call code that blocks.

**In short:** the core path works and is booted under QEMU with gcc and clang; timeouts have sharp edges (see the rows on time), user exceptions do not build yet, and preemption and interrupt handlers registered at run time are not built.

```csharp
public async Task TaskB()
{
    bool got = await Async.WaitMask(ref sigAB, ~0u, 1u);   // park until the word reads 1
    await Async.DelayTicks(10000);
    sigBA = 1;                                             // wakes a task waiting on sigBA
}

KernelTask.Run(test, test.TaskB);   // start it as a task
Kernel.Run();                       // run all tasks; returns when none is left
```

The time base is young: read the rows on time under "Known limitations" before relying on a timeout.

## What works

| Capability | State | Notes |
| --- | --- | --- |
| `async Task` and `async Task<T>` methods | 🟢 works | Each becomes a frame from a memory pool plus state functions. Only values that live across an `await` go into the frame. A method that never suspends, or that only ends in one delay, gets no frame at all. |
| `await` in statements, conditions and expressions | 🟢 works | In `if`, `while` and `for`, also as the loop condition, and inside expressions with `&&`, `\|\|`, `?:`, `??` and `??=`. The right side of a short-circuit runs only when C# would run it, and the operands around an `await` run in C#'s order: what comes before it is read before it, the target of a store included. |
| Results | 🟢 works | A method hands back one 32-bit word in registers: a `bool`, a `char`, an enum, an integer of up to 32 bits, or a class reference. |
| Tasks and the scheduler | 🟢 works | `KernelTask.Run(obj, obj.Method)` starts a task, with up to two arguments; the method runs at once until it first suspends. `Kernel.Run()` runs every task and returns when none is left. A task runs until its next `await`. When nothing can run, the kernel asks the platform to sleep until the nearest deadline. |
| Delays and yields in ticks | 🟡 partial | `Async.DelayTicks`, `DelayUntil` and `Yield` run in the boot test, as does a wait with an absolute deadline. An absolute bound on a `Sleep...` form is checked by reading only: the emulation platform's sleep does nothing with it. `DelayTimeout` and the `Sleep...` forms, which keep the task runnable and only limit how long the kernel may sleep, are in no boot test; the run gate runs them on the host. |
| Delays in milliseconds and seconds | 🟡 partial | `DelayMs`, `DelaySec`, `Timeout.Ms`, `Timeout.Sec` and `Task.Delay(ms)` convert with the constant `MONO_FREQUENCY` (1 MHz unless a platform sets it). The emulation platform counts core clocks and does not set it, so there `DelayMs(10)` lasts under a millisecond. The boot test uses ticks only; the run gate runs `DelayMs` and `DelaySec` on the host. |
| Waiting on a word | 🟢 works | `WaitMask` and `WaitMaskNot` take a `ref` to a word, a mask and a value to compare. `AcquireMask` and `AcquireMaskZero` wait for the masked bits and flip them as they succeed. Each can take a `Timeout`. The result is `true` when the condition held and `false` when the time ran out. The run gate runs each beside its C#, on a `static nuint` word. |
| Byte signals | 🟡 partial | `WaitSignal` and `WaitSignalOff` are declared and present in the native headers. No test or sample uses them. |
| Interrupt handlers | 🟢 works | `[Handler(slot)]` static methods become the entries of a generated vector table in flash. A slot used twice, or no reset handler, is a build error. A handler wakes a task by changing a word the task waits on; the kernel checks once more just before it sleeps, so a wake is not lost. |
| `[Init(order)]` | 🟢 works | Static methods from any file are called in ascending order from one generated function, before `Main`. No linker tables are involved. |
| `[Worker]` methods | 🟢 works | Cortex-M only. The body runs straight through on a private stack (1 KB by default); each `await` switches back to the scheduler through an SVC exception. A worker is awaited like any async method. |
| Exceptions | 🟡 partial | Not usable yet: a program that declares an `[Exception]` class does not build, because the kernel headers lack what the emitted declaration needs. The lowering is there and pinned by tests: `throw new X(value)` in an async method becomes a result that travels up through the awaits, and an await whose callee cannot throw carries no check. Only the kernel's own `GcExhausted` (see [gc.md](gc.md)) has run, in the boot test. |
| The hand-written C++ underneath | 🟢 works | Small and fixed. In the kernel: `abi.h` and `async.h` (how a result comes back in two registers, the record that links a frame to its caller, `Timeout`, the memory pools) and the collector's `gc.h`. In `cortex-m`: `worker.h`, with the worker's context switch in assembly. |

The kernel is 756 bytes of code for a Cortex-M3 with gcc, optimised for size, including 84 bytes of time base for the emulation platform and 84 for the collector's hook. The number is recorded in [`../gc.md`](../gc.md) ("Measured") and tracked in commit messages.

## Known limitations

"Refused" means the transpiler stops with an error that names the place.

| What you will hit | What happens | What to do instead |
| --- | --- | --- |
| `try`, `catch`, `finally`, `using` | 🛑 Refused. An exception cannot be caught. The one that exists, `GcExhausted`, ends its task, and nothing is logged. | Return a status value. Watch for a task's completion yourself. |
| `await` inside `foreach` or `switch`; in a `for` initializer or incrementor; in the receiver of a synchronous call; as an argument of another awaited call. A `ref` local used on both sides of an `await` | 🛑 Refused. | Await into a local first. Use `for` or `if` where a `foreach` or `switch` would hold the `await`. |
| A call to an `async` method, a delay or a wait that is not awaited: `F();`, `_ = F();`, `Task t = F(); ... await t;`, a task passed as an argument or kept in a local, a field, a parameter or a property, `Task.WhenAll`; `async void`; `KernelTask.Run` given anything but a method of the object it starts; awaiting a method from a .NET library | 🛑 Refused. A task is not an object: only a direct `await` of a transpiled method, a delay or a wait is accepted, or returning the call from a method that is not `async`. | Await the call. Start independent work with `KernelTask.Run` and signal completion through a word. |
| A result wider than one word: `long`, `float`, `double`, a struct, a string, an array, a bare generic `T`; returning a derived class where the method declares its base | 🛑 Refused. | Hand the value back in an object the caller passes. |
| An array field that is reassigned while a task waits to store into it (`cells[i] = await F()`) | The store goes to the new array, where C# stores into the old one: the field is read after the await, which is free and right for one that never changes. The index and any pointer on the way are read before. | Keep such a field `readonly`, or take the array into a local first. |
| An `async` instance method of a struct | 🛑 Refused. C# runs it on a copy it keeps; a frame would hold the address of a struct that may be gone when it resumes. | Make the method `static` and pass what it needs, or make the type a reference class. |
| A task of a call on a struct or `[ByVal]` local, or given a local by `ref` or `out` or a view of one, that is returned instead of awaited; such a call awaited on a temporary or given a `stackalloc` | 🛑 Refused. The callee keeps the address of what it was given until it ends, which is after the local is gone. Awaited in an `async` method, the locals are kept in the frame. | Await it in the method that holds the object; or keep the object in a field or a static. |
| A pointer or a view into a `[ByVal]` local or parameter of the method, evaluated ahead of an await in the same expression (`var q = x.it; Peek(q, await F())`) | 🛑 Refused. It would wait in a frame slot that keeps nothing of the local alive. A store or a call through an inline member itself (`x.it.v = await F()`) is fine. | Await into a local first. |
| `KernelTask.Run(F(), F().Method)`: an object of a spawn that is not a name (`this`, a local, a parameter, a field) | 🛑 Refused. C# would reach it twice, the emitted spawn once. | Name the object in a local first. |
| No preemption | A task or a worker that does not `await` holds up every other task. | Keep steps short. Put `await Async.Yield()` in long loops. |
| Time is a 32-bit tick count | It wraps: after 71.6 minutes at the default 1 MHz, and after about 5.7 minutes on the emulation platform. A relative timeout can span at most half of that, and an absolute one (`DelayUntil`, `Timeout.Absolute`) a quarter: an instant 2^30 ticks or more ahead reads as already past, and one more than 2^30 behind reads as ahead. The millisecond and second conversions can overflow without an error. | Do not time long periods with it. |
| A timeout computed as zero | Zero encodes "no timeout", so `Timeout.Ticks(n)`, `Ms(n)` or `Sec(n)` with `n` zero makes a wait that never times out. A constant zero is refused at build time; a computed one cannot be. A zero *delay* is harmless: `DelayTicks(0)` returns on the next scheduler pass, and so does `DelayTimeout(Timeout.Infinite)`. | Test for zero before you build the timeout. For a wait with no timeout write `Timeout.Infinite`. |
| A task member of an interface with a body of its own | 🛑 Refused: an interface has no implementation file for its frame. | Give the body to a base class. |
| Awaiting an interface's task member in a program that has an `[Owned]` slot | 🛑 Refused: a call through an interface may reach what a slot holds. | Await through a class pointer. |
| A generic method that returns a task (`Task G<T>(T a)`) | 🛑 Refused: its frame and states would be templates. | Give the type parameter to the class, whose `async` methods work, or write the method once per type. |
| `KernelTask.Run` in a source file that has no `async` method | The C++ does not compile: `_drTaskRun` is not declared, because the generated file lacks an include. | Start tasks from a class that has an `async` method, as the boot sample does. |
| A relative delay or timeout continues from the task's last deadline | After a delay or a timed-out wait, the next `DelayTicks`, and the next timeout of a wait, count from that deadline and not from the call. Periods do not drift; but a task that then computes for a while can see its next wait time out at once. One case is a recorded debt: a task whose first run inside `KernelTask.Run` stopped on a sleep or a collection counts from that moment. | For "from now" the API is `DelayUntil(Platform.Mono() + ticks)` or `Timeout.Absolute`. |
| The heap runs out | Frames, tasks and worker stacks come from pools that grow from one heap and never give memory back to it. When the heap is used up, the allocator hangs in a loop. | Size the heap for the largest number of live frames. |
| Worker restrictions | All workers share one stack size (`MINUTE_WORKER_STACK`) and have no stack guard. A worker cannot hold or allocate `[Collected]` objects, and cannot receive an `[Owned]` object. A `[Worker]` method must be `async`; one that is not is refused. | Do that part in an ordinary async method that awaits the worker. |

## Not there yet

| Item | Notes |
| --- | --- |
| User exception types that run | The transpiler emits declarations that no kernel header defines yet. The release of owned objects on an exception path has therefore never run either. A task that dies of an exception is not logged (1.x logged it). |
| Waiting for several things at once, completion callbacks, pre-sleep callbacks, statistics | In the 1.x kernel; not ported. |
| Interrupt handlers registered at run time | Planned as a vector table in RAM with a small assembly trampoline, as in 1.x. Needed when a driver claims its interrupt at run time, or when interrupts must keep working while flash is erased. |
| Preemption of workers, a stack size per worker, a stack guard | Recorded as still open. Forced time slices are planned on PendSV. |
| A build-time check for overflowing `Timeout` conversions | `Timeout.Ms` and `Sec` of a constant too large for the tick count are to be refused. Decided, not built. |
| Sleep on real hardware | The emulation platform's `Sleep` does nothing. A hardware port supplies the wake-up timer; see [hardware.md](hardware.md). |

## How it is checked

- **`dotnet test`**: 2090 transpiler tests and 221 build-driver tests pass. The async lowering is pinned as exact emitted text in `tests/MinuteOS.Transpiler.Tests/TranspilerTests.cs`: frames, frameless methods, awaits in conditions and expressions, waits and timeouts, task start, workers, throw checks, and most of the refusals above.
- **Boot gate**, `eng/check-boot.sh`: builds `samples/boot` with gcc and with clang and boots each image under QEMU. It must print `RESULT:PASS`. The kernel test starts 20 tasks, which start three more. It requires 16 checks and 20 completions. The checks for this page are: delay length against the clock, a zero delay, mask waits between two tasks, a wake from the SysTick handler, awaits as `while` and `for` conditions with timeouts, a four-await expression with short-circuit, a worker, and results passed through an `await`. One task is a single delay and nothing else; it sets no check, but the kernel returns only once it has ended. Another awaits methods that suspend without a frame of their own: a wait returned from a block, a forwarder that ends in a delay or in a framed method, and a virtual method whose override has a frame where the base has none, and the reverse. The emulated clock starts one timer period short of the 32-bit wrap, so the test runs in the upper half of the tick range; one wait holds a deadline across the wrap.
- **Renode**: the same script boots the image on Renode when `RENODE` is set.
- **CI** runs both: one job builds and tests, one boots the gcc and the clang image and fails if either is missing.
- **Size**: `eng/size-compare.sh` reports the kernel's code size next to the 1.x kernel's. It needs a 1.x checkout (`LIB=<path>`) and skips without one.
- The `Reference*.cpp` files in [`../async-lowering/`](../async-lowering/README.md) were validated against the 1.x kernel. They are history, not part of today's gates.

## Read more

- [`../design.md`](../design.md): the founding narrative: startup, `[Init]`, `[Handler]`, the kernel, and how states are emitted.
- [`../async-lowering/README.md`](../async-lowering/README.md): the lowering. Read "The current contract" first; the rest records the 1.x-era steps that led there.
- [`../async-lowering/direct-resume.md`](../async-lowering/direct-resume.md): historical: how a suspended method is resumed directly.
- [`../workers.md`](../workers.md): workers. Read the status paragraph first; the sections below it are the original sketch.
- [`../abi-review.md`](../abi-review.md): the native headers under the kernel, item by item, and the settled time encoding.
- [`../tac-ir.md`](../tac-ir.md), "The folded residue": the recorded gaps in evaluation order across an `await`.
- [`../../components/kernel/Kernel.cs`](../../components/kernel/Kernel.cs): the scheduler, about 340 lines of C#.
- [transpiler.md](transpiler.md) for the dialect, [memory.md](memory.md) for ownership, [gc.md](gc.md) for the collector, [io.md](io.md) for pipes, [hardware.md](hardware.md) for platforms.
