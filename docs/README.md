# minuteOS 2 documentation

Two kinds of pages live here.

- **Status pages** say what works today, what the known limits are and
  what is not there yet. Start with these.
- **Design records** say why each part is the way it is. They are written
  as contracts for people changing the code: dense and exact. Most are
  kept in step with it; where one has fallen behind, the status page of
  its area says so.

## Where things stand

| | |
|---|---|
| [Overview](status/README.md) | every effort on one page |
| [The transpiler and the dialect](status/transpiler.md) | which C# is accepted, and what it becomes |
| [Memory: ownership and the borrow checker](status/memory.md) | allocation without a collector, checked at build time |
| [The garbage collector](status/gc.md) | the opt-in collector for shared objects |
| [Async, the kernel and workers](status/async.md) | tasks, waits, interrupts |
| [Byte streams](status/io.md) | the pipe, and bytes to and from an interrupt handler |
| [The build driver](status/build.md) | `mn`, components, targets, packages |
| [Hardware and platform support](status/hardware.md) | what it runs on |

## Design records

**The whole picture**

- [`design.md`](design.md): the founding narrative: an OS image written
  entirely in C#, and how each piece that "must" be C++ or assembly is not.
- [`transpiler-architecture.md`](transpiler-architecture.md): how a source
  file becomes a `.h`/`.cpp` pair; the map into the other records.

**The language**

- [`dialect.md`](dialect.md): how C# expresses bare-metal C++: the rules
  and the attributes.
- [`emit-policy.md`](emit-policy.md): what goes in the header and what in
  the `.cpp`.
- [`tac-ir.md`](tac-ir.md): the intermediate form every analysis runs on,
  and the evaluation-order contract.
- [`shapes.md`](shapes.md): the gate that compiles what the transpiler
  accepts, and the list of known gaps.
- [`runs.md`](runs.md): the gate that runs the emitted C++ beside the C# it
  came from, and the list of known differences.
- [`reverse-interop.md`](reverse-interop.md): C++ headers to a C# reference
  assembly.

**Memory**

- [`memory.md`](memory.md): the three ownership tiers and their attributes.
- [`byref.md`](byref.md): classes by reference: inline members, borrows,
  views.
- [`handoff.md`](handoff.md): ownership that changes hands: the owned slot
  and the end of a borrow.
- [`gc.md`](gc.md): the precise collector for what static ownership cannot
  express.

**Tasks and the kernel**

- [`async-lowering/`](async-lowering/README.md): `async`/`await` as frames
  and state functions, with the generated references.
- [`workers.md`](workers.md): stackful segments of a task.
- [`abi-review.md`](abi-review.md): the native floor under the kernel,
  item by item.

**Building**

- [`build.md`](build.md): why the build driver is `mn` and not MSBuild.
- [`components.md`](components.md): components, targets and packages.
- [`driver/`](driver/README.md): the build driver's guides. Several still
  describe the earlier standalone tool; start from
  [Getting started](driver/getting-started.md).

**Hardware**

- [`hardware-support.md`](hardware-support.md): an early spike on vendor
  register headers. Chip support now lives in
  [`minuteos/pal`](https://github.com/minuteos/pal).

## Where the code came from

The history was grafted with `git filter-repo` from
minuteos/cs-transpiler@10ce1fb2
(paths: `docs` without the pilot, `src`, `tests`, `tools`) and
[minuteos/cli](https://github.com/minuteos/cli)@cbf30111 (paths: `src`,
`tests`, `eng`, `docs` to `docs/driver`), merged as unrelated histories.
The `components/` tree is adapted from the cs-transpiler `minuteos2/`
spike; those repositories remain the full-history archives. minuteOS 1.x
lives in [minuteos/lib](https://github.com/minuteos/lib) and
[minuteos/lib-arm](https://github.com/minuteos/lib-arm); no 1.x code
remains in the tree apart from the owned copy of `ld_symbols.h` (see
`components/kernel/native/README.md`).
