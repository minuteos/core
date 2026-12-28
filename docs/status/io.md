# Byte streams: the pipe and the byte ring

*Last checked against the code: 25 December 2026.*

The `io` component moves bytes. A `Pipe` carries them from a writing task to a reading task: the reader waits for bytes, the writer waits for room, and both work on the bytes in place. It is the pipe of minuteOS 1.x, ported to C#. A `ByteRing` carries bytes between an interrupt handler and a task, because a handler may not allocate or free a pipe's memory. Two small steps pump a ring into a pipe or out of one, so a driver is a handler, a ring and a short loop.

**In short:** both run in the boot test on gcc and clang; the pipe is small (128 bytes) and offers part of what the 1.x pipe did: the calls that a sample of 1.x drivers actually makes.

```csharp
PipeReader r = new PipeReader(Pipes.socket);
while (await r.Require(1) != 0)                 // 0: the pipe is closed and empty
{
    ReadOnlySpan<byte> bytes = r.Readable();    // in place, up to the end of a segment
    Use(bytes);
    r.Advance((uint)bytes.Length);
}
```

The first driver built on this, an STM32 USART, lives in the separate [`minuteos/pal`](https://github.com/minuteos/pal) repository.

## What works

| Capability | State | Notes |
| --- | --- | --- |
| A pipe between tasks | 🟢 works | A `Pipe` is either a `static readonly` object that tasks share, or a local that is released at the end of its scope. Each side uses a small holder: `PipeWriter` or `PipeReader`. |
| Reading | 🟢 works | `await Require(n)` waits until `n` bytes can be read and returns how many can. `Readable()` gives them in place as a span; `Advance(n)` consumes them. Also `Available`, `Position` and `AdvanceTo`. |
| Reading with a time limit | 🟢 works | `Require(n, timeout)` gives up when nothing has changed for that long, and returns what is there. |
| Parsing helpers | 🟢 works | `Peek(offset)`, `Matches("text", offset)`, and `RequireUntil(byte)`, which waits for a terminator and returns the length up to and including it. |
| Writing | 🟢 works | `await Room()` waits while the pipe is full. `Writable()` gives free space as a span; `Commit(n)` publishes it. `await Write("text")` writes ASCII text. |
| Closing | 🟢 works | `Close()` wakes a waiting reader. After it, `Room()` and `Write` return `false`, `Require` returns what is left, and `IsCompleted` turns true once that is read. |
| Pipe to pipe | 🟢 works | `MoveTo(writer, count)` copies up to `count` bytes into another pipe, waiting for room there. |
| Memory that follows the data | 🟢 works | A pipe holds up to 128 bytes in four 32-byte segments. A segment is taken from the memory pool when the writer needs it and given back when the reader has passed it. A pipe that was read empty holds none. |
| Bytes between a handler and a task | 🟢 works | `ByteRing` is a 32-byte ring. One side only calls `Put`, the other only `Take`. `await ring.DrainTo(writer)` moves received bytes into a pipe; `await ring.FillFrom(reader)` moves bytes to send out of one. A driver's task is a loop around one of these steps. |
| `Order.Barrier()` | 🟢 works | In the `base` component. The compiler moves nothing across it. The ring uses it so that a byte is stored before its count says so. |
| An interrupt at any instruction, without masking | 🟡 partial | This is the ring's design: each count has one writer, and the barrier fixes the order. The automated test runs the handler only between pump steps. An interrupt inside `Put` or `Take` was tried once by hand, under QEMU's debugger. |

## Known limitations

"Refused" means the transpiler stops with an error that names the place.

| What you will hit | What happens | What to do instead |
| --- | --- | --- |
| A pipe holds 128 bytes, a ring 32. Both sizes are constants in the source | A writer waits in `Room()` until the reader advances. `Require(n)` with `n` above 128 is not caught: the reader waits for bytes that cannot fit while the writer waits for room, and both hang. `RequireUntil` returns 0 when a full pipe holds no terminator. | Never require more than 128 bytes; read in pieces. On a 0 from `RequireUntil` with a full pipe, consume or drop what is there. |
| A span covers one segment only | `Readable()` and `Writable()` can return fewer bytes than `Require` counted, and never more than 32. | Loop: take a span, use it, `Advance` or `Commit`, take the next. |
| A span kept across an `await`, or used after `Advance` | 🛑 Refused at build time: the segment may be gone. | Call `Readable()` again. |
| Time limits | Only `Require` takes one, and it measures time without a change, not total time. It counts from the task's last deadline, not from the call; see [async.md](async.md). It reports by the returned count, not by an exception. `RequireUntil`, `MoveTo`, `Write` and `Room` wait without limit. | Compare the returned count with what you asked for. |
| `Peek(offset)`, `Commit(n)` and the ring's `Take()` do not check | `Peek` trusts that the caller has required that many bytes, `Commit` that `Writable()` gave that much room. `Take()` on an empty ring returns a stale byte and corrupts the count. | Call `Require` first. Commit no more than the span you were given. Test `Count` before `Take`. |
| The memory pool runs out | The writer does not wait for memory. When the heap is used up, the allocator hangs. | Size the heap for the pipes that can be full at the same time. |
| Where a holder may live | A `PipeReader` or `PipeWriter` only borrows its pipe. It can be a local, or a member of an object when the pipe is static. It cannot be handed to a longer-lived object. | Build a holder in each task from the static pipe. |
| Taking room in a pipe, or advancing it, from an interrupt handler | 🛑 Refused: both allocate or free a segment, which a handler may not do. | Use a `ByteRing` and a pump step. |
| `Put` on a full ring | Returns `false`; the byte is dropped. | Check `Count` in the handler, as the boot test's handler does, or count the drops. |
| `Room()` on a pipe that is full when it is closed | It goes on waiting until the reader advances, and only then returns `false`. | Keep the reader running until `IsCompleted`. |
| A pump waiting on a silent line | `DrainTo` sees that its pipe was closed only when another byte arrives, so the task cannot be stopped until then. | None yet. |

## Not there yet

| Item | Notes |
| --- | --- |
| The rest of the 1.x surface | Formatted writes (they wait for a formatting layer), `Empty`, the writer's read-back from a position, `LengthUntil`, `CopyTo`, the 1.x names `Allocate` and `GetBuffer`, and time limits on `RequireUntil`, `MoveTo` and `Write`. |
| Passing data between pipes without a copy | 1.x shares segments between pipes by reference count. Not ported: `MoveTo` copies. |
| Lending pipe memory to a handler or to DMA | 1.x hands out a pointer into the pipe. Recorded as owed for DMA; a handler copies through the ring today. |
| Larger or growing pipes | A linked list of segments and a general queue type are proposed and will be built only when something needs them. |
| A writer that waits for memory | 1.x parks the writer until the pool has a block. |
| Stopping a pump on a silent line | Recorded as owed. |
| Timeouts and aborts as exceptions | The kernel has no user exception type yet; see [async.md](async.md). |

## How it is checked

- **Boot test** (`samples/boot/KernelTest.cs`, run by `eng/check-boot.sh` under QEMU, on gcc and clang), three checks:
  - Pipe: a writer task sends 200 bytes to a reader task and every byte is compared. The reader parks on the empty pipe until the close wakes it. Two more rounds show that the pool does not grow, and that a second pipe fills its whole ring from the segments a first one gave back.
  - Wire: two receive loops taken from 1.x drivers (a GSM modem and a Bluetooth module), reduced to what they ask of a pipe: prompts, lines, an idle timeout, a line longer than the pipe, and 300 bytes moved into a second pipe.
  - Loop: a UART looped back. A handler for an interrupt raised from software moves bytes from one ring to another, and two pump tasks connect the rings to pipes; 170 bytes are compared.
- The design records name the faults that were put in to see the boot fail: a wrong expected byte, no throttle, a close that wakes nobody, a reader that does not release its segments.
- There are no unit tests of the pipe or the ring in `dotnet test`. The build-time rules they rest on are tested there: 198 cases in `SlotTests.cs` and 93 in `ViewTests.cs`.
- Not covered by any automated test: an interrupt that lands inside `Put` or `Take` (see the `partial` row).

## Read more

- [`../handoff.md`](../handoff.md): how a pipe can give up a segment and take a new one. "Measured" says what 1.x drivers call; "Sequence" says what is shipped and what is owed; "What it leaves open" lists the rest.
- [`../byref.md`](../byref.md), step 5 ("Dogfood") and step 6 ("Views"): the pipe as the acceptance test for classes by reference, and spans as views.
- [`../../components/io/Pipe.cs`](../../components/io/Pipe.cs) and [`../../components/io/ByteRing.cs`](../../components/io/ByteRing.cs): the source, about 300 lines together.
- [memory.md](memory.md): ownership and borrowing, the rules behind the holders and the spans.
- [async.md](async.md): tasks, waits and interrupt handlers.
- [hardware.md](hardware.md): platforms, and where chip support lives.
