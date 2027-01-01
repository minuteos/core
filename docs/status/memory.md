# Memory: ownership and the borrow checker

*Last checked against the code: 25 December 2026.*

minute-cs lets you write `new`, but by default nothing collects garbage on the device. The transpiler reads the whole program and decides, for every object, where it lives and where it is freed. It then emits plain C++ with raw pointers and a release at each place an object dies: no reference counts, no smart pointers. Code it cannot prove safe is **refused**: the build stops with an error and a source location, rather than emit C++ that compiles and misbehaves.

**In short:** stack objects, objects embedded in other objects, single-owner pool objects and the "owned slot" (a field that can give up what it owns) are built and run in the QEMU boot test; linked structures and collections of owned objects are not built, and null safety is not checked.

## The model in one minute

A `class` is a reference type, as in C#. (Mark it `[ByVal]` for a C++-style value.) Every `new` gets its storage from where the object is born. The design records call the storage strategies *tiers*, cheapest first.

| An object born as | lives | and is freed | Extra cost |
|---|---|---|---|
| a local that never leaves its method and owns nothing itself (**Tier 0**) | on the stack, or in the async frame (the state block of an `async` call) if it is used across an `await` | with the scope or the frame | none |
| a `readonly` field assigned a `new` (an **inline member**) | inside the object that contains it | with that object | none |
| a `static readonly` field | in static storage | never: it is *immortal* | none |
| a producer's result, or an `[Owned]` field or parameter (**Tier 1**) | in a pool block (a pool is a free list of equal-sized blocks, picked by the object's size) | at a release the transpiler places on every exit, or when its slot lets go | a block and a pointer |
| an instance of a `[Collected]` class (**Tier 2**) | in the collector's arena | when unreachable | a header word |
| anything else | | | refused |

Tier 2 is an opt-in garbage collector for objects that really need several owners; it has its own page, [gc.md](gc.md).

The words used below:

- **Owner**: the one local, parameter or field that must free a pool object.
- **Borrow**: any other reference to it. It must be done with before the owner frees the object.
- **Producer**: a method that returns a fresh pool object and the duty to free it. Its return is marked `[Owned]`; simple cases are inferred.
- **Receipt**: the local that receives a producer's result and so becomes the owner.
- **Handoff**: giving an owner away for good, to an `[Owned]` parameter or field.
- **Slot**: an `[Owned] T?` field. Unlike `[Owned] T`, it may be empty, be refilled, and hand back what it holds through `Own.Take(ref f)`.
- **Point**: a place where a slot may become empty: a write to a slot, a take, a call that may do either, or an `await` (another task may run).
- **View**: a `ref struct` such as `Span<T>`: a value that borrows someone else's storage.

If you know Rust: an owner behaves like a moved `Box<T>`, a slot like an `Option<Box<T>>` with `take()`. There are no lifetime annotations; the borrow rules are coarser and refuse more.

`Seg` in the examples is a small class with one field, `public uint n`.

Accepted: one object on the stack, one in a pool.

```csharp
[Owned] static Seg Make(uint n) { return new Seg(n); }   // a producer

static uint Sum(uint i)
{
    Seg local = new Seg(i);     // never leaves Sum: lives on the stack
    Seg made = Make(i + 1);     // a receipt: `made` owns a pool block
    return local.n + made.n;    // the value is read first, then `made` is freed
}
```

Refused: the object would outlive the method that holds its storage.

```csharp
static Seg? kept;
static void Keep()
{
    Seg s = new Seg(1);
    kept = s;                   // refused: `new Seg` escapes via `s`
}
```

A slot, with one accepted read and one refused:

```csharp
public class Tray
{
    [Owned] Seg? cur;                                          // a slot, empty at birth
    public void Put([Owned] Seg s) { cur = s; }                // fill: frees what it held
    [Owned] public Seg? Take() { return Own.Take(ref cur); }   // empty it: the caller owns the result
    public uint Peek() { Seg? s = cur; uint n = s.n; cur = null; return n; }   // accepted
    public uint Bad()  { Seg? s = cur; cur = null; return s.n; }               // refused
}
```

`Bad` is refused at `s.n`: `s` borrows what the slot holds, and `cur = null` is a point that frees it.

A `Tray` owns something, so it cannot be a plain local: `Tray t = new Tray();` is refused. It comes from a producer, or is itself an `[Owned]` field, a slot's content or an inline member.

## What works

