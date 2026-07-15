# Build driver — decision record

**Decision: an integrated, handwritten build driver — the `mn` CLI — owns the
build model. MSBuild is not the build foundation.** The IDE is served by a
*generated, unversioned* csproj projection.

## The question

All v2 code (OS and applications) is C#, so `dotnet build` with a custom
MSBuild SDK was on the table: csproj as the project model, transpile +
cross-compile + link as MSBuild targets.

## Why MSBuild lost

- Build logic in XML is hard to read, miserable to debug (binlog spelunking)
  and effectively untestable; non-trivial logic migrates into custom C# `Task`
  classes anyway — at which point MSBuild is only an awkward orchestrator
  around code we own regardless.
- Per-TU incremental C++ compilation with depfile tracking is not native to
  MSBuild; a large generated tree rebuilds coarsely.
- Device operations (flash/debug/dap/trace) don't fit MSBuild at all, so a CLI
  is needed anyway — two entry points instead of one.
- Inner-loop latency: MSBuild evaluation vs. a NativeAOT CLI's instant start;
  edit-build-flash cycles notice.
- SDK resolution/packaging quirks (global.json, SDK resolvers) become our
  support surface.

What MSBuild would have bought — a single project model and NuGet-based
distribution — we keep anyway:

- **Single model:** the driver's model is the sole source of truth; the csproj
  the IDE needs is a *projection* the driver generates on demand (and
  regenerates whenever the model changes). It is `.gitignore`d, never
  hand-edited, and carries a generated-file banner. A stale or edited
  projection is a bug.
- **Distribution:** package-based library distribution is designed into the
  component model (see `components.md`); the MVP uses submodules/direct
  checkouts and the driver's existing restore machinery.

## In-process transpilation

The transpiler is referenced directly by the driver — it is the coremost
component of minuteOS 2, and the build loop owns it in-process (the `transpile`
graph step runs `CSharpToCppTranspiler` directly; no `minute-cs` process spawn
per build). Two consequences, both measured:

- **NativeAOT size:** the `mn` single binary grows from ~15.7 MB to ~43 MB
  (linux-x64) — essentially Roslyn. Accepted: a developer-machine tool, startup
  stays instant.
- **Reference resolution is host-independent:** the BCL reference assemblies
  the dialect compiles against (measured surface: `System.Runtime` alone) are
  embedded in MinuteOS.Transpiler, so transpilation behaves identically under
  `dotnet`, NativeAOT, and tests — no dependency on the host's
  TRUSTED_PLATFORM_ASSEMBLIES.

The `minute-cs` CLI remains as the standalone/scripting front-end
(`eng/check-boot.sh` uses it); both front-ends share the library.

## What the driver inherits

`src/MinuteOS.Build*`, `src/MinuteOS.Cli` and `src/MinuteOS.Debug` carry the
v1-era prototype (grafted with history; design records in `driver/`). The v2
driver grows out of that code: the task/graph engine, target-chain resolution
and restore/lock concepts stay; v1-compat pieces (`MakeImport`, the legacy
component conventions) are deleted as the v2 component model (`components.md`)
lands. The command name is `mn`.
