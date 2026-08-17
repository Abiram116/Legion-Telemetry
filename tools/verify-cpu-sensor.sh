#!/usr/bin/env bash
# Determine which thermal sensor actually tracks the CPU die.
#
# There is no known-good reference on this machine (Lenovo's GetCPUTemp returns 0,
# and LibreHardwareMonitor may not be installed), so instead of comparing against a
# trusted number we compare each sensor's *behaviour* under a controlled load.
#
# The discriminator is physics, not naming:
#   * A die/package sensor sits in the silicon. It responds within seconds and
#     swings tens of degrees, because it has almost no thermal mass between it and
#     the heat source.
#   * A chassis/skin sensor sits in the case. It lags by minutes and moves a few
#     degrees, because it is measuring the far end of a heatsink.
#
# So: record every sensor idle, saturate all cores, record again, then let it cool.
# Whichever sensor has the large fast excursion is the one near the die.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
COLLECTOR="${1:-$HERE/../collector/bin/legion-collector.exe}"
OUT="${OUT:-/tmp/legion-thermal-test.ndjson}"

BASELINE_S=${BASELINE_S:-25}
LOAD_S=${LOAD_S:-70}
COOLDOWN_S=${COOLDOWN_S:-45}

if [[ ! -x "$COLLECTOR" ]]; then
    echo "collector not found or not executable: $COLLECTOR" >&2
    exit 1
fi

LOAD_PIDS=()
COLLECTOR_PID=""

cleanup() {
    for p in "${LOAD_PIDS[@]:-}"; do kill "$p" 2>/dev/null || true; done
    [[ -n "$COLLECTOR_PID" ]] && kill "$COLLECTOR_PID" 2>/dev/null || true
    wait 2>/dev/null || true
}
trap cleanup EXIT INT TERM

echo "==> sampling to $OUT"
# --slow-ms 1500 so the Lenovo helper (which supplies the EC sensors and fan
# tachometers) refreshes fast enough to resolve the load transient.
"$COLLECTOR" --interval-ms 1000 --slow-ms 1500 > "$OUT" 2>/dev/null &
COLLECTOR_PID=$!

echo "==> phase 1/3: baseline, ${BASELINE_S}s (keep the machine idle)"
sleep "$BASELINE_S"

NPROC=$(nproc)
echo "==> phase 2/3: load, ${LOAD_S}s on $NPROC threads"
for _ in $(seq "$NPROC"); do
    # Pure ALU work, no syscalls and no disk I/O, so this loads the CPU and
    # nothing else.
    sha1sum /dev/zero &
    LOAD_PIDS+=($!)
done
sleep "$LOAD_S"

echo "==> stopping load"
for p in "${LOAD_PIDS[@]}"; do kill "$p" 2>/dev/null || true; done
LOAD_PIDS=()

echo "==> phase 3/3: cooldown, ${COOLDOWN_S}s"
sleep "$COOLDOWN_S"

kill "$COLLECTOR_PID" 2>/dev/null || true
COLLECTOR_PID=""
sleep 1

echo "==> $(wc -l < "$OUT") samples captured"
python3 "$HERE/analyze-thermal.py" "$OUT" "$BASELINE_S" "$LOAD_S"