| Capability | State | Notes |
|---|---|---|
| Local objects on the stack or in the async frame (Tier 0) | 🟢 works | In ordinary and `async` methods. Costs what a by-value object costs. In a worker (code on a stack of its own) it compiles, and no test covers it. |
| Borrowing a local object | 🟢 works | Calling its members, passing it to a callee that does not keep it, a second local naming it. A virtual call is judged by every override. `Use(new T())` makes a C++ temporary. A second `new` assigned to the local gets storage of its own. |
| Inline members and static objects | 🟢 works | A `readonly` field assigned a `new`, in its initializer or once in every constructor, is embedded in its container. A `static readonly` one is built at startup by a generated call. |
| Producers and placed releases | 🟢 works | `[Owned]` on a return, or inferred for a non-recursive, non-virtual, synchronous method whose every return is a fresh `new`. The receipt is freed at every `return`, at the end of its block, at `break` and `continue`, and when an `async` method completes. |
| Releases on the exception paths of `async` methods | 🟡 partial | Emitted and pinned by tests. Never executed: the runtime has no user exception type to throw yet. |
| `[Owned]` fields | 🟢 works | The container frees its members in its own teardown. Every constructor assigns the field exactly once, at top level. |
| `[Owned]` parameters and handoff | 🟢 works | The callee frees the argument on every exit. The caller passes a fresh `new`, a producer call, or an owner it holds, in a statement of its own and with no use afterwards. A producer may also `return` an owner it holds. |
| Stored references | 🟢 works | A local object may keep, in a private field, a reference to something that outlives its scope (a reader over a buffer). A long-lived field or a static may hold only an immortal object. |
| Views: `Span<T>`, `ReadOnlySpan<T>`, your own `ref struct` | 🟢 works | A view a call returns lives no longer than the call's receiver and arguments. A view of something that dies with the method may be read, sliced, iterated, passed on and named by a new local. |
| Owned slot: fill, refill, empty, take | 🟢 works | `f = new T();`, `f = Make();` or `f = owner;` fills, and frees what was there. `f = null;` empties. `Own.Take(ref f)` returns an owner that may be null. A full slot is freed with its container. |
| A borrow of what a slot holds ends at a point ("rule C" in the records) | 🟢 works | Nothing that refers to what a slot holds is used after a point, or held while one runs. The check refuses what it cannot follow. A program with no slot is not checked. |
| A real user: the pipe | 🟢 works | [`components/io/Pipe.cs`](../../components/io/Pipe.cs) keeps its segments in four slots. The writer allocates a segment, the reader frees it. |
| Reference classes as the default | 🟡 partial | Still owed: the emitted class does not delete its copy operations, `&` and `[CppType]` parameters still accept one, and a `[ByVal]` class may still own or embed one. |

## Known limitations

| What you will hit | What happens | What to do instead |
|---|---|---|
| An object that needs two owners, or a stack or pool object stored in a long-lived field or a static | 🛑 Refused. | Give it one owner, make it `static readonly`, or mark its class `[Collected]`. |
| An object with an `[Owned]` field or a slot, as a plain local or a temporary: `Box b = new Box(1);`, `Use(new Box(1))` | 🛑 Refused: it needs a teardown, and a stack object has none. | Return it from a producer (`[Owned] static Box Make() { return new Box(1); }`) and receive that. Or make it an `[Owned]` field, a slot's content or an inline member. |
| Null is not checked | A `T?`, a slot included, is read without a check that it holds anything. Nothing warns. | Test for `null` yourself. |
| The slot check does not ask *which* slot | Any point ends every borrow of slot content in the method: a span of one pipe is refused after another pipe is advanced. | Read the slot, or take the view, again after the call, into a new local. |
| Using what a slot holds across an `await`, or calling into it | 🛑 Refused across an `await`, for an `async` member, and for a member that writes a slot of its own. | Copy the plain data you need before the `await`. Or take the object out, call, and put it back. An object several tasks use must be immortal, not in a slot. |
| Construction order | A class with a slot cannot derive from a class with a constructor, or have a `[Constexpr]` constructor: refused. Other ways to reach a slot before it is built are not checked; a fill there frees garbage. Static objects are built in class-name order, and nothing warns. | Fill a slot in the constructor body or later. No workaround is documented for the static order. |
| Assigning to a slot | Only by a statement of its own, in a block-bodied member of the object that owns it. `other.f = x;`, `void Clear() => f = null;` and a field initializer that fills are refused. Taking is freer: `Own.Take(ref other.f)` is accepted. A read through `f?.n` is refused too. | Write `f = x;` as a statement in a method of the owning class. Test `f == null` explicitly. |
| Exact types only | A block is freed as the type its owner is declared with. `new Derived()` behind an `[Owned] Base` return, or a receipt local of another type, is refused. | Use one type at the producer, the field and the receipt. |
| Where a release can be placed | Receiving an owner is refused in workers, in methods with a `goto`, and in methods that return a `Task` without being `async`. `[Owned]` parameters are refused on accessors, operators and virtual members. | Move the owning code into an ordinary or `async` method. |
| An owner must be received and handed over plainly | 🛑 Refused: `Make();` with the result dropped, `Use(Make())` into a parameter that only borrows, a handoff inside an `if`, a nested block or a statement that awaits, and any use after a handoff. | Receive into a local first. Hand over in a statement of its own (`Sink(s);` or `f = s;`, not `return Sink(s);`), unconditionally, at the top level of the method, as the last use. |
| A view variable that already exists | `s = s.Slice(1);` on a span of local storage is refused, even where it would be safe. | Declare a new local for the new view. |
| Calls the analysis cannot see into | A call through an interface or into native code is assumed to keep its arguments, so a stack or pool object passed to it is refused. | Call through a class, or pass an immortal object (for an interface, typed `I?`). |
| Interrupt handlers and slots | A handler that may empty a slot is refused: it can run between any two statements. | Pass bytes through `ByteRing` (`components/io/ByteRing.cs`) and move them to the pipe from a task. |
| `unsafe` code and `Memory<T>` | Not checked. A raw pointer, or a `Span` built from one, is what its author says it is. | Treat these as your own responsibility. |
| Four shapes pass the transpiler and fail in the C++ compiler | A slot filled inside a property getter, an owned field in a generic class, one under `[IfDefined]`, and a `volatile` slot. | Avoid these forms for now. |

