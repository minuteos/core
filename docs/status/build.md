# The build driver, components and targets

*Last checked against the code: 25 December 2026.*

`mn` is the command-line tool that builds a minuteOS 2 project. It reads the
project's `minuteos.yaml`, works out which components (directories of C# code)
and targets (descriptions of a machine, with no code) take part, runs the
C#-to-C++ transpiler inside its own process, and then compiles and links with
gcc or clang. It can also start the image in an emulator. It carries a debug
adapter and debug-probe support taken over from an earlier standalone tool.

**In short:** building a project for the emulated machines works and is checked
in CI with both toolchains; running it through `mn run` is checked by hand. One
defect can delete source files (first row of "Known limitations"). The flash,
debug and trace commands came with the earlier tool and have unit tests only,
and some pages of `docs/driver/` still describe that tool.

## What works

| Capability | State | Notes |
|---|---|---|
| `mn build` | works | Transpiles all C# in one pass, compiles each generated `.cpp`, links `out/<configuration>/<name>.elf`. `-c` picks one configuration; without it, all are built. |
| Components and targets | works | A component is a directory of C# with a `component.yaml` (`requires`, `native`, `settings`). A target is a `target.yaml` with no code: parent targets, the components it switches on, and settings. Files under `<component>/targets/<name>/` are compiled only when target `<name>` is active. |
| Settings and profiles | works | Toolchain flags live in one key/value map, merged from the target chain, then the components, then the project. `config:` is `Release` (default; gcc `-Os`, clang `-Oz`), `Debug` (`-Og`) or `Trace`. Each active component and target defines a symbol (`Ckernel`, `Tcortex_m3`) that C# `#if` and the C++ compiler both see. |
| Toolchains: gcc and clang | works | gcc (`arm-none-eabi-`) is the default. Adding the `clang` target to a configuration's `targets:` switches to `clang++`, `ld.lld` and the `llvm-*` tools. |
| Incremental builds | partial | A second build with no changes runs no compiler. `--hash` compares content instead of timestamps; `-w` rebuilds when files change (not tested). `-n` lists steps without building, but for C# sources its list is wrong: it shows a link when nothing changed and no compile after an edit. |
| Packages and `mn restore` | works | A package is a repository with `components/` and `targets/` at its root. `sources:` says where each comes from: `github:owner/repo[@ref]`, `git:url[@ref]`, a directory, or `none`. `core` is part of every project without being listed. `mn restore` downloads only the package part of a repository and pins branches in `minuteos.lock`. |
| `mn run` | works | Builds, then starts the image: directly on the build machine, or through a `Run` step (`qemu` or `renode`) declared in the project configuration. Run by hand before each transpiler change; CI builds through `mn` and starts the emulator itself. |
| `mn info`, `mn graph`, `mn clean`, `mn vscode` | works | Show the resolved configuration, show the build steps, delete `out/`, write `.vscode/` files. Every build also writes `compile_commands.json` for clangd. `mn vscode` and that file have no automated test. |
| Extra build steps | partial | `gcc:objcopy` (bin, hex), `disassembly`, `size-report`, `git-version`, listed under `steps:` in a configuration. The first three worked when run by hand for this page; no test runs them. |
| `shell`, `transform`, `sub-build` steps | partial | In the code and in the docs. No test runs them. |
| Use as a library | works | `MinuteOS.Build` runs a build from your own C# program, which can register its own steps. |
| Mistakes caught when the project loads | refused | An unknown component, components that require each other in a circle, an unknown configuration and unknown keys in `minuteos.yaml` each stop the build with a message. |
| `mn new <name>` | partial | Creates a project that builds and runs, but it is a C++ "hello" for the build machine, not a C# project. |
| `mn flash`, `mn erase`, `mn debug`, `mn power` | partial | Run a `Device` step from the project, or commands built from settings for a Black Magic Probe, a J-Link or an STLINK-V3PWR power supply. Tests cover how the command lines are built. No check uses a real probe. |
| `mn dap`, `mn trace` | partial | A Debug Adapter Protocol server for editors (GDB against QEMU, Renode, a Black Magic Probe or an ST-Link), and readers for the trace files it records. The parsers and the file format have unit tests. The end-to-end script does not run in this repository; the ST-Link part is marked experimental. |
| `mn test` | partial | Finds test suites under `<component>/tests/<suite>/`, but needs a component named `testrunner`, and neither `core` nor `pal` has one. |

## Known limitations

