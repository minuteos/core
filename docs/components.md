# Components & targets — v2 model (design sketch)

v1's model (directory-as-component under `targets/<target>/`, `TARGETS +=`
chains in `Include.mk`, `-DC<name>`/`-DT<name>` feature defines, platform
contract via `#include_next`) was shaped by what GNU Make and separate C++
compilation could express. v2 owns the build driver and sees the whole program
at transpile time, so the model is redesigned rather than re-implemented.

## Concepts

- **Component** — a named C# source tree (plus optional native floor
  fragments: headers, linker fragments) with a manifest declaring its
  dependencies and the targets it supports. The whole-program transpile sees
  all selected components at once, so cross-component `[Init]`/`[Handler]`
  collection, dead-code elimination and frame-pool layout are global — no
  linker-section registries.
- **Conditional compilation** — the build's `C<name>` (component) and
  `T<name>` (target) markers, plus `DEBUG`/`TRACE`, are fed to the C#
  preprocessor as well as the native compiler, so `#if Ckernel` /
  `#if Tcortex_m3` select code in the dialect exactly as in v1 C++. Kept
  because the cases are real: a lower-order component conditionally supporting
  (and referencing) an optional higher-order one needs `#if C<higher>`, and
  target-specific code needs `#if T<target>`. Whole-program transpilation
  removes the registry machinery, not the need to conditionally include code.
- **Target** — a composition layer (board → MCU → core family → architecture)
  contributing: toolchain/arch flags, linker script fragments, the native
  floor headers, and *platform components* (C# implementations of platform
  contracts such as `Platform.Mono/Sleep`). Targets chain by naming a parent;
  resolution is in the driver (`mn`), declarative data, not make/XML logic.
  `os/targets/qemu-lm3s6965` → (implicit) `cortex-m3` → `cortex-m` is the
  first chain.
- **Platform contracts** — v1's `#include_next` platform headers become
  ordinary C# interfaces/static contracts that a target's platform component
  implements; unimplemented contract = transpile error, not a link surprise.

## Distribution

Designed package-first, shipped submodule-first:

- Every component/target manifest carries package-ready metadata (id, version,
  dependency ranges) from day one, so publishing later is additive.
- **MVP:** components resolve from the local tree and git
  submodules/checkouts, using the driver's existing restore/lock machinery
  (content-addressed cache, `minuteos.lock` — see `driver/dependencies.md`).
- **Later:** a registry feed (NuGet-compatible transport is the working
  assumption, since components are C# source packages); the resolver swaps
  fetch backends, the model doesn't change.

## Status

Sketch only — this document constrains the driver rework (`build.md`); the
first concrete manifest format lands with the `mn` driver work. The seed's
`os/` tree deliberately keeps the eventual shape (kernel/, boot/, targets/)
without a manifest format committed yet.
