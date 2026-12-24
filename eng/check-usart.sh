#!/bin/bash
# The driver gate: build the USART echo sample (samples/usart) for an STM32L476
# and run it on Renode's model of one, passing bytes both ways through USART2 -
# received by the peripheral's interrupt, echoed one higher through two pipes,
# sent by its interrupt. 320 bytes, 16 every 2 ms, must all come back; of 40
# at once, more than the driver's ring holds before a task runs, the first 32
# come back and the rest are counted as overruns (Renode's model queues them
# all; a real line would raise the peripheral's overrun instead).
set -e
cd "$(dirname "$0")/.."
ROOT=$(pwd)
[ -n "$RENODE" ] || { echo "note: set RENODE=<path to Renode.dll or the portable renode> to run the USART gate - skipping"; exit 0; }
renode=("$RENODE"); case "$RENODE" in *.dll) renode=(dotnet "$RENODE");; esac

echo "building the driver..."
dotnet build "$ROOT/src/MinuteOS.Cli" -v q --nologo >/dev/null || { echo "driver build failed" >&2; exit 1; }
MN=$(find "$ROOT/src/MinuteOS.Cli/bin" -name mn.dll 2>/dev/null | head -1)

build_and_echo() {
  local label="$1" targets="$2" nm="$3"
  local prj img
  prj=$(mktemp -d)
  mkdir -p "$prj/src"; cp "$ROOT"/samples/usart/*.cs "$prj/src/"
  cat > "$prj/minuteos.yaml" <<YAML
name: usart
sources: { core: $ROOT }
components: [kernel, io, stm32-usart]
configurations:
  renode:
    targets: [$targets]
    config: Release
YAML
  dotnet "$MN" build -c renode -p "$prj" >/dev/null
  img="$prj/out/renode/usart.elf"
  addr() { "$nm" -C "$img" | grep " $1\$" | cut -d' ' -f1; }
  {
    echo 'mach create "l476"'
    echo "machine LoadPlatformDescription @$ROOT/eng/harness/l476.repl"
    echo "sysbus LoadELF @$img"
    echo "sysbus.usart2 CreateFileBackend @$prj/tx.bin true"
    echo 'emulation RunFor "0.005"'
    for ((i = 0; i < 320; i++)); do
      echo "sysbus.usart2 WriteChar $((i * 7 % 251))"
      (( i % 16 == 15 )) && echo 'emulation RunFor "0.002"'
    done
    echo 'emulation RunFor "0.02"'
    for ((i = 0; i < 40; i++)); do echo "sysbus.usart2 WriteChar $((200 + i))"; done
    echo 'emulation RunFor "0.05"'
    echo 'echo "ECHOED"'; echo "sysbus ReadDoubleWord 0x$(addr Echo::echoed)"
    echo 'echo "OVERRUNS"'; echo "sysbus ReadDoubleWord 0x$(addr Echo::overruns)"
    echo quit
  } > "$prj/usart.resc"
  local r echoed overruns
  r=$(DOTNET_ROLL_FORWARD=Major timeout 300 "${renode[@]}" --disable-xwt --console --plain -e "include @$prj/usart.resc" 2>&1 | tr -d '\r')
  echoed=$(echo "$r" | grep -A1 "^ECHOED" | tail -1); overruns=$(echo "$r" | grep -A1 "^OVERRUNS" | tail -1)
  if python3 - "$prj/tx.bin" "$echoed" "$overruns" <<'PY'
import sys
tx = open(sys.argv[1], 'rb').read()
paced = bytes((i * 7 % 251 + 1) & 0xFF for i in range(320))
burst = bytes((200 + i + 1) & 0xFF for i in range(32))
sys.exit(0 if tx == paced + burst and int(sys.argv[2], 16) == 352 and int(sys.argv[3], 16) == 8 else 1)
PY
  then echo "OK   $label USART echo on Renode: 352 bytes back in order, 8 overruns counted"
  else echo "FAIL $label USART echo: echoed='$echoed' overruns='$overruns' tx=$(stat -c %s "$prj/tx.bin" 2>/dev/null) bytes" >&2; exit 1
  fi
}

RAN=0
if command -v arm-none-eabi-g++ >/dev/null; then build_and_echo gcc "renode-stm32l476" arm-none-eabi-nm; RAN=1; fi
if command -v clang++ >/dev/null && command -v ld.lld >/dev/null; then build_and_echo clang "renode-stm32l476, clang" llvm-nm; RAN=1; fi
[ "$RAN" = 1 ] || { echo "no cortex-m compiler: need arm-none-eabi-g++, or clang++ with ld.lld" >&2; exit 1; }
