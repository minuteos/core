# Shapes: what the transpiler accepts must compile

The unit tests pin emitted text. Text can be pinned and still not compile:
every review of the transpiler found shapes it accepted and no C++ compiler
would, by writing probes, compiling them, and throwing the probes away. The
shapes gate keeps them.

## The gate

`ShapeTests.Shapes_BehaveAsRecorded` (in `dotnet test`) runs every row of
`tests/MinuteOS.Transpiler.Tests/Shapes/*.shapes`. A row is a record, a
space, and one line of C#, placed at `/*SHAPE*/` in the world of the same
name (`sync.world`, `async.world`, `unit.world`, and `ref.world` for
reference classes), transpiled on its own, and
compiled by GNU `g++` (`CXX` names another binary of it) with
`-fsyntax-only -Wall -Werror` against the real native headers and the
transpiled kernel. The record says what happens:

| Record | Meaning |
|---|---|
| `ok` | transpiles, and compiles without an error or a warning |
| `refused` | the transpiler says no |
| `gap(key)` | the transpiler accepts it and the C++ does not compile, or warns |

The gate fails when a row does anything but what it records, and names the
row and what it did instead; the units stay in the directory it prints. That
holds in both directions: an `ok` row that stops compiling is a regression,
and a `gap` row that starts compiling has to be promoted to `ok`, so the list
cannot go stale. A row that is not C# is `invalid`, which no record accepts.
The gate compares the record only: not the words of a refusal, and not which
diagnostic a gap ends in.

A world holds the vocabulary its rows share, and the gate compiles it on
its own first: a shape that does not compile belongs in a row, not in the
world. `natives.h` is the native side of what the worlds bind with
`[CppName]`. A new world is a `name.world` with the marker and a
`name.shapes` beside it.

The records were taken with g++ 13. A compiler that asks a new question
shows as `ok` rows turning into gaps with no change to the transpiler.

## The gaps

A gap is a debt with a name, and the goal is none. A cause is closed in one
of two ways: the transpiler emits the shape explicitly (the flat subset,
`transpiler-architecture.md` ground rules), or, where the lowering is owed a
design, it refuses the shape and says what to write instead. Either way its
rows leave this table.

The key says which root cause a row waits on,
so the number per key is the size of that debt. A key is the reading of
whoever filed the row; the gate checks only that this table names it:

