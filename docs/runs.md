# Runs: what the transpiler emits must do what the C# does

What compiles (`shapes.md`) can still do something else than the C# it came
from. The run gate runs both and compares.

## The gate

`RunTests.Runs_BehaveAsCSharpDoes` (in `dotnet test`) runs every row of
`tests/MinuteOS.Transpiler.Tests/Runs/*.runs`. A row is a record, a space,
and one line of C# that declares `public static long M()`, placed at
`/*SHAPE*/` in the world of the same name. The row is run twice:

- **as C#**: the compilation the transpiler reads (`TranspilerDriver.Compile`)
  is emitted, loaded, and `W.M()` called on .NET;
- **as C++**: transpiled, compiled by host GNU `g++` (`CXX` names another
  binary of it) with `-std=gnu++17 -Os -fwrapv -funsigned-char
  -fno-exceptions -fno-rtti -Wall -Werror` against the native headers, and
  executed under the address and undefined-behaviour sanitizers (the
  compiler's `libasan` and `libubsan`), which end a run that reads the
  stack or a static it should not.

Every row is a program on the kernel: the `kernel` component is part of it
on both sides, with the platform of `Runs/host/Platform.cs`, whose clock
moves only where the kernel sleeps, so a run is the same every time. So the
kernel's C# is run as well, beside what it transpiles to. Two things stand
in for the native floor on .NET:

- a native stub a row reaches has a C# body that gives what its C++ gives
  (`dialect.md`): the kernel's result packing, and `Ptr.Construct`, which
  makes the object. Memory is .NET's there, so a pool's stubs do nothing;
- the async surface (`Async`, `Timeout`, `KernelTask`), which the
  transpiler reads as declarations, is `Runs/host/Async.cs` there: it hands
  a suspension or a wait to the kernel and resumes .NET's own state
  machine, as `minuteos/async.h` does with an emitted frame.

`Runs/host/main.cpp` is the C++ entry: the heap and the collector's arena a
linker script would lay out, filled with a pattern as no target zeroes
them, the generated init call, and `W::M()`. A row of `async.runs` starts
tasks (`KernelTask.Run`), runs the kernel until none remain (`Kernel.Run`)
and returns.

Each side answers with what the row said, in order, and then what `M`
returned. A row says something through the world's `Say(long)`: plain C#,
so what is said is lowered like any argument. `Say` hands it to `Out.Put`,
a native stub: its C# body keeps the value, its C++ side (`Runs/run.h`)
prints it. An exception is the C# side's answer, a failing exit code the
C++ side's.

| Record | Meaning |
|---|---|
| `same` | both sides answer the same |
| `differs(key)` | they do not |

As in the shapes gate, a row has to do what it records, the gate compares
the record only - not what a `differs` row's sides answer - and checks of a
key only that the table below names it. A row one side does not run - not
C#, refused, or C++ that does not compile - fits no record: it is a shapes
row. Nor does a row a side of which is still running after ten seconds,
or one whose statics need a constructor run: the image runs none
(`dialect.md`), so it does not link there. A world has to run by itself.

## What it does not see

- **The target.** The host is 64-bit: a pointer, `nint` and `size_t` are
  wider than on a Cortex-M.
- **What C++ leaves undefined and this build happens to do as C#.** A field
  nothing initialized is zero in C# and whatever the stack held in C++
  (`dialect.md`): such a row would agree or not by luck, so there is none.
  One compiler at one optimization level is run. The sanitizers do not
  see into the pools: frames, tasks and pool objects are carved from one
  block, so a freed one that is read again ends no run.
- **A wait on a word that is no static of pointer size.** The kernel keeps
  the word's address and reads a whole word there. On a 64-bit host a
  narrower word is read past its end, so the .NET side refuses one, and a
  byte signal (`WaitSignal`) has no row. On .NET only a static of an
  assembly that is never unloaded has an address that stays, and nothing
  checks that: a row that waits on a local or an instance field agrees by
  luck or ends the test host.
- **Workers and interrupt handlers.** The worker stacks and the vector
  table are not on the host.
- **A suspension that is .NET's own.** `Task.Yield` and `Task.Delay` are
  the kernel's in C++ and the thread pool's on .NET: the C# side fails such
  a row, as it does one whose continuation .NET puts off (a recursion
  thousands of awaits deep).

## The differences

Where the dialect says C++'s behaviour is the contract, the row pins that
the two still differ. Where it does not, the key is a debt, closed as a gap
is (`shapes.md`): the transpiler emits what C# means, or refuses the shape.

| Key | What differs | Standing |
|---|---|---|
| `byval-copy` | a `[ByVal]` class is a value: an assignment and an argument copy it, where C# has one object under two names | the model (`dialect.md`); a reference class is shared |
| `char-byte` | `char` is one UTF-8 byte: `sizeof(char)` is 1, and a string counts and indexes its UTF-8 bytes where C# counts UTF-16 units | the dialect (`dialect.md`) |
| `construction-order` | an object is built in C++'s order: the base's constructor runs ahead of the derived class's field initializers, a `[Constexpr]` constructor's initializers run ahead of the field initializers of the members declared behind them, and a virtual call from a constructor reaches the class being built, not the override | the model (`dialect.md`) |
| `divide` | a division C# throws on - by zero, the smallest `int` by -1 - is undefined in C++: the host traps, a Cortex-M does not | left to C++ (`dialect.md`) |
| `struct-zero` | a struct's zero value - `default`, a field of a struct that is one - is in C++ what the constructor it declares with no parameter makes, its field initializers included, where C# runs neither | owed: that constructor under a tag, the initializers in the constructors |
| `throws` | a library call C# throws on returns a value: `Math.Abs` of the smallest integer (itself), `Math.Clamp` with its bounds crossed (the lower one for a value below it, else the upper), `HasFlag` of another enum (the two compared as numbers) | left to C++ (`dialect.md`) |
