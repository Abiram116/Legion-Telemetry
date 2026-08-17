# legion-stat

A live hardware telemetry dashboard for the Lenovo Legion 5 15AKP10
(AMD Ryzen AI 7 350 w/ Radeon 860M, NVIDIA RTX 5060 Laptop GPU), run from WSL.

Two pieces:

| | language | what it does |
|---|---|---|
| `collector/` | C# → `legion-collector.exe` | reads the hardware on the Windows side, streams NDJSON |
| `tui/` | Rust + ratatui → `legion-stat` | renders the dashboard in your WSL terminal |

## Install

```bash
./build.sh && ./install.sh
```

`build.sh` needs `cargo` (from [rustup](https://rustup.rs)) for the TUI. The
collector needs **nothing installed on Windows** — it is compiled by the C#
compiler that already ships in `C:\Windows\Microsoft.NET\Framework64`, so there
is no .NET SDK, no NuGet restore, and no Visual Studio.

## Usage

```bash
legion-stat              # live dashboard
legion-stat -i 0.5       # refresh twice a second
legion-stat --json       # one JSON snapshot, for scripting
legion-stat --no-nvml    # never probe the dGPU (keeps it parked)
```

Keys: `q`/`Esc` quit · `p` pause · `r` reset history.

The layout adapts by **dropping whole panels, never by squeezing them**. Each
panel declares a minimum height at which it still communicates something; below
that it is not drawn at all, because a screen of two-row stubs shows everything
and says nothing. Hero cards likewise keep their full height and get *fewer* cards
at narrow widths rather than shorter ones. See `tui/src/layout_plan.rs` — the
planner is unit-tested for "every kept panel meets its minimum", "never exceeds the
available height", and "leaves no gap".

## What it shows

**Hero cards** — four heavy-bordered cards, each built around one oversized
number rendered in block numerals: CPU temperature (with its source), GPU load
(whichever GPU is awake), fan RPM, and battery charge. Supporting figures sit in a
column beside the numerals so each card has a single focal point.

**THERMAL** — every EC thermal zone and both fans as gauges, so relative heat is
readable at a glance instead of by comparing numbers.

**COMPUTE** — CPU load with a per-logical-processor strip (16 cells on this CPU),
RAM, commit charge, iGPU load and VRAM, dGPU load and VRAM.

**THROUGHPUT** — live network up/down and disk read/write, disk busy percentage,
SSD temperature. The sparklines are **log-scaled**: these rates span three or four
orders of magnitude, and scaling linearly against the window peak flattened all
ordinary traffic into a dead line. Each row prints its window peak so the bar
heights have an absolute reference.

**TOP PROCESSES** — by CPU, with working-set size.

**HISTORY** — solid filled area charts for CPU load, CPU temperature, memory and
GPU load, growing rightward from the newest sample and coloured by the same
severity scale as the gauges, so you can see *when* something went red. Drawn with
vertical eighth-blocks rather than Braille markers: Braille fills an area as a
dotted texture, which read as noise. The
temperature chart auto-ranges (an idle laptop lives in a 10-degree band, so a
fixed 30–100 °C axis would render every reading as the same flat line); its bounds
are printed in the chart header.

**SYSTEM** — per-volume storage, driver versions, BIOS, SSD model/health, RAM
speed, uptime, host and OS.

**Footer alerts** — thermal, battery, memory and disk-space thresholds, most
severe first.

## Accuracy

Sensor provenance is shown, never assumed. The header carries three badges:

- `●LHM` — [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) is running (true die temperature, package power, per-core clocks)
- `●EC` — the privileged Lenovo helper is installed (exact power/GPU mode, EC thermal zones)
- `●FANS` — fan RPM is being reported

### CPU temperature

The dashboard shows the best source available and **labels which one it used**.
Which sensor tracks the CPU was settled by measurement, not by what the sensors
are called — `tools/verify-cpu-sensor.sh` saturates all 16 threads and records
every zone's response, on the principle that a sensor near the die responds in
seconds and swings tens of degrees, while one in the chassis lags and barely moves.

Measured on this machine at 94% CPU load:

| sensor | idle | peak | delta | tau (rise time) |
|---|---|---|---|---|
| **EC zone 4** | 43.2 | 65.0 | **+21.8 °C** | **10 s** |
| **TZ01** | 43.8 | 65.1 | **+21.3 °C** | **8 s** |
| EC zone 1 | 38.0 | 44.0 | +6.0 °C | 33 s |
| SSD | 44.7 | 49.0 | +4.3 °C | 6 s |

So the priority is:

| label | source | needs |
|---|---|---|
| `Tctl/Tdie` | LibreHardwareMonitor — true die silicon | LHM running |
| `EC zone 4` | Lenovo EC thermistor, tracks the CPU | the helper |
| `TZ01` | ACPI zone; responds as fast as the EC zone | nothing |

**Two corrections worth recording**, because both were wrong in earlier versions:

1. An earlier build used **EC zone 1**, chosen because `LENOVO_FAN_TABLE_DATA`
   pairs it with fan 1. That table pairs fan 1 with *both* sensor 1 and sensor 4,
   and it is sensor 4 that carries the CPU signal. Zone 1 has a 3.6x smaller swing
   and a 4x slower response — it under-reported CPU temperature by roughly 20 °C
   under load.
2. `\_TZ.TZ01` was long described here as chassis/skin temperature. It is not: it
   responds in 8 s with a 21 °C excursion, essentially identical to the EC's CPU
   zone. It is a valid fallback, not a last resort.

**None of these is Tctl.** A true die sensor on this chip would settle in a couple
of seconds and reach 85–95 °C at full load; 65 °C with tau≈10 s is a
heatsink-adjacent thermistor. Only LibreHardwareMonitor exposes actual Tctl/Tdie.
Reproduce any of this with:

```bash
./tools/verify-cpu-sensor.sh
```

### dGPU

Read through `nvml.dll` directly rather than by spawning `nvidia-smi.exe`. On this
laptop the RTX 5060 sits in D3cold under Hybrid graphics, where `nvidia-smi`
fails with a misleading *"insufficient permissions"*; NVML returns a specific
error that is correctly reported as `PARKED`. A failed NVML init backs off for 15
seconds rather than retrying every tick, because eagerly probing a sleeping
Optimus GPU can hold it awake and drain battery — `--no-nvml` disables it entirely.

### Battery

Read via `IOCTL_BATTERY_QUERY_STATUS`/`_INFORMATION` on the battery class driver,
which gives exact charge in mWh, signed charge/discharge rate in mW, design vs.
full-charge capacity, and cycle count. Health slightly over 100% is normal on a
newer pack — that is `FullChargeCapacity` calibrating marginally above the factory
`DesignCapacity`, not a bug.

### iGPU

Load comes from the `\GPU Engine(*)\Utilization Percentage` PDH counters, summed
per adapter and split by engine type. Picking which adapter is the Radeon is a
documented heuristic: Windows always lists extra virtual adapters that report zero
everything, so those are dropped, and when the RTX is awake it is identified by
matching NVML's own VRAM figure and excluded.

## Optional: exact Lenovo power / GPU mode

By default the Fn+Q power mode and the hybrid GPU mode are unavailable — reading
Lenovo's `LENOVO_GAMEZONE_DATA` WMI class needs admin rights. To get the exact
values, install the privileged helper once from an **Administrator** PowerShell:

```powershell
powershell -ExecutionPolicy Bypass -File "\\wsl.localhost\<distro>\home\<you>\Prayoga\Legion-Telemetry\windows-helper\setup-helper.ps1"
```

(run `explorer.exe .` from the repo in WSL to find the exact `\\wsl…` path).

Afterwards your normal non-admin `legion-stat` shows exact power mode, hybrid GPU
mode and SSD wear. Without it, everything else still works.

**Mode mappings** (confirmed on BIOS RYCN29WW by toggling in Legion Space):
hybrid GPU — `0` Smart iGPU off, `1` Smart iGPU on, `2` Smart iGPU auto (all
verified), `3` dGPU-only (inferred, not toggle-tested). Power mode — `1` Quiet
(verified), `2` Balanced, `3` Performance. Unmapped values show the raw number
rather than guessing.

### How the helper stays safe

- It lives in `C:\Program Files\LegionHelper`, writable only by
  Administrators/SYSTEM. A non-admin process **cannot modify what runs as SYSTEM**
  — it can only *trigger* a fixed, read-only script. This is the crucial
  difference from a world-writable folder like `C:\LegionHelper`, which would let
  any local malware run code as SYSTEM.
- The task takes no parameters and always runs the same read-only query.
- Output is written by SYSTEM to the same protected folder; you only read it.

It does make SYSTEM-level code triggerable without a password; the locked-down
ACLs are what keep that safe. To remove it entirely:

```powershell
Unregister-ScheduledTask -TaskName 'LegionTelemetryHelper' -Confirm:$false
Remove-Item 'C:\Program Files\LegionHelper' -Recurse -Force
```

## Performance

The dashboard is cheap enough to leave running. Measured on this machine:

| | old PowerShell collector | `legion-collector.exe` |
|---|---|---|
| per-tick work | **~2000 ms** | **~2.1 ms** |
| idle CPU | saturated its tick budget | **0.9% of one core** |
| working set | — | 60 MB |

Per-subsystem timings from `legion-collector.exe --bench`:

```
pdh.Collect()                   1.656 ms
pdh.Read(gpu_engine)            0.156 ms
AggregateGpu()                  0.261 ms
cpu.Sample()                    0.030 ms
batt.Poll()                     0.029 ms
nvml.Poll()                     0.001 ms
SysInfo.ReadMemory()            0.001 ms
BuildFrame() total              0.346 ms
```

Where the ~1000x came from:

- **PDH counters are opened once, not per call.** `Get-Counter '\GPU Adapter
  Memory(*)\Dedicated Usage'` measured **1265 ms** per invocation because the
  cmdlet re-resolves the whole counter set every time. The same data through a
  persistent PDH query is ~1.7 ms.
- **No process spawns in the hot path.** `nvidia-smi.exe` became an NVML call, and
  `Start-ScheduledTask` (241 ms via PowerShell) became a late-bound Task Scheduler
  COM call.
- **Win32 instead of WMI.** Per-core CPU via `NtQuerySystemInformation` (~30 µs,
  replacing a 202 ms WMI query that only gave the aggregate), memory via
  `GlobalMemoryStatusEx` (replacing 120 ms), volumes via `GetDiskFreeSpaceEx`,
  battery via IOCTL (replacing 140 ms of WMI *and* a `powercfg /batteryreport`
  XML spawn).
- **Two-speed design.** The fast loop only touches microsecond-cheap sources.
  Everything that genuinely needs WMI — LHM sensors, thermal zones, the Lenovo
  helper, process enumeration, hardware inventory — runs on a background thread at
  its own cadence and publishes a snapshot, so a slow WMI call can never stall a
  frame.

On the UI side, the render loop redraws only when the data version or terminal
size actually changes, and sleeps otherwise.

### Allocation, not just microseconds

A process that runs for days is judged on garbage produced per tick, not only on
wall time — steady allocation is what eventually forces a collection pause
mid-frame. `\GPU Engine(*)` carries one instance per (process, engine), 299 of them
on this machine, and the original code materialised a managed string for each one
and re-parsed it every tick.

Instance names are stable for a process's lifetime, so they are now parsed once and
cached, keyed by an FNV-1a hash computed **in place** over the raw `LPWSTR` (hash
hits are verified against the stored string, since a collision would silently
attribute one process's GPU load to the wrong adapter). Struct fields are read at
fixed offsets rather than through `Marshal.PtrToStructure`, which boxes per item.

Both paths are still in the binary so `--bench` measures the difference instead of
asserting it:

```
AggregateGpu() legacy           0.258 ms
AggregateGpu() cached           0.139 ms

AggregateGpu legacy alloc       107,406 bytes
AggregateGpu cached alloc         1,638 bytes
whole frame alloc                10,322 bytes
gen0 collections                      0 over 200 frames
```

**65x less garbage per call** — at 1 Hz that is 9.3 GB/day of allocation reduced to
141 MB/day, and zero gen0 collections across 200 consecutive frames.

The TUI had the mirror-image problem: it cloned the entire `History` (13 series of
up to 600 samples, ~62 KB and 13 allocations) on every redraw purely to avoid
holding a lock during the ~1 ms draw. It now renders under the locks. This is safe
because the reader thread acquires them one at a time and never holds two, so no
lock-ordering cycle exists.

## Notes on the rewrite

This replaces an earlier Python + PowerShell implementation. Three bugs found in
it that are fixed here, all of which made the dashboard misreport the machine:

1. **Every chart was coloured with temperature thresholds.** One shared
   `temp_attr()` helper coloured RAM and VRAM bars too, so RAM at 69% and VRAM at
   86% rendered alarming red while nothing was wrong. Colour is now chosen by a
   scale matching the quantity — thermal limits for temperatures, saturation for
   utilisation, inverted for charge, separate thresholds for free space.
2. **The GPU card's "iGPU temperature" was the CPU temperature variable**, reused
   under a different label. There is now a real iGPU *load* figure, and an iGPU
   temperature only when LHM can actually supply one.
3. **Two driver versions were wrong.** The `dGPU` version reported the *NVIDIA
   Virtual Audio Device* (`4.65.0.12`), and `CPU` reported the *AMD Audio
   CoProcessor* (`7.0.3.59`) because the regex `AMD.*Processor` matched "AMD Audio
   CoProcessor". The real GeForce driver is not in WMI at all while the card is
   parked; it is read from the display-class registry key and shown with the
   release number people recognise (`32.0.15.9649` → `596.49`).

The one behavioural change: `legion-stat` with no arguments now launches the live
dashboard, where the old version printed a one-shot text report. Use `--json` for
scripting.