| Key | Root cause | Owed by |
|---|---|---|
| `setter-value` | an assignment to a property is a setter call, which has no value | |
| `property-place` | a parenthesized property is not seen as the target it is | |
| `value-init` | `{}` where nothing says its type: a `new()` taken into a temp ahead of the call it is an argument of | |
| `delegate` | a delegate maps to `Delegate<...>`: a local's header is not included, and this tree has no such header | |
| `bcl` | a library call with no mapping passes through as written: a member of a primitive, an enum (`HasFlag`) or a string literal, a `Math` or `BitOperations` function | |
| `array-null` | an array is a `Span`, which C++ compares with neither `NULL` nor a pointer | |
| `array-length` | an array's `Length` is emitted as `Count()`, which `base/Span.h` does not have, or as `countof(...)`, which nothing defines | |
| `array-span` | a static array is a C array, which C++ does not take for the `Span` an array or span parameter or local is | owed with the conversions C# makes by itself (`transpiler-architecture.md`) |
| `params` | a class with no constructor of its own, derived from one whose constructor takes only `params`: C# calls it with nothing, where no call is written to refuse, and C++ has no default constructor | |
| `mapped-include` | a mapped function or type whose header nothing includes: `<algorithm>`, `<cstdlib>`, `<math.h>`, and `Timeout` in a file with no `async` method | |
| `await` | an await the lowering does not reach prints as the `await(...)` macro; `x ??= await F()` on a local keeps the C# operator | |
| `declaration-order` | code in a class names a type its file declares further down, in its own namespace block or another: a one-line body, a getter, an indexer, a constructor, a member of a generic type, a base class, an enum as a member's or a signature's type, a fixed size, an initial value, a default argument, a `[Constexpr]` body used before its definition | owed one fix: type definitions ordered by what they need, every body defined below them |
| `const-getter` | a getter is a `const` member function, whatever its body does | |
| `string` | a `string` chosen by a conditional, compared with `==`, joined with `+` or written verbatim (`@"..."`) is emitted as text C++ does not take | |
| `default-struct` | `default` of a struct that declares a constructor is `{}`, which C++ gives no constructor to | |
| `constexpr-twice` | a `[Constexpr]` constructor that writes a field again lists it twice among its initializers | |
| `generic-nested` | a type nested in a generic class is named from outside it without the class's type arguments | |
| `native-enum` | a native enum is left to its header: arithmetic on a plain C `enum`, and a constant 0 for an `enum class`, are what the header does not give | |
| `register-enum` | an enum as a register field's type: a member stored to it is shifted as the enum, and a read comes back as the register word | a constant 0 works |
| `nullable-value` | `T?` of an enum is emitted as `T`: nothing holds its `null` | |
| `generic-extension` | a member of a generic extension block names the block's type parameter, which its C++ function does not declare | |
| `generic-owner` | the teardown of a generic class that owns is defined without its template header | |
| `owned-conditional` | the teardown names an `[IfDefined]` owned field whether or not it is there | |
| `volatile-slot` | a `volatile` slot is no reference the slot floor takes | `handoff.md` |
| `interface-property` | a property declared in an interface is emitted as `getV()`/`setV()` there and as `V()`/`V(v)` in what implements and uses it | |
| `interface-value` | an interface type written without `?` is emitted as a value of the abstract class | `byref.md` keeps `I?` as the spelling; the plain form is owed a refusal or the reference model |
| `nested-interface` | an interface declared in a class is not emitted, and its name stays in use | |
| `exception` | `[Exception]` includes `kernel/kernel.h` for its declaration macro, and this tree has no such header | kernel exception types |
| `packed-default` | the register-return wrapper of a `[Packed]` type declares one with no arguments, which a declared constructor takes away; its definition below the class repeats a default argument | |
| `boxing` | a value assigned to `object` is emitted as a conversion to `void*` | |
| `interface-async` | an interface's `Task` member is declared without the linkage arguments its implementations take, so they hide it instead of overriding it | |
| `generic-held` | a type parameter is whatever its argument makes it, an object or a pointer, and only its member access takes either (`_at`): handed to a declared pointer, or compared with `null`, it is printed as it stands; and where C++ deduces it as a pointer and Roslyn inferred the object, what stands inside another type is read as the object (`Wrap(p).f` of a `Gw<T>` prints `.`) | the handoff of a type parameter's value converts through the same `_at`; the model (`Held`) carries what C++ deduces through constructed types |
| `native-conversion` | a conversion a native stub declares into an emitted class is written as nothing, C++'s own: but C++ has none to an emitted class, whose constructors are `explicit` | owed a refusal at the declaration |
| `generic-new` | a type parameter `new T()` creates is given a pointer - a reference class, a `T?`: there is no object to make where it stands, and `T()` would be the null pointer, so `_made` has C++ refuse the instantiation | a refusal where the type argument is given, which waits for the type arguments C++ deduces to be the model's (`generic-held`) |
| `generic-async` | the entry of a generic `async` or `Task` method is declared in the class without its template header | |
| `unsafe-cast` | `BitConverter`'s bit casts map to `unsafe_cast<>`, which this tree does not have | |
| `lambda-frame` | in a framed `async` method a lambda's own parameter is printed as a slot of the frame | |
| `sequence-warning` | defined since C++17, but g++'s `-Wsequence-point` still questions it; the build only warns | |

`grep -ho '^gap([a-z-]*)' tests/MinuteOS.Transpiler.Tests/Shapes/*.shapes | sort | uniq -c`
counts them.

A gap closes one of two ways: the shape compiles (the row becomes `ok`), or
the transpiler refuses it (the row becomes `refused`). Either is an honest
end; a row left as a gap is a construct that fails or warns in the user's
C++ compiler, not in ours.

## What goes in

Whatever a review or a fix compiles to see what it does. A probe that was
worth writing is worth a row: the next review starts from the corpus instead
of rediscovering it.

## What it does not see

- **A shape that compiles and is wrong.** Evaluation order was one: the
  C++ compiled and ran its operands in another order. Seeing that takes
  running the C# and the C++ and comparing, which this gate does not do yet.
- **Whole-program effects.** Each row is transpiled alone.
- **The cross toolchains.** The host compiler stands in for them; the boot
  gate builds with the real ones.