## Not there yet

| Item | Notes |
|---|---|
| Linked structures: a slot of the containing type (`[Owned] Node? next`) | Proposed, not built. Refused today as an ownership cycle. Scheduled for "when something needs a chain". |
| A queue type, and collections that own their elements | Not built. [`../handoff.md`](../handoff.md) sketches designs; a queue waits for a second container that needs one. |
| Arrays of slots, owned arrays | Refused. This is why the pipe has four named slot fields and an index. A `static readonly` array of immortal objects does compile; no test covers arrays of references, and `new T[n]` does not exist. |
| More ways to hand an owner on | Owed: from a local into a constructor (`new Box(x)`) or through `: base(x)`; a field initializer that fills a slot; writing another object's slot; an owner that may be null into an `[Owned]` parameter; a slot whose content is a `[ByVal]` class. |
| `[Owned]` static fields | Refused today. A `static readonly` object covers the immortal case. |
| Waiting for memory | A `new` cannot wait for a free block. When the pools run out of memory, the program hangs. |
| Smaller debts | An owner freed through a base type; an interrupt rule for stack and pool objects; an awaited handoff; a `new` whose constructor argument awaits; a diagnostic for a field read before it is written on some path; an inline member of an immortal object counted as immortal. |

## How it is checked

- **Unit tests** pin the emitted C++ and the refusal messages: 2,116 test cases in `tests/MinuteOS.Transpiler.Tests`, all passing. On this page's subject: `SlotTests` 198, `OwnedTransferTests` 100, `ViewTests` 115, `BorrowFlowTests` 71, `OwnedNewTests` with `OwnedNewCoverageTests` 67, `StoredBorrowTests` 47, `ImmortalRuleTests` 41, `ReferenceClassTests` 37, `InlineMemberTests` 27, `KeptThisTests` 20.
- **The shapes gate** transpiles one-line programs and compiles the result with host `g++ -fsyntax-only -Wall -Werror`. A row records `ok`, `refused`, or `gap(key)` (accepted, but the C++ does not compile), and the gate fails when a row does anything else. [`slot.shapes`](../../tests/MinuteOS.Transpiler.Tests/Shapes/slot.shapes) has 43 rows: 20 `ok`, 20 `refused`, 3 `gap`. `view.shapes` has 28 (15, 12, 1) and `ref.shapes` 60 (47, 13, 0).
- **The boot test** runs under QEMU; CI requires a pass from both the gcc and the clang image. `KernelTest.TaskTiers` in [`samples/boot/KernelTest.cs`](../../samples/boot/KernelTest.cs) notes the pool watermark (how far the pools have ever reached into memory), then runs 50 iterations of five synchronous rounds and 20 of two `async` ones. The watermark must not move. Pools only grow, so one leaked block would move it; a leak of 16 bytes per round was found this way.
- **The pipe** is checked the same way in `TaskPipeRead`: a pipe read empty must hold no segment, and a pool-owned pipe must live and die with a steady watermark.
- **Not covered:** a release on an exception path has never run. The shapes gate compiles each row alone, and does not see code that compiles and is wrong.

## Read more

- [`../memory.md`](../memory.md): the three tiers, the `[Owned]` contracts and their recorded debts.
- [`../byref.md`](../byref.md): reference classes, inline members, stored references, borrow flow, views.
- [`../handoff.md`](../handoff.md): the owned slot, rule C in full, and what is still owed.
- [`../gc.md`](../gc.md): the design record of the collector (Tier 2).
- [`../shapes.md`](../shapes.md): the shapes gate and its list of gap keys.
