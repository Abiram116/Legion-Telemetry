<p align="center">
  <img src="docs/banner.svg" alt="Legion Vitals — live hardware telemetry for the Legion 5" width="880">
</p>

<p align="center">
  <img alt="platform: Windows 11" src="https://img.shields.io/badge/Windows%2011-0B0D14?style=flat-square&logo=windows11&logoColor=22D3EE">
  <img alt="C#" src="https://img.shields.io/badge/C%23-0B0D14?style=flat-square&logo=csharp&logoColor=A78BFA">
  <img alt="Rust" src="https://img.shields.io/badge/Rust-0B0D14?style=flat-square&logo=rust&logoColor=FB923C">
  <img alt="no admin required" src="https://img.shields.io/badge/no%20admin%20required-0B0D14?style=flat-square&labelColor=0B0D14&color=34D399">
</p>

A small desktop app that shows what my laptop is actually doing — CPU and GPU
temperature, fan RPM, power draw, memory, disk and network — and then gets out of
the way in the notification area.

It exists because every tool I tried either showed the wrong numbers on this
machine, or cost more CPU than the thing it was measuring.

<p align="center">
  <img src="docs/dashboard.png" alt="The Legion Vitals dashboard" width="880">
</p>

---

## What it shows

- **CPU** — true die temperature (Tctl/Tdie), load, clock, package watts, per-core
- **Cooling** — both fan tachometers, Lenovo EC thermal zones, current power mode
- **GPU** — discrete and integrated: load, temperature, VRAM, watts, hybrid mode
- **The rest** — memory, commit, disks, SSD temp and wear, network and disk throughput, top processes
- **In the tray** — CPU temperature drawn into the icon itself, colour-coded, readable at a glance

## What it costs

<p align="center">
  <img src="docs/metrics.svg" alt="~0.02% CPU and ~26 MB in the tray; 0.2-0.4% CPU and ~117 MB with the dashboard open" width="880">
</p>

The window is a view, not the program. Close it and the app keeps running in the
tray at a fraction of the cost: sampling slows down, every sensor that only the
dashboard displays stops being read at all, and both processes drop to background
priority on the efficiency cores. Memory is handed back to Windows a few seconds
later, once the heap has been compacted. Re-open it and everything comes straight
back.

**About those numbers.** They were measured on my machine, at the default 1550×930
window, with nothing else going on — not a guarantee, and yours will differ.
The dashboard paints every pixel on the CPU, so its cost scales with the
window's area and climbs when the machine is already busy; on a larger window
or under load, expect more. The tray figure is the stable one, and it is the
one that matters, because that is where the app sits ~99% of the time.

For the curious: of the dashboard's paint time, HISTORY costs the most (~21%,
four live charts), then THERMAL (~17%); the other five panels sit between 9%
and 15% each. No single box dominates.

## How it works

<p align="center">
  <img src="docs/stack.svg" alt="A C# collector feeding a WinForms dashboard and a Rust terminal UI" width="880">
</p>

One collector process reads the hardware and streams it as JSON lines. The
dashboard reads that stream and paints it. The collector is where the awkward
machine-specific knowledge lives — which thermal zone actually tracks the CPU, how
not to wake a parked GPU, which NVMe "sensors" are really SMART limits — so both
front ends stay honest about what a number means.

## Requirements

- Windows 11 (developed on 24H2)
- Nothing to install for the runtime — it uses the .NET Framework already in Windows
- **Optional:** a one-time elevated setup for fan RPM, EC temperatures and the
  Fn+Q power mode. Lenovo's WMI refuses standard users, so a small helper runs as
  SYSTEM — started on demand, and it exits two minutes after the app stops asking.

## Build and install

No SDK, no NuGet, no Visual Studio — it compiles with the C# compiler that already
ships inside Windows. From WSL:

```bash
./collector/build.sh && ./app/build.sh
powershell.exe -ExecutionPolicy Bypass -File "$(wslpath -w app/install-app.ps1)" -SourceDir "$(wslpath -w app/bin)" -Startup
```

For the Lenovo sensors, build the helper and install it once from an **admin**
PowerShell:

```bash
./windows-helper/build.sh
```

```powershell
powershell -ExecutionPolicy Bypass -File windows-helper\setup-helper.ps1
```

Then hit Start and type *Legion Vitals*. Drop `-Startup` if you would rather it not
launch at login. To remove it: **Settings → Apps → Installed apps → Legion Vitals**,
or run `app/uninstall-app.ps1`.

There is also a terminal version (`tui/`, Rust + ratatui) that reads the same
collector, if you would rather watch it from a shell.

---

## A note on this project

I built this for myself, for my own Legion 5, and it is tuned to that machine — the
sensor IDs, the thermal zones, the fan tables. It works well here. On a different
Legion, or a different laptop entirely, some readings would need remapping and
others would simply be missing.

I would genuinely like it to be more than that. If you have a Legion (or any laptop)
and want to help make this work beyond my one machine, or you are just curious how
it works, I would like to hear from you:

- **Open an issue or discussion** on this repo — the easiest place to start
- **Email:** sreeabirammandava@gmail.com

Contributions, sensor dumps from other models, or even just "here is what it got
wrong on mine" are all useful.

## Credits

The Lenovo WMI interfaces were mapped with help from
[LenovoLegionToolkit](https://github.com/BartoszCichecki/LenovoLegionToolkit).