| What you will hit | What happens | What to do instead |
|---|---|---|
| **A build can delete source files** | `mn` records every source file it scans as an output, and deletes recorded outputs that the next build no longer produces. So a source that leaves the build is deleted from disk, with "Build succeeded": after `sources:` is pointed elsewhere (files vanish from the package cache or from the checkout), after a component is dropped from `components:`, after `source-dir` is changed. A defect, found while this page was checked. | Run `mn clean` before you change `sources:`, `components:`, `targets:` or `source-dir`. Keep your sources committed. |
| `mn new` gives a C++ project | `mn build && mn run` prints "hello from minuteos" from `src/main.cpp`. | For C#, replace `src/main.cpp` with `.cs` files and edit `minuteos.yaml`: `components: [kernel]`, a configuration with `targets: [qemu-lm3s6965]`, and a `qemu` step with `phase: Run`. |
| Building before `mn restore` | A warning, `Missing packages: core`, then the build goes on and fails at the first component it cannot find. | Run `mn restore`. Or point `sources:` at a checkout (`core: ../core`) before the first build; mind the row above. |
| C# on the `host` target | With the kernel, the transpiler stops: `The name 'Platform' does not exist`. Without it, the link fails with `undefined reference to 'main'`. There is no startup or platform code for the build machine. | Build C# for an emulated machine. |
| `steps:` in a `target.yaml` | Ignored without a message. `mn run` then executes the ELF as a host program, and `mn flash` finds no `flash` step. `docs/driver/device.md` and `configuration.md` still show steps on a board target. | Put `Run` and `Device` steps in the project's configuration or in `defaults`. |
| Keys from the earlier tool | `dependencies:` in `minuteos.yaml` stops the load. `defines`, `include-dirs`, `source-dirs` and `steps` in a `component.yaml` are ignored without a message. | Use `packages:` and `sources:`; in a component use `requires`, `native` and `settings`. |
| A misspelt target name | No error. A target without a directory is a bare marker, so the build uses the host compiler. | Check the chain with `mn info`. |
| A machine with no platform component | The transpiler reports `The name 'Platform' does not exist`. Nothing checks up front that a target supplies the timer and sleep code the kernel calls. `mn init` writes exactly such a project. | Use a machine target that switches on a platform component. Start from `mn new`, not `mn init`. |
| A custom step with the `mn` command | `mn` loads no plug-ins: an unknown step name is skipped with a warning. | Host the build in your own program through the library. |
| `docs/driver/` pages | Some still describe the earlier tool: a command called `minuteos`, a `migrate` command, an `examples/` folder, steps declared on a board target. None of these are in this repository. | Start from [Getting started](../driver/getting-started.md), which is checked against the code. `mn --help` lists the real commands. |

## Not there yet

| Item | Notes |
|---|---|
| A check that a target provides the platform code a component needs | Deferred. It is to be a C# contract checked by the transpiler. |
| A generated `.csproj` for IDEs | The design calls for one, written by `mn` and never committed. Nothing in the driver writes one yet. |
| Package versions, a registry, a per-user sources file | Packages are found by name only. |
| An installable `mn` | The project file can pack a .NET tool or publish a single native binary. No workflow in the repository releases either. |
| ST-Link debugging and current measurement on real hardware | The docs mark both as not verified on hardware. |

## How it is checked

- `dotnet test` runs `tests/MinuteOS.Build.Tests`: 220 test cases in 35 files, all passing. They cover project loading, target chains, component resolution, package sources, the lock file, the build cache, and the parsers of the debug stack.
- `eng/check-boot.sh` builds the boot sample through `mn build`, once with gcc and once with clang, and boots each image in QEMU itself, not through `mn run`. CI fails unless both report `OK`.
- The `pal` package's CI builds a project from two packages through `mn` and runs it on Renode. See [`hardware.md`](hardware.md).
- The repository's working rules ask for one more run by hand before a transpiler change: a project made by `mn new`, the boot sample as its source, the QEMU target, and `mn run` printing `RESULT:PASS`.
- No check uses a debug probe, a power supply or a physical board.

## Read more

- [`../build.md`](../build.md): why `mn` is its own tool and not MSBuild.
- [`../components.md`](../components.md): the component and target model.
- [`../driver/packages.md`](../driver/packages.md): packages, sources, the lock file.
- [`../driver/build-model.md`](../driver/build-model.md): the task graph, incremental builds, the step list.
- [`../driver/getting-started.md`](../driver/getting-started.md): a first project, step by step.
- [`../driver/configuration.md`](../driver/configuration.md): the YAML files. Partly out of date; see the limitations above.
- [`../driver/device.md`](../driver/device.md) and [`../driver/trace.md`](../driver/trace.md): flash, debug, the debug adapter, trace recordings.
- [`../driver/writing-a-step.md`](../driver/writing-a-step.md) and [`../driver/programmatic.md`](../driver/programmatic.md): extending and embedding the build.
- [`../driver/README.md`](../driver/README.md): index of the driver records.
- [`transpiler.md`](transpiler.md): what the transpile step accepts and emits.
