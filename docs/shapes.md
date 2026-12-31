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
reference classes), transpiled on its own with the frame-ref
self-check on (`CHECK_REFS`: an async body no gate tree holds is checked
here), and compiled by GNU `g++` (`CXX` names another binary of it) with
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
| `property-place` | a parenthesized property is not seen as the target it is | |
| `value-init` | `{}` where nothing says its type: a `new()` taken into a temp ahead of the call it is an argument of | |
| `delegate` | a delegate maps to `Delegate<...>`: a local's header is not included, and this tree has no such header | |
| `array-null` | an array is a `Span`, which C++ neither compares with `NULL` or a pointer nor takes `NULL` into | |
| `params` | a class with no constructor of its own, derived from one whose constructor takes only `params`: C# calls it with nothing, where no call is written to refuse, and C++ has no default constructor | |
| `await` | an await the lowering does not reach prints as the `await(...)` macro | |
| `declaration-order` | what the header's order (`docs/transpiler-architecture.md`, "Where a header's text stands") leaves: two types, or two types nested in a class, that each name the other; a type, or a type nested in a class, that would have to pass something it names, though by a pointer, or something that brings a macro, such as a `[Peripheral]` holder; a nested type that names, outside a function body, a constant or a static it would pass; a public nested type that holds a private one; a nested type written in parts, the receiver of an extension block or a member of a `[Union]` class, declared below what uses it; a `[Constexpr]` member's value that names a `[Constexpr]` method of its class, a type nested further down or a `[Constexpr]` member that comes later; an enum member whose value is a later member of its enum | |
| `const-getter` | a getter whose body C++ takes for a change, in a way the transpiler does not judge, is still a const member function: one that hands on the `this` of a reference class as the pointer it is, or stores to an element of a buffer the object holds | |
| `library-type` | a type of the .NET library that the type map gives no C++ type is written by its C# name: an enum's constant, `decimal`, an interface as a parameter's type; an interface's member is written for whatever is bound to a type parameter, a number included, which has none | owed a refusal: the type map is asked by more than what emits |
| `string` | a `string` chosen by a conditional, compared with `==` or written verbatim (`@"..."`) is emitted as text C++ does not take, as is a member read off a literal; a `const string` member is a `constexpr` span, which is no literal type | |
| `default-struct` | `default` of a struct that declares a constructor is `{}`, which C++ gives no constructor to; a static field of such a struct is constructed the same way | |
| `partial-struct` | each part of a `partial struct` is emitted as a struct of its own | |
| `constexpr-twice` | a `[Constexpr]` constructor that writes a field again lists it twice among its initializers | |
| `generic-nested` | a type nested in a generic class is named from outside it without the class's type arguments | |
| `native-enum` | a native enum is left to its header: arithmetic on a plain C `enum`, and a constant 0 for an `enum class`, are what the header does not give | |
| `register-enum` | an enum as a register field's type: a member stored to it is shifted as the enum, and a read comes back as the register word | a constant 0 works |
| `generic-extension` | a member of a generic extension block names the block's type parameter, which its C++ function does not declare | |
| `generic-owner` | the teardown of a generic class that owns is defined without its template header | |
| `owned-conditional` | the teardown names an `[IfDefined]` owned field whether or not it is there | |
| `volatile-slot` | a `volatile` slot is no reference the slot floor takes | `handoff.md` |
| `interface-property` | a property declared in an interface is emitted as `getV()`/`setV()` there and as `V()`/`V(v)` in what implements and uses it | |
| `extension-property` | an extension property is not judged as the handoff its accessor call is: a pointer where the block takes an object is emitted as it stands, where a method call there is refused | |
| `interface-value` | an interface type written without `?` is emitted as a value of the abstract class | `byref.md` keeps `I?` as the spelling; the plain form is owed a refusal or the reference model |
| `nested-interface` | an interface declared in a class is not emitted, and its name stays in use | |
| `exception` | `[Exception]` includes `kernel/kernel.h` for its declaration macro, and this tree has no such header | kernel exception types |
| `packed-default` | the register-return wrapper of a `[Packed]` type declares one with no arguments, which a declared constructor takes away; its definition below the class repeats a default argument | |
| `boxing` | a value assigned to `object` is emitted as a conversion to `void*` | |
| `interface-async` | an interface's `Task` member is declared without the linkage arguments its implementations take, so they hide it instead of overriding it | |
| `generic-held` | a type parameter's value, an object or a pointer to C++, is printed as it stands where it is handed to what is declared a pointer or tested for `null`: that compiles where the argument is a pointer, and for an object C++ has neither a conversion nor a null. And a type that is written out for a value C++ deduced - a frame slot, a temporary's - still carries the type arguments Roslyn inferred (`Gw<Box>` for a `Gw<Box*>`) | the dialect takes no address behind the program's back, and an object is never null: `_at` there would compile both into something else. Owed a refusal C++ words itself, as `_made` does; the written type is owed the model's (`Held.Declared`) |
| `generic-new` | a type parameter `new T()` creates is given a pointer - a reference class, a `T?`: there is no object to make where it stands, and `T()` would be the null pointer, so `_made` has C++ refuse the instantiation | which members of a generic are instantiated is C++'s to know, so the refusal is its own: a check here either refuses what C++ never instantiates or misses what it reaches through another member |
| `native-conversion` | a conversion a native stub declares into an emitted class is written as nothing, C++'s own: but C++ has none to an emitted class, whose constructors are `explicit` | owed a refusal at the declaration |
| `generic-async` | the entry of a generic `async` or `Task` method is declared in the class without its template header | |
| `lambda-frame` | in a framed `async` method a lambda's own parameter is printed as a slot of the frame | |
| `stackalloc-span` | a `stackalloc` taken as a `Span` is a local array, which has no `Length` | |
| `float-literal` | a `float` literal with no decimal point keeps its `f`, which C++ reads as a suffix of an integer | |
| `fixed-size` | a fixed buffer's size is printed as written, for the model binds no name in it: a native constant there keeps its C# name, and a `char` that is no byte is not refused (`'é'` does not compile; `(char)300` is cut) | |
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
  C++ compiled and ran its operands in another order. That is the run
  gate's to see (`runs.md`).
- **Whole-program effects.** Each row is transpiled alone.
- **The cross toolchains.** The host compiler stands in for them; the boot
  gate builds with the real ones.
