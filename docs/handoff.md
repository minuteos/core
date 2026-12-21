# Ownership that changes hands — design study

**Status: proposed.** Nothing here is built. Decision 6 is taken; the
other five are open, each with a recommendation. It is the design pass `byref.md` (step 5,
"a segment the writer allocates and the reader frees") and `memory.md`
("Intrusive collections") left owing.

## The question

Tier 1 gives an object one owner, and the owner is a local, a parameter, or
a field its constructor writes once. Ownership moves through calls only: a
producer returns it, an `[Owned]` parameter takes it. It never moves through
a field. What a container owns, it owns until the container dies.

The 1.x pipe does not fit: its writer allocates a segment and its reader
frees it, both through the pipe, in two tasks. So the question is narrow:
**what is the least that lets a container give up what it owns and take
something new - and what does that break?**

## Measured

### 1. What the 1.x pipe does (`lib/targets/all/io/Pipe.h`, `Pipe.cpp`)

- The segments are an intrusive singly linked list the pipe owns: `rseg` is
  the head, `pwseg` points at the link the next segment goes into.
- The writer allocates from a pool, waiting for memory if it must, and
  links at the tail. The reader, as it advances, unlinks every segment it
  has passed and releases it.
- A span the reader is given points into a segment and is good until the
  reader advances past it.
- A segment is refcounted, so that one pipe can pass data to another
  without copying it (`PipeReferencedSegment`), and it is destroyed through
  a virtual call.

This is the general 1.x shape, not a pipe's: every heap object there is an
intrusive node owned by the container that links it (`byref.md`,
measurement 1).

### 2. What the transpiler says to it today

Seven natural spellings, each refused, by one contract - "an owned field is
written once":

| spelling | refused because |
|---|---|
| `[Owned] Seg? cur;` constructed with `cur = null;` | the source must be a fresh `new` or an owned call |
| `cur = new Seg();` in a method | written outside its one constructor assignment |
| `Seg s = cur; cur = new Seg(); return s;` in a producer | an owned member returns a fresh `new` or an owned call |
| `void Put([Owned] Seg s) { cur = s; }` | written outside its one constructor assignment |
| `Box([Owned] Seg s) { cur = s; }` | the source must be a fresh `new` or an owned call |
| `class Node { [Owned] Node next; }` | closes an ownership cycle |
| a native queue stub with `Push([Owned] Seg)` | an owned parameter needs a block body |

### 3. What already carries

A producer's return and an `[Owned]` parameter move an owner between
bodies, with the release placed on every exit, across awaits and throws
(`memory.md`, slices 1 to 5). A type releases its own members (`__drop`).
A view cannot live across an `await` (`byref.md`, "Views"), so whatever a
slot holds can only be viewed in straight-line code between two
suspensions - which, in a cooperative kernel, no other task interrupts.

### 4. What the drivers call

The public driver modules that use a pipe - the STM32L and EFM32 USARTs
and the GSM modem, 29 files and 4,080 lines - call it by these names:
`Position` 10, `Advance` 10, `Write` 8, `Available` 7, `Peek` 6, `Matches`
6, `Close` 6, `Require` 4, `GetSpan` 4, `Allocate` 3, and a dozen others
once or twice. Never: `Insert`, `Read`, `WriteF`, `EnumerateSpans`,
`ThrottleLevel`. No driver names a segment or the allocator.

Data passes from one pipe to another at two sites, both in the modem's
socket multiplexer: one `CopyTo`, one `MoveTo`.

A live application (a flight instrument, 225 files) uses a pipe in three
modules. Its Bluetooth module reads a line protocol the same way -
`Require` with a timeout, `Peek`, `RequireUntil`, `Matches` at an offset,
`Advance` - and writes text: `Write` and its formatted forms, then `Empty`
to wait until the wire has taken it; to checksum a sentence it reads back
what it wrote, from a `Position` it noted. Its radio module reads binary
frames with `Require` of a frame's length and a timeout. Its GNSS module
only builds the pipe a driver uses. None passes anything between pipes or
names a segment.

So a segment is the pipe's private business: a client sees positions,
spans, text and counts. And passing between pipes is one operation, which
a copy implements with the same meaning and a different cost. Most client
code is in repositories this study could not read; the sample is the four
it could.

## Three things are missing, not one

- **A. A slot.** An owned field that may be empty, and that code other than
  the constructor may empty and fill.
- **B. A link.** A slot of the containing type: a chain, which ends where a
  slot is empty.
