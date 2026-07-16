# Components & targets — v2 model

v1 crossed two concerns into one directory grid: a component's code was sharded
across target dirs (`targets/all/kernel`, `targets/host/kernel`,
`targets/cortex-m/kernel`) and merged most-specific-first, because C++ had no
other way to specialize a component per platform. v2 owns the driver and the
language, so the two concerns become two independent axes.

## The two kinds (distinct, by design)

- **Component** — a code tree. The unit that actually contributes C# (and any
  residual native floor fragments). Declares which *other components* it needs.
  Emits a `C<name>` preprocessor marker when active.
- **Target** — a codeless composition node: a named set of dependencies (parent
  targets + components to activate) plus the toolchain/machine settings (arch
  flags, toolchain prefix, linker script). Emits a `T<name>` marker when active.
  A target carries no `.cs` of its own — its platform code lives in components.

Both project their marker into the C# preprocessor *and* the native compiler
(see `#if C…`/`#if T…` below), which is the only coupling between the axes.

## Directory layout

A **lib root** (a repo/package; `core` itself is one, a project may add more) has:

```
components/
  base/
    component.yaml            # requires: []
    *.cs
  kernel/
    component.yaml            # requires: [base]
    Kernel.cs                 # target-independent
    targets/                  # by-convention target-specific code (see below)
      cortex-m/Platform.cs    #   compiled only when cortex-m is active
      host/Platform.cs
targets/
  cortex-m/
    target.yaml               # settings: arch flags, toolchain prefix
    ld_symbols.h, *.ld        # native/machine assets (not .cs)
  cortex-m3/  target.yaml     # requires: [cortex-m]
  qemu-lm3s6965/ target.yaml  # requires: [cortex-m3], ld-script
```

Two independent trees: `components/` (code) and `targets/` (machines). No more
(target × component) cross-product; no `all/` pseudo-target — always-on code is
just a component everything requires (e.g. `base`).

## One tree per component, with a target-subtree convention

A component is **one tree**; target variation is normally expressed in C#
(`#if Tcortex_m3`). But a component heavy in target-specific code can instead put
that code under `<component>/targets/<target_name>/`, and the driver includes a
`targets/<t>/` subtree **only when `<t>` is an active target**. Everything under
`<component>/targets/` whose directory name is not an active target is excluded.

This keeps target-heavy components (a HAL, the platform layer) from becoming a
sea of `#if` files, while the default — flat `.cs` with occasional `#if` — stays
simple. The convention is purely a **driver source-collection rule**; the
transpiler still just receives a file list and is target-agnostic.

## Manifests (YAML)

`component.yaml` — name is the directory:
```yaml
requires: [base, io]          # other components (transitive)
settings:                     # optional bag contributions (toolchain-agnostic)
  gcc.cxx-flags: [-fno-threadsafe-statics]
native: [native]              # optional: dirs added to the C++ include path
                              #   (the residual floor + generated tree)
```

`target.yaml` — name is the directory:
```yaml
requires: [cortex-m]          # parent targets (chain)
components: [cortex-hal]      # components this target activates
settings:
  gcc.toolchain-prefix: arm-none-eabi-
  gcc.arch-flags: [-mcpu=cortex-m3, -mthumb]
  gcc.ld-script: link.ld      # resolved against the target dir
```

Dropped from v1: `include-dirs`/`source-dirs`/`pch` (per-TU C++ notions the
whole-program transpile doesn't need — `native:` covers the floor); per-component
`steps` (the pipeline is fixed; a codegen-bundling escape hatch can return
later). `MakeImport` (Include.mk back-compat) is deleted outright.

## Resolution (what the driver computes)

1. **Target chain**: resolve `target` → parents transitively (parents-first).
   No `all` special-case.
2. **Components**: the union of each active target's `components:` and the
   project's, resolved transitively over `requires`. One component name → one
   directory (first lib root wins; project overrides libs).
3. **Sources**: for each active component dir, all `*.cs` recursively, minus any
   `targets/<t>/` subtree whose `<t>` is not active.
4. **Markers**: `C<name>` per resolved component, `T<name>` per resolved target
   (+ `DEBUG`/`TRACE`), fed to both the transpiler (`#if`) and the native
   compiler.
5. **Settings**: target-chain then component then project maps merged into the
   bag (scalars most-specific-wins, lists accumulate) — as today.
6. **Native include path**: component `native:` dirs + target machine assets.

This replaces the `ProjectLayout`/`ComponentResolver`/`BuildConfiguration`
cross-product logic; the target-chain and settings-bag mechanics survive largely
intact.

## Distribution

Packages are declared by **name** (`core` is implicit in every project); the `sources:` map locates them
(`github:owner/repo[@ref]`, `git:url[@ref]`, or a directory — see
`driver/packages.md`). Because the package lives at a **well-defined root**
(`components/` + `targets/` at the repo root, manifest-ready root files beside
them), a git dependency is fetched by SHA-pinned **sparse partial clone**: only
the package root is downloaded, never the rest of the repository. Referencing
`github:minuteos/core@main` pulls the OS components (~35 KiB) without the
transpiler/driver source that shares the monorepo (~500 KiB+). A future
user-level sources file and registry layer under the project map without
changing declarations; NuGet-style source packages remain a possible later
transport.

## Deferred

- **Platform contracts** — how a target *guarantees* it provides the platform
  surface a component needs (v1's `#include_next platform.h` + `config.h`
  `#error`). The v2 answer (a C# contract a platform component implements,
  transpile-time enforced) needs its own pass and depends on unfinished
  transpiler work. Until then, a missing platform component surfaces as an
  ordinary unresolved-symbol transpile error.

## Status

**Implemented.** The repo tree uses this layout (kernel, cortex-m,
platform-emu; the cortex-m → cortex-m3 → qemu-lm3s6965 chain) and the `mn`
driver resolves it: manifest loading, target chains, component activation,
`targets/<t>/` subtree filtering, marker derivation, native include dirs, and
component-prefixed emit paths. The v1 grid resolver and `MakeImport`/`migrate`
are deleted. A project consisting of a `minuteos.yaml` (core implicit,
`target: qemu-lm3s6965`, `components: [kernel]`) and the app sources builds
with `mn build` into the QEMU-bootable image — the kernel's `component.yaml`
carries the transpile settings, the target chain carries the toolchain.
`eng/check-boot.sh` remains the driver-independent gate (explicit roots via
`minute-cs`). Still open here: platform contracts (deferred) and the
distribution/registry future.
