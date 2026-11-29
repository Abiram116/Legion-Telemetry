<p align="center">
  <img src="docs/banner.svg" alt="Legion Vitals — live hardware telemetry for the Legion 5" width="880">
</p>

<p align="center">
  <img alt="platform: Windows 11" src="https://img.shields.io/badge/Windows%2011-0B0D14?style=flat-square&logo=windows11&logoColor=22D3EE">
  <img alt="C#" src="https://img.shields.io/badge/C%23-0B0D14?style=flat-square&logo=csharp&logoColor=A78BFA">
  <img alt="Rust" src="https://img.shields.io/badge/Rust-0B0D14?style=flat-square&logo=rust&logoColor=FB923C">
</p>

A tiny hardware monitor for my Legion 5 — CPU and GPU temperature, fans, Fn+Q
power mode, memory, disk and network — with a cyberpunk dashboard that gets out of
the way in the tray.

<p align="center">
  <img src="docs/dashboard.png" alt="The Legion Vitals dashboard" width="880">
</p>

## Highlights

- **Honest sensors** — labels say where every number comes from (EC zone, thermal zone)
- **Never wakes the RTX** — reads the GPU's power state first and leaves a sleeping card alone
- **Tray first** — temperature drawn into the icon; tooltip shows power mode and GPU mode
- **Same layout on every screen** — one design, scaled to the display, no gaps
- **Cheap animations** — boot sequence, count-ups, glides; static chrome is cached

## What it costs

<p align="center">
  <img src="docs/metrics.svg" alt="~0.003% CPU and ~19 MB in the tray; ~0.3% CPU and ~86 MB with the dashboard open" width="880">
</p>

## How it works

<p align="center">
  <img src="docs/stack.svg" alt="A C# collector feeding a WinForms dashboard and a Rust terminal UI" width="880">
</p>

## Build and install

No SDK, no NuGet, no Visual Studio — it compiles with the C# compiler built into
Windows. From WSL:

```bash
./collector/build.sh && ./app/build.sh
powershell.exe -ExecutionPolicy Bypass -File "$(wslpath -w app/install-app.ps1)" -SourceDir "$(wslpath -w app/bin)" -Startup
```

Optional, for fan RPM, EC temperatures and the power mode (Lenovo's WMI needs
admin): run `./windows-helper/build.sh`, then once in an **admin** PowerShell:

```powershell
powershell -ExecutionPolicy Bypass -File windows-helper\setup-helper.ps1
```

## A note

Built for my own Legion 5 15AKP10, so sensor IDs and thermal zones are tuned to it.
If you'd like it to work on yours, open an issue or email
**sreeabirammandava@gmail.com** — sensor dumps and "it got this wrong" reports are
both welcome.

Lenovo WMI mapping helped by
[LenovoLegionToolkit](https://github.com/BartoszCichecki/LenovoLegionToolkit).
