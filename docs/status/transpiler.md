# The transpiler and the dialect

*Last checked against the code: 28 December 2026.*

minuteOS 2 is written in **minute-cs**, a dialect of C#. A tool of the same name turns it into C++ for stock GNU and clang embedded toolchains. It uses Roslyn (the C# compiler) to parse and type-check the code, looks at the whole program at once, and writes a `.h` and a `.cpp` file per source file. No .NET runtime runs on the device. Where the transpiler knows it cannot translate code faithfully, it stops with an error that names the file and line. Where it does not know, the C++ compiler usually complains instead; the known cases are listed below.

**In short:** the transpiler builds the whole sample image (startup, kernel, I/O and tests), and that image boots on gcc and on clang; the dialect is a deliberate subset of C#, and what the OS itself uses is what is well tested. Off that path there are holes: 81 one-line cases are on record where the transpiler accepts the code and the C++ compiler does not.

## What works

`works` means tested, and used as described by the test suite or the boot image. `partial` means usable, with recorded holes that the notes name. Narrow recorded gaps can touch a `works` row too; they are counted under "Known limitations".

| Area | State | Notes |
|---|---|---|
| **Pipeline** | 🟢 `works` | Roslyn parses and type-checks C# 14. All files compile as one program; input that is not valid C# is rejected. Every method body is then lowered to the TAC IR (three-address code: one evaluation step per instruction) before any C++ is printed. Set `DUMP_IR=1` to see it. |
| **Structs, enums, interfaces, inheritance, partial classes** | 🟡 `partial` | A struct is a C++ struct, an enum an `enum class`, an interface a class of pure virtual functions. A partial class becomes one C++ class, even across files. A property is virtual where C# says so, and an interface's members - properties, `async` methods and default bodies included - are declared as an abstract class's are. Holes: an interface type must be written `I?`, and a generic interface loses its type parameters. An enum's operators (`&`, `\|`, `~`, `+`, `++`, their compound forms) are written out on its underlying type; |
| **Namespaces** | 🟢 `works` | A `namespace` becomes a C++ namespace, and a type in one is named from the root (`::N1::C`) wherever it is used. The OS itself lives in the global namespace. |
| **Classes** | 🟡 `partial` | A plain class is a *reference class*: an identity behind a pointer, never copied. `[ByVal]` makes it a C++ value class, where `T` is a value and `T?` a raw pointer. Both kinds run in the boot image. Some checks on reference classes are still owed, and `[ByVal]` has recorded gaps (see below). |
| **Properties, indexers, operators, conversions** | 🟡 `partial` | A property is a getter function and a setter function. Your operators and conversions become named functions: `a + b` is `V::op_Addition(a, b)`. Holes: an assignment to a property used as a value, a parenthesized property as a target, a getter that changes state. |
| **Generics** | 🟢 `works` | Generic classes and methods become C++ templates, always in the header. `where` constraints are dropped: the template takes any type that has the members it uses. A `[Structural]` interface tells C# what such a template expects. A type argument is what C++ deduces: a pointer handed to `Wrap<T>(T a)` makes a `Gw<Box*>`, and its members are reached as such. Recorded gaps: a generic `async` method; a type nested in a generic class named from outside it; a type parameter's value handed to a pointer or tested for `null`, which compiles for a pointer argument only; a pointer given to a generic that does `new T()`, which the C++ compiler refuses. |
| **Extension methods and C# 14 extension blocks** | 🟡 `partial` | Lowered to static functions. One hole: a generic extension block. |
| **Naming and overloads** | 🟡 `partial` | C# chooses the callee, once. Where C++ could pick another, the method gets a name of its own (`Ov__ushort`) and a constructor gets a tag argument. Calls into hand-written C++ (*native* code, on these pages) are still resolved by the C++ compiler. |
| **Unsafe code, pointers, hardware registers** | 🟢 `works` | `unsafe` pointers are native pointers. `fixed` buffers, `stackalloc` and function pointers (`delegate*<…>`) map to their C forms. `volatile` passes through. `[Peripheral]`, `[RegisterFields]`, `[Union]` and `[Bitfield]` describe memory-mapped registers; see [`hardware.md`](hardware.md). |
| **Attributes the dialect adds** | 🟡 `partial` | 30 attributes. `[Inline]`, `[Constexpr]`, `[Const]` steer how a member is emitted. `[CppName]`, `[Include]`, `[ExternC]`, `[CppType]` bind native code. `[Section]`, `[Used]`, `[Weak]` place symbols for the linker. The full table is in [`../dialect.md`](../dialect.md). Each is pinned by a text test; only those the OS uses are compiled by a gate. Two give C++ that does not compile here: `[Exception]`, and `[Packed]` on a class with a constructor. |
| **Whole-program `[Init]` and `[Handler]`** | 🟢 `works` | Every `[Init]` method is collected into one generated `minuteos_init()` of direct, ordered calls. Every `[Handler(slot)]` method lands in a generated flash vector table. |
| **`async` / `await`** | 🟡 `partial` | An async method becomes a state machine, or a function with no frame when nothing has to survive a suspension. A `[Worker]` method runs on a stack of its own. Awaits may sit inside conditions and expressions. Several await positions are refused and a few are recorded gaps; see [`async.md`](async.md). |
| **Evaluation order** | 🟡 `partial` | Operands run left to right, as C# says, around an `await` too. Where C++ leaves the order open, the transpiler first stores the earlier operand in a temporary; where nothing can hold one (the arguments of a native function, a one-line body), it refuses. A store reaches its target before its value, as C# does. Still open: the values written to register fields (`new R { A = a(), B = b() }`, `reg.F = v()`) are neither ordered nor checked, and an array field reassigned during an `await` (listed below). |
| **Numbers** | 🟢 `works` | An integer is computed in the type C# gives it: an `int` beside a `uint` as `long`, a `Length` as `int`. Integers wrap on overflow (the build passes `-fwrapv`), and a shift takes its count modulo the width, as in C#. Not covered: a division C# would throw on. |
| **Arrays, spans, strings, library calls** | 🟡 `partial` | An array is a `Span<T>`. A `string` is a read-only span over a literal. A static array with its elements is a table: indexed and walked as it stands, handed on as the span of its elements. A string is that view everywhere, a native stub included; it compares by content with `==`, and `null` is not the empty one. A native parameter that wants a C string says so with `[CppType("const char*")]` (a native `params object[]` is C's `...` and takes them too) and is given only a string C# knows whole. Holes: `== null` on some arrays. The .NET library is not there at run time, so only what the type map names is written: `Math.Min/Max/Abs/Clamp/Sqrt`, the `MathF` functions, `BitOperations.LeadingZeroCount/TrailingZeroCount/PopCount`, `BitConverter`'s float bit casts and `Enum.HasFlag`. Apart from `Sqrt` and the `MathF` functions, which are the compiler's builtins and may call the C function of that name, they need no C or C++ library; the run gate holds them to C#'s results. Any other member of a `System` type is `refused`, but for a constant, which is its value, and an interface's member, which is whatever implements it. |
| **Diagnostics** | 🟡 `partial` | A refusal names the file and line. The emitted C++ carries `#line` directives, so compiler errors and the debugger point at your C#. The column can be off on a line that uses one of your operators. |
| **C++ emission and toolchains** | 🟢 `works` | One-line bodies go to the header, statement bodies to the `.cpp`, templates always to the header. The output is gnu++17. The same code builds with `arm-none-eabi-g++` and with clang/LLVM. |
| **C++ headers to C# (`generate-refs`)** | 🟡 `partial` | Generates a C# reference assembly from native headers, so C# can see native classes. The generator is in the tree. Its only end-to-end test needs libclang and awaits a native async method, which the transpiler now refuses. Treat it as unverified. |

Three neighbouring topics have their own pages. Who owns an object and when it is freed is in [`memory.md`](memory.md). The rules for references that only borrow an object are there too. `[Collected]` classes and the garbage collector are in [`gc.md`](gc.md).

## Known limitations

`refused` means the transpiler stops with an error. A *gap* is worse: the transpiler accepts the code and the C++ compiler then rejects it or warns.

| What you will hit | What happens | What to do instead |
|---|---|---|
| `try`/`catch`/`finally`, `using`, `lock` | 🛑 `refused`. There is no stack unwinding and no dispose. | Return a status value. For errors in async code, see [`async.md`](async.md). |
| `is`, `as`, pattern `case` labels, object initializers, static constructors, finalizers | 🛑 `refused`. The device has no run-time type information and runs no static constructors. | Use a virtual method or an enum tag; for `is null` write `== null`. Assign members after construction. Put static setup in an `[Init]` method. |
| `new T[n]`, local functions, `switch` expressions, tuples, ranges (`a[1..]`), an index from the end (`^1`), `>>>`, `with` on a struct, `checked`, records, a nullable value type (`int?`, `E?`, a struct `S?`), primary constructors, delegate declarations, `throw` outside an `async` method, an operator on a class that is not `[ByVal]` | 🛑 `refused`. | An array is a static field with an initializer, or a `fixed` buffer. Write a private method, a `switch` statement, an explicit index. |
| A lambda that captures a local, a parameter or `this`, or names a constant local; a lambda with a block body | 🛑 `refused`. A lambda is a function, not a closure: nothing would hold what it captures. | Hand it what it needs as an argument, or write a static method. |
| `Func<>` and `Action<>` delegates, and the lambdas given to them | 🟠 Gap (2 rows): the C++ names a `Delegate` header that this tree does not have. | Use a function pointer (`delegate*<…>`), or an interface (typed `I?`; only a `static readonly` object can be passed through one, see [`memory.md`](memory.md)). |
| Collections, `foreach` over your own type, strings built at run time | No collection type exists: `List<>` and `Dictionary<,>` are unknown names. `foreach` works over arrays, spans and ranges of hand-written C++ only. A `string` can only be a literal or a `+` of constants: `$"…"`, `a + "x"` and `ToString()` are `refused`. | Use arrays, spans, fixed buffers and indexed loops. |
| A method of a struct that is not marked `readonly`, called on a `readonly` field, an `in` or `ref readonly` parameter or a `ref readonly` local. Also a getter, in a struct where a getter returns a field by `ref`. | 🛑 `refused`. C# would call it on a hidden copy; C++ would change the original. | Mark the member `readonly`, or call it on a local copy. |
| `extension(ref T x) { … }` with bodies in C# | 🛑 `refused`. An extension block is given a copy, so its members cannot change what they are called on. | Write them as `this ref T x` extension methods. |
| `r = ref other;` on a `ref` local | 🛑 `refused`. A C++ reference names one thing for good; the assignment would copy `other` into what `r` names. | Declare another `ref` local. |
| Fields without an initializer | They are not zeroed, as in C++. Reading a field that is never written is `refused` for an object on the stack and passes in silence elsewhere. Field initializers also run after the base constructor; in C# they run before it; no error. | Initialize every field. Do not read a field from a base constructor. |
| In a `[ByVal]` class: a `T?` handed to something declared `T`, or the reverse (an argument, a store, a `return`, an initializer, a cast, `??`) | 🛑 Refused, naming the place: nothing derefs, copies or takes an address behind the program's back. | Keep `T?` on both sides, or use a reference class, which is the default. |
| Two operands whose order matters (one changes what the other reads), in a place with no room for a temporary: the arguments of a function written in C++, a lambda body, a field initializer, an `=>` property | 🛑 `refused`. | Store the first operand in a local. Or give the member a block body. |
| `cells[i] = await F();` with `cells` an array field that something reassigns during the await | Compiles, and stores into the new array; C# stores into the old one. A field that never changes is unaffected. `i`, and a pointer the target goes through, are read before. No error. | Keep the field `readonly`, or take the array into a local first. |
| Identifiers written with `@`, names that start with `__`, named arguments out of parameter order | 🛑 `refused`. | Rename. Write arguments in the order of the parameters. |
| A list of values (`[1, 2]`, `new[] { 1, 2 }`) or `params` elements, anywhere but a static array's initializer or a native parameter | 🛑 `refused`: there is no array to hold them. | Keep them in a static array: it is indexed and walked as it stands, and handed on as the span of its elements. |
| Smaller recorded gaps, for example a type nested in a generic class named from outside it, a value assigned to `object` | 🟠 Gap: 35 causes in all, each with a key and a count. The holes named in the table above are among them. | Look the key up in [`../shapes.md`](../shapes.md). |

## Not there yet

| Item | Notes |
|---|---|
| A compiler backend that is not GNU | The switch exists (`--backend`). `gnu`, which covers gcc and clang, is the only choice. |
| Running workers and interrupt handlers beside the C# | The run gate (below) runs `async` code, waits on a word, pool objects and collected objects on the kernel, but no `[Worker]`, no interrupt handler and no byte signal. It also runs on the host, not on the target. |
| C# deciding overloads of native functions | A `[CppName]`, `[ExternC]` or `extern` overload set is still resolved by the C++ compiler. So is an operator that generic code reaches through a type parameter. |
| The remaining checks on reference classes | For example, the emitted class does not yet delete its copy operations. The list is in [`../byref.md`](../byref.md), step 4; see also [`memory.md`](memory.md). |
| Size parameters of templates (`template<size_t N>`) | C# has no way to write one. Such types take their storage from outside, or stay native. |

## How it is checked

- **Exact-text tests.** `dotnet test` on `tests/MinuteOS.Transpiler.Tests` runs 2041 tests: 602 single tests plus 1439 data rows, in 26 files. All pass. Most transpile a snippet and compare the emitted C++ with an exact string.
- **The shapes gate**, part of the same run. A *shape* is one line of C#. It is dropped into a small fixed program, transpiled on its own, and compiled with the host `g++ -std=gnu++17 -fsyntax-only -Wall -Werror`. Each row records what must happen. There are 1319 rows in 7 files: 1013 `ok`, 225 `refused`, 81 `gap`.
- **The run gate**, part of the same run. A row is one line of C#. It is run on .NET, and transpiled, compiled with the host `g++ -Os` and run under the address and undefined-behaviour sanitizers; both must print and return the same. Every row is a program on the kernel, so `async` code runs too, and the kernel's own C# runs beside its C++. There are 272 rows: 255 `same`, 17 `differs`. A `differs` row is a known difference with a key; the 6 keys are in [`../runs.md`](../runs.md).
- **Gap rows are debts with a name.** A gap row is a shape the transpiler accepts whose C++ does not compile, or warns. The gate fails if such a row starts to compile, so the list cannot go stale. The 81 rows have 35 keys. The largest are `declaration-order` (18), `generic-new` (5) and `library-type` (4).
- **The boot gate.** `eng/check-boot.sh` builds `samples/boot` (3 files, 950 lines) with the OS components, 13 C# files in all. It links the image with `-nostdlib` and boots it under QEMU. The image must print `RESULT:PASS`. CI requires both a gcc and a clang boot. A second boot under Renode is optional (`RENODE=<path>`).
- **Four more gates** are run by hand before a transpiler change is committed; the repository's `CLAUDE.md` lists them. They are a host `g++` syntax pass over the whole transpiled tree, a self-check of the IR (`CHECK_REFS=1`), a size comparison of the kernel against minuteOS 1.x, and a build through the `mn` driver (see [`build.md`](build.md)).
- **What the gates see little of:** workers and interrupt handlers that compile and do the wrong thing. The run gate has no row for them; only the boot sample runs any.
- **The record of gaps is not complete.** The rows are the gaps someone has met. The check of this page alone added 23.

## Read more

- [`../dialect.md`](../dialect.md): the contract of the dialect, with the attribute table and the library mappings.
- [`../emit-policy.md`](../emit-policy.md): what goes to the header and what to the `.cpp`.
- [`../transpiler-architecture.md`](../transpiler-architecture.md): how a source file becomes C++, phase by phase.
- [`../tac-ir.md`](../tac-ir.md): the intermediate form, the evaluation-order rules and their open debts.
- [`../shapes.md`](../shapes.md): the shapes gate and the table of gap keys.
- [`../runs.md`](../runs.md): the run gate and the table of known differences.
- [`../reverse-interop.md`](../reverse-interop.md): generating C# references from C++ headers.
- [`../byref.md`](../byref.md): reference classes and `[ByVal]`, and what is still owed.
- [`../design.md`](../design.md): the design narrative, including the async emission and the boot test.
