# The native floor

The complete native (non-transpiled) surface of a minuteOS 2 image. Everything
else is C#.

| header | role |
|---|---|
| `minuteos/abi.h` | the async ABI floor: frame/result/timeout shapes and the frame pools, plus the attribute shorthands the hand-written floor uses. Data only, PROVISIONAL — rework tracked in `docs/abi-review.md` |
| `minuteos/async.h` | the direct-resume runtime included by emitted async code; every behavior forwards into the C#-authored kernel |
| `minuteos/packed.h` | the one v1 remnant (`base/Packed.h`), kept only until the transpiler emits target-dependent result packing |

Generated code is **self-contained**: each emitted header includes the standard
type headers (`<cstdint>`/`<cstddef>`) it needs and spells inline attributes
directly, so there is no shared prelude and nothing is force-included.

Target-specific native pieces (linker scripts, `ld_symbols.h`) live under
`os/targets/<target>/`.
