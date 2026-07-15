#!/bin/bash
# The repo verification gate: transpile the C#-authored OS + boot sample, link
# a bare-metal Cortex-M image (no v1 include paths, no native .cpp), and boot
# it under QEMU. PASS requires the reset handler's .data copy and .bss zero to
# have actually executed and all kernel test tasks to complete - see
# docs/design.md "Verification".
set -e
cd "$(dirname "$0")/.."
ROOT=$(pwd)

BIN=$(find "$ROOT/src/MinuteOS.Transpiler.Cli/bin" -name minute-cs.dll 2>/dev/null | head -1)
[ -n "$BIN" ] || { echo "build the CLI first: dotnet build" >&2; exit 1; }
OUT=${OUT:-$(mktemp -d)}
dotnet "$BIN" transpile os samples/boot -d "$OUT" -n os -q \
  --base-include minuteos/defs.h \
  --async-include minuteos/async.h --async-abi-include minuteos/abi.h \
  --split-async-states

command -v qemu-system-arm >/dev/null || { echo "note: qemu-system-arm not found - skipping boot" >&2; exit 0; }

M3="-mcpu=cortex-m3 -mthumb -std=gnu++17 -include minuteos/defs.h"
INC="-I $OUT -I $ROOT/os/native -I $ROOT/os/targets/cortex-m -I $ROOT/eng/harness"
LINK="-nostartfiles --specs=nosys.specs -O3 -Os -fno-exceptions -fno-rtti -Wl,--gc-sections -T $ROOT/os/targets/qemu-lm3s6965/link.ld"

arm-none-eabi-g++ $M3 $INC $LINK $(find "$OUT/os" -name "*.cpp") -o "$OUT/boot.elf"

# Clang cross-check (optional): the emission must stay a well-defined
# control-flow subset - every resume point is a function entry, so the
# generated tree compiles under clang unchanged.
if command -v clang++ >/dev/null; then
  GCCDIR=$(ls -d /usr/lib/gcc/arm-none-eabi/*/ 2>/dev/null | head -1)
  CXXDIR=$(ls -d /usr/lib/arm-none-eabi/include/c++/*/ 2>/dev/null | head -1)
  if [ -n "$GCCDIR" ] && [ -n "$CXXDIR" ]; then
    CFAIL=0
    for f in $(find "$OUT/os" -name "*.cpp"); do
      clang++ --target=armv7m-none-eabi -fsyntax-only -std=gnu++17 -O2 -fno-exceptions -fno-rtti \
        -nostdinc -isystem "${GCCDIR}include" -isystem /usr/lib/arm-none-eabi/include \
        -isystem "$CXXDIR" -isystem "${CXXDIR}arm-none-eabi" \
        -include minuteos/defs.h $INC "$f" 2>&1 | grep -q "error:" && { echo "FAIL clang: $(basename "$f")"; CFAIL=1; }
    done
    [ $CFAIL = 0 ] && echo "OK   entire tree compiles under clang (armv7m syntax pass)" || exit 1
  else
    echo "note: clang present but arm-none-eabi headers not found - skipping clang pass"
  fi
else
  echo "note: clang++ not found - skipping the clang cross-check"
fi
echo "== image: fully C#-authored (startup + kernel + test), no native .cpp linked =="
arm-none-eabi-objdump -h "$OUT/boot.elf" | grep -E "isr_vector|\.data|\.bss" || true

R=$(timeout 60 qemu-system-arm -machine lm3s6965evb -monitor null -serial null -nographic \
      -semihosting -kernel "$OUT/boot.elf" 2>&1 | tr -d '\r')
case "$R" in
  *RESULT:PASS*) echo "OK   C#-authored image boots: vector table -> reset handler -> .data/.bss init -> kernel run";;
  *) echo "FAIL boot: '$R'" >&2; exit 1;;
esac

# Renode (optional): boot the same image on the modelled cortex-m and read the
# test variables straight out of modelled RAM at their real (nm-derived)
# addresses. No semihosting in the loop.
if [ -n "$RENODE" ]; then
  addr() { arm-none-eabi-nm "$OUT/boot.elf" | grep " $1\$" | cut -d' ' -f1; }
  DATA_A=$(addr _ZN7Program11initializedE); BSS_A=$(addr _ZN7Program6zeroedE)
  SEQ_A=$(addr _ZN5Board7InitSeqE); RES_A=$(addr _ZN7Program10bootResultE)
  sed -e "s|@REPL@|$ROOT/eng/harness/l4.repl|" -e "s|@ELF@|$OUT/boot.elf|" \
      -e "s|@DATA@|0x$DATA_A|" -e "s|@BSS@|0x$BSS_A|" -e "s|@SEQ@|0x$SEQ_A|" -e "s|@RES@|0x$RES_A|" \
      "$ROOT/eng/harness/boot.resc.in" > "$OUT/boot.resc"
  R=$(DOTNET_ROLL_FORWARD=Major timeout 120 dotnet "$RENODE" --disable-xwt --console --plain -e "include @$OUT/boot.resc" 2>&1 | tr -d '\r')
  DATA=$(echo "$R" | grep -A1 "CHECK DATA" | tail -1); BSS=$(echo "$R" | grep -A1 "CHECK BSS" | tail -1)
  SEQ=$(echo "$R" | grep -A1 "CHECK INITSEQ" | tail -1); RES=$(echo "$R" | grep -A1 "CHECK RESULT" | tail -1)
  if echo "$DATA" | grep -qi "0xDEADBEF0" && echo "$BSS" | grep -q "0x00000002" \
     && echo "$SEQ" | grep -q "0x00000003" && echo "$RES" | grep -qi "0x0600DB007\|0x600DB007"; then
    echo "OK   Renode: reset + [Init] chain + C# kernel run (async tasks) verified in modelled RAM (result=$RES)"
  else
    echo "FAIL Renode boot: data='$DATA' bss='$BSS' initseq='$SEQ' result='$RES'" >&2; exit 1
  fi
else
  echo "note: set RENODE=<path to Renode.dll> to also boot on Renode - skipping"
fi
