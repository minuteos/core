# minuteOS 2

The minuteOS 2 monorepo: an operating system for microcontrollers **authored in
C#** and transpiled to MCU-friendly C++ — no GC, no runtime, no .NET on the
device. The whole image (startup, vector tables, scheduler, tasks, drivers,
application) is written in the minute-cs dialect; the transpiler sees the whole
program and emits direct, deterministic C++ that a stock GNU/clang embedded
toolchain compiles.

Start with [`docs/design.md`](docs/design.md) — the design narrative, verified
end-to-end by `eng/check-boot.sh` (a fully C#-authored Cortex-M image booting
under QEMU/Renode).

## Layout

| path | contents |
|---|---|
| `components/` | the OS source tree, one dir per component (`kernel/`, `cortex-m/`, `platform-emu/`; `kernel/native/` is the ABI floor) — see `docs/components.md` |
| `targets/` | codeless target composition nodes (`cortex-m` → `cortex-m3` → `qemu-lm3s6965`): manifests + machine assets (linker scripts, `ld_symbols.h`) |
| `samples/boot/` | the boot/kernel test payload (also the smallest example app) |
| `src/` | .NET tooling: the transpiler (`MinuteOS.Transpiler{,.Cli}` → `minute-cs`) and the build-driver/debug stack (`MinuteOS.Build{,.Abstractions}`, `MinuteOS.Cli` → `mn`, `MinuteOS.Debug`) |
| `tests/` | test suites for the tooling |
| `tools/hwgen/` | CMSIS-header → C# register-block generator (a spike; chip support lives in `minuteos/pal`) |
| `docs/` | design contracts: `design.md`, `dialect.md`, `emit-policy.md`, `async-lowering/`, `abi-review.md`, `build.md`, `components.md`, `memory.md`, `tac-ir.md`, `workers.md`; `driver/` holds the build-driver design records |
| `eng/` | repo engineering: `check-boot.sh` (the verification gate), `size-compare.sh`, emulator harness files |

## Building & verifying

Prerequisites: .NET SDK 10, `gcc-arm-none-eabi` (with newlib/`nosys.specs`),
`qemu-system-arm`; optional: `clang` (cross-check pass), Renode.

```sh
dotnet build MinuteOS.slnx     # tooling
dotnet test                    # tooling test suites
eng/check-boot.sh              # transpile → link → boot under QEMU → RESULT:PASS
```

## Status

Seed stage. Working: the transpiler (dialect per `docs/dialect.md`), the
C#-authored boot + cooperative kernel booting on QEMU/Renode. In design/rework:
the ABI floor (`docs/abi-review.md`), the `mn` build driver (`docs/build.md`),
the v2 component/target model (`docs/components.md`). The v2 standard library
will be written fresh in the dialect — nothing is ported from v1.

## Provenance

History grafted with `git filter-repo` from
[minuteos/cs-transpiler](https://github.com/minuteos/cs-transpiler)@10ce1fb2
(paths: `docs` sans pilot, `src`, `tests`, `tools`) and
[minuteos/cli](https://github.com/minuteos/cli)@cbf30111 (paths: `src`,
`tests`, `eng`, `docs` → `docs/driver`), merged as unrelated histories. The
`components/` tree is adapted from the cs-transpiler `minuteos2/` spike; those repos
remain the full-history archives. minuteOS 1.x lives in
[minuteos/lib](https://github.com/minuteos/lib) /
[minuteos/lib-arm](https://github.com/minuteos/lib-arm); no v1 code remains in
the tree apart from the owned copy of `ld_symbols.h`
(see `components/kernel/native/README.md`).

## License

MIT — see [LICENSE.txt](LICENSE.txt).
