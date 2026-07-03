# Reverse interop: C++ headers → C# reference assembly

The `generate-refs` command parses minuteOS C++ headers (via CppAst/libclang) and
emits a C# reference assembly so C# code can reference the existing native codebase
with IntelliSense — and, crucially, so the **forward** transpiler recognizes native
functions and emits the right interop calls.

## The loop that matters

```
  C++ header                          generated C# ref            forward transpiler output
  ----------                          ----------------            -------------------------
  namespace hw {                      namespace hw {              async_res_t Driver::_Use_body(...) {
    class Radio {                       class Radio {               ...
      async_res_t ReadReg(               Task<int> ReadReg(          radio.ReadReg(&f.__async.callee, 5);
        AsyncFrame**, int reg);            int reg);                 ... _drSuspend / _drComplete
    };                                 };                          }
  }                                  }
```

1. **Reverse:** a minuteOS async method (`async_res_t M(AsyncFrame**, args)`) becomes
   a C# `Task<T> M(args)` — the `AsyncFrame**` is dropped and the `async_res_t` return
   becomes `Task`. Namespaced classes/enums/typedefs/functions are emitted inside the
   matching C# namespace.
2. **Forward:** transpiled C# that `await`s `radio.ReadReg(5)` sees a *metadata*
   Task-returning method (from the reference assembly), classifies it as a **native**
   async child, and re-adds the callee slot: `radio.ReadReg(&f.__async.callee, 5)`,
   suspending via `_drSuspend` and completing via `_drComplete`.

Validated end to end (`RoundTrip_NativeAsync_HeaderToRefToNativeAwait`): parse a
header, generate + compile the reference assembly, then forward-transpile against it
and check the native-await lowering. (The test needs libclang; it runs fully where
the native library is present.)

## Fixes that made the loop work
- **Namespaces were not traversed** — the generator only walked top-level
  `compilation.Classes`, so everything in `namespace kernel` (i.e. all of minuteOS)
  was silently dropped. It now recurses `compilation.Namespaces` into C# namespace
  blocks.
- **Async detection was a brittle string match** on the `AsyncFrame**` parameter's
  display name; it missed real signatures, so async methods came out as their raw
  `async_res_t`→`int` return instead of `Task<int>`. It now checks the parameter type
  structurally (pointer-to-pointer-to-AsyncFrame).

## Validated at scale: the whole kernel tree

`generate-refs` over the real `minuteos/lib` `targets/all/kernel` headers (with
`targets/host` first on the include path so `#include_next` resolves the platform)
now produces a **compiling** reference assembly — `Scheduler`, `Task`, `Timeout`,
`PeriodicWakeup`, the enums, typedefs and free functions, with doc comments carried
over (`docs/pilot/kernel-refs/Reference.generated.cs` is the verbatim output).
Forward-transpiling an `await` against that assembly emits the correct native
lowering (`kernel::Scheduler::CallStatic(&f.__async.callee, ...)`).

The governing policy that got it there: **never emit invalid C#** — the reference
assembly covers the accessible, representable surface and skips the rest:
- private members (invisible from C#) and template methods/free functions (no single
  C# signature) are skipped;
- any signature whose mapped types are not valid C# (member function pointers,
  anonymous unions, `std::` types, variadic `Args...`, bare references to template
  classes) skips the member;
- class references are namespace-qualified (`kernel.Scheduler`); non-type template
  parameters keep only their identifier; enum items use their computed numeric
  values; overloads that collapse to one C# signature are deduped (defaults
  excluded from the identity); `const` is reserved for C# primitive types, other
  static constexprs become `static readonly`; ref parameters drop C++ default values.

## Known rough edges (reference-quality, not blockers)
- A `mono_t` field maps to `long` (via the type map) while a `mono_t` struct alias is
  also generated — harmless duplication for a reference assembly.
- The async result type is always `Task<int>` (a void async and an int async both
  return `async_res_t`, indistinguishable from the C++ signature). Fine for awaiting;
  a doc/attribute could refine it later.
- ~~`async_once` functions not detected~~ — **implemented.** An `AsyncFrame&` first
  parameter maps to `Task`/`Task<T>` with a `[MinuteOS.Attributes.AsyncOnce]` marker
  (the attribute is defined in the generated source). The forward transpiler reads
  the marker from metadata and lowers the await distinctly: the once function is
  called with the *awaiter's* frame (it has none of its own), the awaiter registers
  as the suspension leaf (`_drSuspend`), and on resume reads `waitResult` — never
  re-calling. A bare Task forwarder passes `__caller` straight through (frameless).
  Runtime-validated against the real scheduler: a transpiled frame awaits the real
  macro-generated `PeriodicWakeup::Next` (delay) and a real `WaitMask` satisfied by
  another task — exercising the scheduler's `wait.frame`/`waitResult` path composed
  with direct resume (kernel sanity tests 38/39, Reference11). Note: a mask wait
  resolves to a bool (satisfied vs timed out), matching native `await_mask` semantics.
  In the kernel refs specifically, the two real `async_once`s are still skipped for
  independent reasons: `PeriodicWakeup::Next` collides with the sync `Next()`
  (return-type overload — C# can't hold both) and `Task::Switch` takes an
  `AsyncDelegate<>` (unusable bare template).
