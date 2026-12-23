#!/bin/bash
# The repo verification gate: build the fully C#-authored OS + boot sample into
# a bare-metal Cortex-M image through the mn driver and boot it under QEMU. PASS
# requires the reset handler's .data copy and .bss zero to have actually
# executed and all kernel test tasks to complete - see docs/design.md
# "Verification".
#
# The image links -nostdlib (no newlib, no libgcc, no startup objects): the
# C#-authored libc component supplies the mem*/__aeabi_ floor. The same build
# runs on both toolchains - gcc (arm-none-eabi-) and clang/LLVM (targets/clang)
# - and this script exercises whichever are present, identically.
set -e
cd "$(dirname "$0")/.."
ROOT=$(pwd)

# Build the driver up front (once) so neither dialect build below runs against a
# stale mn.dll - a stale driver has masked emission changes before. build, not
# dotnet-run-per-call, because the driver is invoked twice (gcc + clang).
echo "building the driver..."
dotnet build "$ROOT/src/MinuteOS.Cli" -v q --nologo >/dev/null || { echo "driver build failed" >&2; exit 1; }
MN=$(find "$ROOT/src/MinuteOS.Cli/bin" -name mn.dll 2>/dev/null | head -1)
[ -n "$MN" ] || { echo "driver build produced no mn.dll" >&2; exit 1; }

command -v qemu-system-arm >/dev/null || { echo "note: qemu-system-arm not found - skipping boot" >&2; exit 0; }

# Build the boot sample for one toolchain and boot the image. $1 label, $2 the
# target list (gcc is the default dialect; the clang target flips it), $3/$4 the
# nm/objdump the dialect's image needs.
build_and_boot() {
  local label="$1" targets="$2" nm="$3" objdump="$4"
  local prj img
  prj=$(mktemp -d)
  mkdir -p "$prj/src"; cp "$ROOT"/samples/boot/*.cs "$prj/src/"
  cat > "$prj/minuteos.yaml" <<EOF
name: boot
sources: { core: $ROOT }
components: [kernel, io]
configurations:
  qemu:
    targets: [$targets]
    config: Release
    include-dirs: [$ROOT/eng/harness]
EOF
  echo "== $label: mn build ($targets), -nostdlib, C#-authored libc floor =="
  dotnet "$MN" build -c qemu -p "$prj" >/dev/null
  img="$prj/out/qemu/boot.elf"
  "$objdump" -h "$img" | grep -E "isr_vector|\.data|\.bss" || true

  # -icount: emulated time follows instructions, not host time (docs/design.md "Verification")
  local r
  r=$(timeout 60 qemu-system-arm -machine lm3s6965evb -monitor null -serial null -nographic \
        -icount shift=6,sleep=off -semihosting -kernel "$img" 2>&1 | tr -d '\r')
  case "$r" in
    *RESULT:PASS*) echo "OK   $label image boots: vector table -> reset handler -> .data/.bss init -> kernel run";;
    *) echo "FAIL $label boot: '$r'" >&2; exit 1;;
  esac

  # Renode (optional): boot the same image on the modelled cortex-m and read the
  # test variables straight out of modelled RAM at their real (nm-derived)
  # addresses. No semihosting in the loop.
  if [ -n "$RENODE" ]; then
    addr() { "$nm" "$img" | grep " $1\$" | cut -d' ' -f1; }
    local data_a bss_a seq_a res_a
    data_a=$(addr _ZN7Program11initializedE); bss_a=$(addr _ZN7Program6zeroedE)
    seq_a=$(addr _ZN5Board7InitSeqE); res_a=$(addr _ZN7Program10bootResultE)
    sed -e "s|@REPL@|$ROOT/eng/harness/l4.repl|" -e "s|@ELF@|$img|" \
        -e "s|@DATA@|0x$data_a|" -e "s|@BSS@|0x$bss_a|" -e "s|@SEQ@|0x$seq_a|" -e "s|@RES@|0x$res_a|" \
        "$ROOT/eng/harness/boot.resc.in" > "$prj/boot.resc"
    local renode=("$RENODE"); case "$RENODE" in *.dll) renode=(dotnet "$RENODE");; esac
    r=$(DOTNET_ROLL_FORWARD=Major timeout 120 "${renode[@]}" --disable-xwt --console --plain -e "include @$prj/boot.resc" 2>&1 | tr -d '\r')
    local rdata rbss rseq rres
    rdata=$(echo "$r" | grep -A1 "CHECK DATA" | tail -1); rbss=$(echo "$r" | grep -A1 "CHECK BSS" | tail -1)
    rseq=$(echo "$r" | grep -A1 "CHECK INITSEQ" | tail -1); rres=$(echo "$r" | grep -A1 "CHECK RESULT" | tail -1)
    if echo "$rdata" | grep -qi "0xDEADBEF0" && echo "$rbss" | grep -q "0x00000002" \
       && echo "$rseq" | grep -q "0x00000003" && echo "$rres" | grep -qi "0x0600DB007\|0x600DB007"; then
      echo "OK   $label Renode: reset + [Init] chain + C# kernel run verified in modelled RAM (result=$rres)"
    else
      echo "FAIL $label Renode boot: data='$rdata' bss='$rbss' initseq='$rseq' result='$rres'" >&2; exit 1
    fi
  fi
}

RAN=0
if command -v arm-none-eabi-g++ >/dev/null; then
  build_and_boot gcc   "qemu-lm3s6965"        arm-none-eabi-nm arm-none-eabi-objdump
  RAN=1
fi
if command -v clang++ >/dev/null && command -v ld.lld >/dev/null; then
  build_and_boot clang "qemu-lm3s6965, clang" llvm-nm llvm-objdump
  RAN=1
fi
[ -n "$RENODE" ] || echo "note: set RENODE=<path to Renode.dll or the portable renode> to also boot on Renode - skipping"
[ "$RAN" = 1 ] || { echo "no cortex-m compiler: need arm-none-eabi-g++, or clang++ with ld.lld" >&2; exit 1; }
