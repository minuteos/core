#!/bin/bash
# Size comparison: the 1.x native kernel vs the C#-authored 2.0 kernel, compiled
# with the same compiler and the project's blessed flags (-O3 -Os). Prints
# per-function text sizes and totals. A report, not a gate: requires a v1
# checkout (LIB=<path to minuteos/lib>, default sibling ../lib).
#
# Caveats printed with the numbers: the 2.0 loop is a declared subset (no
# pre-sleep callbacks, WaitMultiple, ms/sec delay conversions, onComplete), and
# the 1.x total carries Reset/Switch/RunAll + native-frame prolog/epilog that
# 2.0 deleted by design. Read it as a parity check, not a race.
set -e
cd "$(dirname "$0")/.."
ROOT=$(pwd)

LIB=${LIB:-$ROOT/../lib}
[ -d "$LIB/targets/all/kernel" ] || { echo "skip: no v1 checkout at LIB=$LIB" >&2; exit 0; }
OPT="-O3 -Os"
WORK=$(mktemp -d)

# --- 1.x: real kernel sources, minimal platform shim (mono + no-op sleep) ---
mkdir -p "$WORK/shim/kernel"
cat > "$WORK/shim/kernel/platform.h" <<'EOF'
#pragma once
typedef uint32_t mono_t;
extern mono_t _shim_mono();
#define MONO_CLOCKS _shim_mono()
#define MONO_US _shim_mono()
#define MONO_FREQUENCY 1000000
#define PLATFORM_SLEEP(...)
#define PLATFORM_DISABLE_INTERRUPTS()
#define PLATFORM_ENABLE_INTERRUPTS()
#include_next <kernel/platform.h>
EOF
FLAGS1="-mcpu=cortex-m3 -mthumb -std=gnu++17 $OPT -fno-exceptions -fno-rtti -include base/base.h"
INC1="-I $WORK/shim -I $LIB/targets/all -I $LIB/targets/host"
for f in Scheduler Task async; do
  arm-none-eabi-g++ $FLAGS1 -DCkernel=1 $INC1 -c "$LIB/targets/all/kernel/$f.cpp" -o "$WORK/1x_$f.o"
done

# --- 2.0: transpile + compile the C# kernel with the same flags ---
BIN=$(find "$ROOT/src/MinuteOS.Transpiler.Cli/bin" -name minute-cs.dll 2>/dev/null | head -1)
[ -n "$BIN" ] || { echo "build the CLI first: dotnet build" >&2; exit 1; }
dotnet "$BIN" transpile os samples/boot -d "$WORK/out" -n os -q \
  --base-include minuteos/defs.h \
  --async-include minuteos/async.h --async-abi-include minuteos/abi.h
FLAGS2="-mcpu=cortex-m3 -mthumb -std=gnu++17 $OPT -fno-exceptions -fno-rtti -include minuteos/defs.h"
INC2="-I $WORK/out -I $ROOT/os/native -I $ROOT/os/targets/cortex-m -I $ROOT/eng/harness"
arm-none-eabi-g++ $FLAGS2 $INC2 -c "$WORK/out/os/kernel/Kernel.cpp" -o "$WORK/2x_Kernel.o"
arm-none-eabi-g++ $FLAGS2 $INC2 -c "$WORK/out/os/kernel/Platform.cpp" -o "$WORK/2x_Platform.o"

report() {
  echo "== $1 (per function, bytes) =="
  for f in $2; do arm-none-eabi-nm --print-size --size-sort -C "$f" | grep -iE " t | T "; done \
    | sort -k2 -r | while read -r addr size kind name; do printf "  %5d  %s\n" $((0x$size)) "$name"; done
  total=0
  for f in $2; do t=$(arm-none-eabi-size "$f" | tail -1 | awk '{print $1}'); total=$((total+t)); done
  echo "  total text: $total bytes"
}
report "minuteOS 1.x kernel ($OPT)" "$WORK/1x_Scheduler.o $WORK/1x_Task.o $WORK/1x_async.o"
echo
report "minuteOS 2 C# kernel ($OPT)" "$WORK/2x_Kernel.o $WORK/2x_Platform.o"
