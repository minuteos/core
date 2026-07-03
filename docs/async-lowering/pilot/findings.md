# Round-trip pilot: porting `kernel/Timeout` to C#

Goal: take a representative real kernel value type, port it to C# as faithfully as
possible, run it through the transpiler, and record exactly what breaks. This
turns "can we replace a native pair with a C# port" from an estimate into facts.

`Timeout.generated.txt` is the verbatim transpiler output. The C# source is in the
`_Dump` harness used to produce it.

## What worked

- **Namespaces** — `namespace kernel { ... }` in both header and `.cpp` (the B
  change). Qualified definitions land in `kernel::`.
- **The out-of-line `.cpp` path is solid.** `Pending(mono_t at)` — with `if`,
  compound assignment, member calls, multiple returns — transpiled correctly and
  completely.
- **Parameter overloads** — `MakeAbsolute()`/`MakeAbsolute(t)`,
  `Pending()`/`Pending(t)`, `Relative()`/`Relative(t)` all came through. C++
  overloads on parameters, so these are *not* a blocker (unlike a return-type
  overload, which C# can't express at all — see PeriodicWakeup below).

## What broke (priority order)

### 1. Header inline-body translator drops everything but return/expr/local-decl — FIXED
**Resolved.** Statement bodies now go to the `.cpp` (the full translator); only
expression-bodied members and empty blocks are inlined in the header, and the
header expression translator gained assignment/element-access. The cases below
now emit correct definitions. Original symptom, for the record:

The header inlines any method/ctor with a body of <= 2 statements, using a
*separate, impoverished* statement translator. It silently turns unsupported
statements into comments:

- `Timeout() { value = 0; }` → `Timeout() { /* value = 0 */; }` — **ctor emptied,
  field uninitialized.**
- private `Timeout(mono_t v) { value = v; }` → `{ /* value = v */; }` — same.
- `MakeAbsoluteImpl` inline body with an `if` early-return →
  `{ /* if (...) {...} */ return ...; }` — **branch logic lost.**

This is the single highest-impact bug: most ported classes have small bodies that
assign fields or branch, and they come out wrong but compiling. The impl
translator already handles all of this correctly (see `Pending`).

**Fix:** stop using the second translator. Only inline a body that is a single
`return expr;`/expression the header fully supports; push everything else to the
`.cpp` (where the real translator runs). Smaller, safer, and removes the duplicate
translator's exposure entirely.

### 2. Operator overloads are dropped
`public static bool operator <(...)` produced no output — `OperatorDeclarationSyntax`
is not handled. `Timeout` relies on `<`, `>`, `==`, `!=`, `||`. Needs an
`operator` emission path (header decl + `.cpp`/inline def).

### 3. `static` + expression-bodied property → invalid C++ — FIXED
`static mono_t MonoClocks => 0;` emitted `static mono_t MonoClocks() const` — a
static member function cannot be `const`. The `const` suffix is now suppressed for
static accessors (getters and out-of-line property defs), kept for instance ones.

### 3b. Property read/write as getter/setter calls — FIXED
A property maps to a C++ getter/setter method, so a read now emits `Now()`, a write
`Level = x` emits `Level(x)`, and a compound write `Level += 1` emits
`Level(Level() + 1)` (static properties too: `Base()`).

### 3c. Non-mutating methods can be const — FIXED
A `[Const]` method (or a C# `readonly` method on a struct) now emits a C++ const
member function on both the declaration and the definition, so it is callable on a
const/constexpr object. (General automatic const inference is still not attempted.)

### 4. Primitive type fidelity / typedefs
A C# `using MonoT = System.UInt32;` alias resolves to `UInt32` before the type map
sees it, so it maps to `unsigned`, not `mono_t`. There is no way to preserve the
`mono_t` typedef from a C# alias. Options: map a dedicated C# struct to `mono_t`,
or accept the underlying builtin and rely on it matching the typedef's underlying
type (fragile if `mono_t` is ever not `unsigned int`). Also: includes for the real
types (`<kernel/mono.h>`) are not pulled in, because the types resolved to builtins.

### 5. Not attempted (known, expression/declaration coverage)
`constexpr`, templates (`Microseconds<T>`), `friend`, free-standing globals
(`extern ResetCause resetCause;`), and the `throw`→`ASSERT`/`try`-dropped statement
gaps. `Timeout` also uses `static constexpr` data members and a `constexpr`
converting ctor — `constexpr` is currently approximated/ignored.

## Separately: PeriodicWakeup can't round-trip yet
It has two methods named `Next` differing only by return type (sync `mono_t` vs
async) — C# cannot express that overload, so the source itself won't compile as-is.
(The suspend-primitive blocker below is now resolved; the delay would lower fine.)

### Suspend primitives — FIXED (#4)
`await Async.DelayMs(x)` / `SleepMs` / `Yield` / `DelayUntil` etc. now lower to a
direct scheduler suspend — `_drSuspend(&f.__async, _ASYNC_RES(arg, AsyncResult::Kind))`
— instead of a child call. The C#→kind map is configurable
(`TypeMap.SuspendIntrinsics`, default surface `kernel.Async.*`). Validated against
the real scheduler: kernel sanity test 35 (a generated method delays 5 ms, yields,
and resumes correctly). `Reference8.GeneratedSuspendPrimitive.cpp` is the verbatim
output under test.

## Verdict and recommended next steps

A *random* pair: no. The async control-flow engine and the out-of-line `.cpp` path
are solid, and namespaces/ctor-init (B) removed the link blockers, but real classes
still hit the header inline translator, operators, and `constexpr`/templates.

Highest-leverage fixes, in order:
1. **Header inline bodies** — only inline trivial single-expression returns; route
   the rest to the real `.cpp` translator. (Fixes #1; biggest correctness win.)
2. **Operator overloads** — emission path.
3. **Static accessor `const` suffix** — small correctness fix (#3).
4. **Suspend primitives** (`Delay`/`Sleep`/`WaitMask` → `async_*`) — unblocks real
   async classes like PeriodicWakeup.
5. `constexpr` passthrough; then templates.