- **C. An end to a borrow.** Today a borrow of an owned member is good for
  the container's life, because the member is. What a slot holds is not.
  **A alone is unsound**: `Seg s = cur; cur = null; s.n` reads a freed
  block.

A fourth, **the tail of a queue**, is a pointer into the chain that owns
nothing; the immortal rule (`byref.md`, B) forbids storing one. It is
treated under B.

## Proposal

### A. The owned slot

`[Owned] T? f` is a slot: the `?`, which on a reference class says only
"may be null", says here "may be empty". `[Owned] T f` stays what it is: full
for life, written once.

- **Fill.** `f = source;` as a top-level statement, where the source is what
  an owned field's constructor assignment takes today (a fresh `new`, an
  owned call) or an owner handed over (a receipt local or an `[Owned]`
  parameter with no later use: the sanctioned handoff, with a field as the
  sink). What the slot held is released first.
- **Empty.** `f = null;` releases what the slot holds.
- **Take.** `T? x = Own.Take(ref f);` returns what the slot holds as an
  owner and leaves it empty. `Own.Take` is an owned call like any producer,
  so the result is a receipt, may be returned from a producer, or handed to
  an `[Owned]` parameter. In plain C# it has a body (`read, null, return`),
  so the program means the same thing under .NET.
- **Teardown.** `__drop` releases a slot that is full.
- **Definite assignment.** A slot is assigned in every constructor like any
  field, `null` included, or by its initializer.
- **A nullable owner.** A take may yield nothing, so a receipt of `T?` is
  released under a null check. Owners are not nullable today; this is the
  one change to the placed release.

Reads of a slot are borrows, by the rules an owned field has, and end by
rule C.

### C. A borrow ends when its owner lets go

Two summaries, inferred bottom-up like `Escapes` and `Quiet`:

- **`Yields(m)`**: `m` returns what a slot holds, or a view of it, or the
  result of a call that does.
- **`Empties(m)`**: `m` fills, empties or takes a slot, or calls what does.
  A virtual call is the join of its overriders; a delegate may; a native
  member does not (the floor is trusted not to reach into a dialect slot).

In a body, a name is **slot-bound** when it is initialized from a slot read
or a yielding call, or from a slot-bound name (`TacEscape.Names`, which
already follows pointers, refs and views). Then:

> **Nothing slot-bound is used after a statement that may empty a slot, nor
> handed to a call that may.**

- "After" is lexical order, as for the handoff. A name declared outside a
  loop that contains such a statement is not used inside the loop.
- A suspension is such a statement: another task may run. A view cannot
  cross one already; a slot-bound pointer local now cannot either.
- It does not ask *which* slot: a view of one pipe dies when another pipe
  is advanced. That is the price of needing no alias analysis.
- The caller's check protects the callee: a callee never holds a
  slot-bound argument while something it calls empties a slot.

So `var s = r.Readable(); Parse(s); r.Advance(n);` is accepted, and a use
of `s` after `Advance` is refused at the use, naming the call that let go.

### B. The link, and the queue's tail

A slot of the containing type, `[Owned] Node? next`, lifts the cycle
refusal for slots: a chain has a layout and an order to release in. Its
`__drop` must loop, not recurse: the emitted teardown of a self-typed slot
takes the next node before it releases this one. With A and B a stack is
plain code:

```csharp
public void Push([Owned] Node n) { n.next = Own.Take(ref head); head = n; }
[Owned] public Node? Pop() { Node? n = Own.Take(ref head); if (n != null) head = Own.Take(ref n.next); return n; }
```

A queue needs its tail. Three ways, in rising cost:

1. **A ring of slots.** What the port has (`SegmentRing`), made elastic by
   A: the writer fills the next slot when it needs room, the reader empties
   a slot it has passed. Bounded, as 1.x is by its throttle. Needs A and C
   only.
2. **A blessed queue** in the native floor, `Push([Owned] T)` and
   `[Owned] T? Pop()`, its interior trusted. Needs A's nullable owner, C,
   and an owned parameter on a native member.
3. **A tail field the analysis knows**: a borrow that may point at what the
   same container owns. A new kind of field; not proposed.

## What it leaves open, and must not block

The ring is an order of work, not a limit of the mechanism: nothing in A
or C assumes one. What the first slices leave out of the 1.x pipe, and
what each would take:

- **The linked list.** A chain is slots of one type (B), and rule C is the
  same rule for it. Beyond B it needs a tail, which is a trusted queue type.
