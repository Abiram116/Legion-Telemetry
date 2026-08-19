# LibreHardwareMonitorLib in-process probing — findings

Notes from getting `LibreHardwareMonitorLib.dll` working in-process (no separate
LibreHardwareMonitor install), referenced from `collector/Sensors.cs`,
`windows-helper/setup-helper.ps1` and `windows-helper/lhm-cpu-probe.cs`.

## 1. MSR-backed sensors need elevation, and fail silently

`Computer.Open()` with `IsCpuEnabled = true` works fine unprivileged for most
sensors (load, clocks, GPU/memory/storage sensors). But the CPU's true
Tctl/Tdie temperature and package power are backed by MSR reads through LHM's
kernel-mode driver, and **read as a plain `0` rather than throwing or returning
null** when the process isn't elevated.

Confirmed by direct comparison on this machine (Legion 5 15AKP10, Ryzen AI 7
350):

| | unelevated | elevated |
|---|---|---|
| `Core (Tctl/Tdie)` | `0` | `55.37` (later run: `48.1`, `48.5`) |
| CPU `Package` power | `0` | `12.53` (later run: `5.1`) |
| GPU/memory/storage sensors | real values | real values |

A `0` from these two specific sensors must be treated as "no reading," never
as a real 0°C/0W value.

## 2. No persistent bypass — elevation is needed every time

After an elevated run loaded the driver once, a subsequent *unelevated* run
still read `0` for Tctl/Tdie. The driver does not stay resident with an open
ACL the way some WinRing0-based tools do on other systems — each process that
wants MSR access needs its own elevation.

This ruled out "run elevated once, then anyone can read it" and settled the
architecture: the main collector runs unprivileged and reads everything except
Tctl/Tdie/package power in-process; those two come from the existing
SYSTEM-elevated scheduled task (the same one that already supplies Lenovo EC
sensor data), via `lhm-cpu-probe.exe`.

## 3. `Add-Type`-hosted LHM code silently returns null sensors inside `powershell.exe`

An initial attempt read the CPU probe logic directly in the SYSTEM task's
PowerShell script, via:

```powershell
Add-Type -Path "...\LibreHardwareMonitorLib.dll"
Add-Type -TypeDefinition "... IVisitor implementation ..." -ReferencedAssemblies "...\LibreHardwareMonitorLib.dll"
$computer = New-Object LibreHardwareMonitor.Hardware.Computer
$computer.IsCpuEnabled = $true
$computer.Open()
$computer.Accept((New-Object MyVisitor))
# $sensor.Value.HasValue is $false for EVERY sensor here, including
# non-privileged ones like per-core Load%.
```

Every sensor value — including ones that don't need elevation — came back
`null`, elevated or not, with or without a warm-up delay and a second
`Accept()` call. But `$computer.GetReport()` (LHM's own diagnostic dump,
called on the exact same `Computer` object right after) showed correct, live
values for everything, including `Core (Tctl/Tdie)`.

That rules out a timing/warm-up issue — the underlying driver and sensor tree
were genuinely populated; only *this process's* reads of `.Value` came back
empty. Likely culprit: `Assembly.GetEntryAssembly()` returns `null` when
hosted inside `powershell.exe` (a known .NET hosting quirk — entry assembly is
only set when the CLR is bootstrapped by a managed `Main()`, not via
PowerShell's native host). If LHM's driver bootstrap or backend selection
depends on that value internally, PowerShell hosting would explain a
first-class, silent failure mode invisible to the outer `try`/`catch`.

**Fix:** don't run LHM logic hosted inside `powershell.exe` at all. A tiny
standalone compiled exe (`lhm-cpu-probe.exe`) running the identical
Open/Accept/read logic works correctly, elevated or not — confirmed by direct
side-by-side test. The SYSTEM task shells out to it and parses its JSON stdout
instead of loading the library itself.

## 4. Dependency set

`LibreHardwareMonitorLib.dll` (net-framework build, `ImageRuntimeVersion
v4.0.30319`) needs its full transitive dependency set sitting beside it at
runtime — the C# compiler only needs it as a `/reference:`, but missing any of
the following throws `FileNotFoundException` at whichever `Computer.Open()`
group first needs it:

```
HidSharp.dll, RAMSPDToolkit-NDD.dll, DiskInfoToolkit.dll, BlackSharp.Core.dll,
System.Buffers.dll, System.Memory.dll, System.Numerics.Vectors.dll,
System.Runtime.CompilerServices.Unsafe.dll, Microsoft.Bcl.AsyncInterfaces.dll,
Microsoft.Bcl.HashCode.dll, System.CodeDom.dll, System.Collections.Immutable.dll,
System.Formats.Nrbf.dll, System.IO.Pipelines.dll, System.Reflection.Metadata.dll,
System.Resources.Extensions.dll, System.Security.AccessControl.dll,
System.Security.Principal.Windows.dll, System.Text.Encodings.Web.dll,
System.Text.Json.dll, System.Threading.AccessControl.dll,
System.Threading.Tasks.Extensions.dll
```

All pulled from the same GitHub release zip as `LibreHardwareMonitorLib.dll`
itself (the "LibreHardwareMonitor.zip" asset, not the ".NET 10" one) to
guarantee exact version compatibility — NuGet packages of these individually
gave version mismatches requiring binding redirects; the versions bundled in
LHM's own release don't need any.
