# Runs: what the transpiler emits must do what the C# does

The shapes gate (`shapes.md`) holds that what the transpiler accepts
compiles. What compiles can still do something else than the C# it came
from: an operand evaluated out of order, a conversion C++ makes its own way,
a copy where C# shares. Nothing but a run shows that, so the run gate runs
both and compares.

## The gate

`RunTests.Runs_BehaveAsCSharpDoes` (in `dotnet test`) runs every row of
`tests/MinuteOS.Transpiler.Tests/Runs/*.runs`. A row is a record, a space,
and one line of C# that declares `public static long M()`, placed at
`/*SHAPE*/` in the world of the same name. The row is run twice:

- **as C#**: the compilation the transpiler reads (`TranspilerDriver.Compile`)
  is emitted, loaded, and `W.M()` called on .NET;
- **as C++**: transpiled, compiled by host GNU `g++` (`CXX` names another
  binary of it) with what decides meaning in a release build -
  `-std=gnu++17 -Os -fwrapv -fno-exceptions -fno-rtti`, and `-Wall -Werror` -
  linked against the native headers, and executed.

Each side answers with what the row said, in order, and then what `M`
returned. A row says something through the world's `Say(long)`: plain C#,
so what is said is lowered like any argument. `Say` hands it to `Out.Put`,
a native stub: its C# body keeps the value, its C++ side (`Runs/run.h`)
prints it. An exception is the C# side's answer, the exit code the C++
side's.

| Record | Meaning |
|---|---|
| `same` | both sides answer the same |
| `differs(key)` | they do not, for the reason the table below names |

The gate fails when a row does anything but what it records, in both
directions: a `same` row that starts to differ is a regression, and a
`differs` row that starts to agree has to be promoted. A row one side does
not run - not C#, refused, or C++ that does not compile - fits no record:
it is a shapes row. A world has to run by itself.

## What it does not see

- **The target.** The host is 64-bit: a pointer, `nint` and `size_t` are
  wider than on a Cortex-M. The integers the dialect names have the widths
  they have there.
- **What C++ leaves undefined and this build happens to do as C#.** A field
  nothing initialized is zero in C# and whatever the stack held in C++
  (`dialect.md`): such a row would agree or not by luck, so there is none.
  One compiler at one optimization level is run, without a sanitizer.
- **Anything but straight-line code.** No `async` body, and no object a
  pool or an owner holds: both need the kernel, which the gate does not
  link.

## The differences

A difference on record is one of two things. Where the dialect says C++'s
behaviour is the contract, the row pins that it stays so. Where it does
not, the key is a debt, closed as a gap is (`shapes.md`): the transpiler
emits what C# means, or refuses the shape.

| Key | What differs | |
|---|---|---|
| `byval-copy` | a `[ByVal]` class is a value: an assignment, an argument and a `return` copy it, where C# has one object under two names | the model (`dialect.md`); a reference class is shared |
| `char-byte` | `char` is a byte: a value past 255 is cut, and a string counts its UTF-8 bytes where C# counts UTF-16 units | left to C++ (`dialect.md`) |
| `construction-order` | an object is built in C++'s order: the base's constructor runs ahead of the derived class's field initializers, and a virtual call from a constructor reaches the class being built, not the override | the model (`dialect.md`) |
| `divide` | a division C# throws on - by zero, the smallest `int` by -1 - is undefined in C++: the host traps | left to C++ (`dialect.md`) |
| `readonly-copy` | a struct's method called on a `readonly` field changes the field: C# calls it on a copy | debt |