- **Several kinds of segment in one list.** 1.x destroys a segment through
  a virtual call. An owner names its exact type today, a slot like every
  Tier 1 owner (`memory.md`, slice 3), so its release names one pool.
  Lifting that is a virtual release on a hierarchy; a slot releases through
  the placed release every owner uses, and follows whatever that becomes.
- **A segment referenced from two pipes.** A shared lifetime, which
  `memory.md` gives to the collector and not to a refcount. Either a
  segment becomes `[Collected]`, or a referenced segment is a trusted
  native type a slot holds like any other object. The slot decides neither.
- **Waiting for memory.** The 1.x writer parks until the pool has a block.
  A `new` that can wait is a separate question.
- **A window held in the pipe.** A decompressor that writes into a pipe
  and copies back from what it wrote needs the pipe to keep that much
  behind the reader. The httpd that did this gave the pipe a third
  position, a second reader that trails the first, and released a segment
  only behind the slower of the two; it read back through a span at a
  position (`GetSpanAt`, which the 1.x reader has and no sampled driver
  calls). It asks nothing new of ownership: the pipe still owns every
  segment, and lets go at the trailing position instead of the reader's.
  But a window is tens of kilobytes, hundreds of segments, which four
  named fields cannot hold: it is the first use that needs the list or an
  array of slots.

Not reached, and not asked for by the pipe:

- **Null safety.** A slot is read without a check that it is full, as every
  `T?` is (`byref.md`, "What this does not solve").
- **Arrays of slots.** The ring stays four named fields and an index.

## Sequence

0. **The client surface, on the ring as it is.** It needs nothing proposed
   here, and by measurement 4 it is what the clients wait for. *Shipped:*
   for the reader `Position`, `Available`, `Peek`, `Matches`,
   `RequireUntil`, a `Require` that gives up, `AdvanceTo` and `MoveTo` as
   a copy; for the writer `Write` of text. Two 1.x receive loops, reduced
   to what they ask of a pipe, run in the boot sample against a task that
   plays the wire, with a payload of more than twice the ring moved into a
   second pipe. Where it differs from 1.x: a wait gives up after that long
   without a change, not that long in all, and says so by its count, not
   by a thrown error; `Peek` is unchecked. *Still owed:* formatted writes
   (they wait for a format floor), `Empty`, the writer's read-back from a
   position, a time limit on `RequireUntil`, `MoveTo` and `Write`,
   `LengthUntil`, `CopyTo`, and the writer's `Allocate` and `GetBuffer`
   under their 1.x names (`Room`, `Writable` and `Commit` stand in).
1. **The slot, with its end of borrow (A and C together).** Exit: the first
   five spellings of measurement 2 compile, written with `Own.Take`; a
   `KernelTest` round fills, takes and replaces under a steady pool
   watermark; a use after the emptying statement, and across an `await`, is
   refused.
2. **The pipe on an elastic ring.** The writer allocates a segment, the
   reader frees it; a view of a segment is refused after `Advance`. Exit:
   the boot passes with the pool watermark rising and falling with the
   bytes in flight, and falsifying the release fails it.
3. **The link (B)**, when something needs a chain. Not before.
4. **A queue type**, when a second container needs one.

## Decisions

1. **How a take is spelled.** *Recommended: the intrinsic `Own.Take(ref f)`.*
   It is one visible word at the place ownership leaves, and it is plain C#
   with a body. The alternative, recognizing `x = f; f = null;`, makes two
   statements mean one thing.
2. **Filling a full slot.** *Recommended: it replaces, releasing what was
   there.* Total, and one guarded release per fill. The alternative,
   refusing unless the slot is provably empty, needs a flow analysis for a
   leak the release already prevents.
3. **Which slot a borrow is bound to.** *Recommended: none - any emptying
   statement ends every slot-bound name in the body.* Sound without alias
   analysis; refuses code that reads one container while it advances
   another, which a new local after the call repairs.
4. **The queue.** *Recommended: the elastic ring now (sequence 2), the link
   and a queue type only when a second consumer exists.* The pipe is the
   only consumer today, and it is bounded by design.
5. **Native members.** *Recommended: trusted not to empty a dialect slot.*
   Otherwise every indexer of a span ends every borrow.
6. **What comes first.** *Taken as recommended: the client surface
   (sequence 0), then the slot.* Nothing a driver calls depends on how the pipe holds its
   segments, so the pipe's inside can change under a surface that is
   already in use - ring, then elastic ring, then whatever sharing needs.
