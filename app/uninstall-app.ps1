<#
    Removes Legion Vitals completely and then proves it.

    Everything this app creates is per-user and needs no elevation:
      1. %LOCALAPPDATA%\Programs\LegionVitals   (the two exes + this script)
      2. the Start Menu shortcut
      3. HKCU ...\Run\LegionVitals              (auto-start)
      4. HKCU ...\StartupApproved\Run           (Task Manager's enable/disable record)
      5. HKCU ...\Uninstall\LegionVitals        (the Settings > Installed apps entry)

    It writes no config or data directories, so there is nothing hidden left in
    AppData once the install folder is gone. Windows separately accumulates two
    traces just from having launched an exe -- MuiCache and the Compatibility
    Assistant store -- and those are swept too, since they name our binaries.

    Two things are deliberately NOT removed by default because they are separate,
    optional installs that this app only reads from:
      * the Lenovo SYSTEM helper (C:\Program Files\LegionHelper + its scheduled
        task). Pass -IncludeHelper to remove it; that part needs an elevated shell.
      * LibreHardwareMonitor, which is third-party software you installed yourself.

    The WSL-side terminal build (~/.local/bin/legion-stat) is also untouched --
    it is a Linux path this script cannot sensibly manage. Remove it with:
        rm -f ~/.local/bin/legion-stat ~/.local/bin/legion-collector-*.exe
#>

param(
    # Also remove the privileged Lenovo helper. Requires an elevated PowerShell.
    [switch]$IncludeHelper
)

$ErrorActionPreference = "Stop"

$InstallDir = Join-Path $env:LOCALAPPDATA "Programs\LegionVitals"
$Lnk        = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\Legion Vitals.lnk"
$RunKey     = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
$Approved   = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"
$UninstKey  = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\LegionVitals"
$MuiCache   = "HKCU:\Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache"
$CompatStore= "HKCU:\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store"

Write-Host "== Legion Vitals uninstall ==" -ForegroundColor Cyan

# --- 1. stop anything running, or the files stay locked -------------------------
foreach ($name in "LegionVitals", "legion-collector") {
    Get-Process $name -ErrorAction SilentlyContinue | ForEach-Object {
        Write-Host "  stopping $name (pid $($_.Id))"
        try { $_.Kill(); $_.WaitForExit(4000) } catch { }
    }
}
Start-Sleep -Milliseconds 400

# --- 2. installed files --------------------------------------------------------
# -Force covers hidden and read-only entries. This script lives inside the folder
# it is deleting, which is fine: PowerShell reads the whole file before executing
# and holds no lock on it.
if (Test-Path $InstallDir) {
    Remove-Item $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path $InstallDir) {
        Write-Warning "  could not fully remove $InstallDir (something may still hold a file)"
    } else {
        Write-Host "  removed $InstallDir" -ForegroundColor Green
    }
} else {
    Write-Host "  (nothing installed at $InstallDir)" -ForegroundColor DarkGray
}

# --- 3. Start Menu shortcut ----------------------------------------------------
if (Test-Path $Lnk) {
    Remove-Item $Lnk -Force
    Write-Host "  removed Start Menu shortcut" -ForegroundColor Green
}

# --- 4. registry -------------------------------------------------------------
Remove-ItemProperty -Path $RunKey -Name "LegionVitals" -ErrorAction SilentlyContinue
if (Test-Path $Approved) {
    # Clearing this matters: a leftover "disabled" record would be inherited by a
    # future reinstall, which would then silently refuse to auto-start.
    Remove-ItemProperty -Path $Approved -Name "LegionVitals" -ErrorAction SilentlyContinue
}
Write-Host "  removed startup entries" -ForegroundColor Green

if (Test-Path $UninstKey) {
    Remove-Item $UninstKey -Recurse -Force
    Write-Host "  removed Installed-apps entry" -ForegroundColor Green
}

# --- 5. traces Windows created just from launching the exes -------------------
foreach ($pair in @(@{K=$MuiCache; N='MuiCache'}, @{K=$CompatStore; N='Compatibility Assistant'})) {
    if (-not (Test-Path $pair.K)) { continue }
    $hits = (Get-Item $pair.K).Property | Where-Object { $_ -match 'LegionVitals|legion-collector' }
    foreach ($h in $hits) {
        Remove-ItemProperty -Path $pair.K -Name $h -ErrorAction SilentlyContinue
    }
    if ($hits) { Write-Host "  cleared $($hits.Count) $($pair.N) entr$(if($hits.Count -eq 1){'y'}else{'ies'})" -ForegroundColor Green }
}

# --- 6. optionally the privileged Lenovo helper -------------------------------
if ($IncludeHelper) {
    $elevated = ([Security.Principal.WindowsPrincipal] `
        [Security.Principal.WindowsIdentity]::GetCurrent()
        ).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

    if (-not $elevated) {
        Write-Warning "  -IncludeHelper needs an elevated PowerShell; skipping the helper."
        Write-Warning "  Re-run this script as Administrator to remove it."
    } else {
        try {
            Unregister-ScheduledTask -TaskName 'LegionTelemetryHelper' -Confirm:$false -ErrorAction SilentlyContinue
            Write-Host "  unregistered LegionTelemetryHelper task" -ForegroundColor Green
        } catch { }
        if (Test-Path 'C:\Program Files\LegionHelper') {
            Remove-Item 'C:\Program Files\LegionHelper' -Recurse -Force -ErrorAction SilentlyContinue
            Write-Host "  removed C:\Program Files\LegionHelper" -ForegroundColor Green
        }
    }
}

# --- 7. verify, rather than assume -------------------------------------------
Write-Host ""
Write-Host "Verifying..." -ForegroundColor Cyan
$left = @()
if (Test-Path $InstallDir) { $left += "files: $InstallDir" }
if (Test-Path $Lnk)        { $left += "shortcut: $Lnk" }
if (Test-Path $UninstKey)  { $left += "registry: $UninstKey" }
if ((Get-ItemProperty $RunKey -Name 'LegionVitals' -ErrorAction SilentlyContinue)) {
    $left += "registry: Run\LegionVitals"
}
foreach ($k in @($MuiCache, $CompatStore)) {
    if (-not (Test-Path $k)) { continue }
    if ((Get-Item $k).Property | Where-Object { $_ -match 'LegionVitals|legion-collector' }) {
        $left += "registry trace: $k"
    }
}

if ($left.Count -eq 0) {
    Write-Host "  clean - nothing left behind." -ForegroundColor Green
} else {
    Write-Warning "  still present:"
    $left | ForEach-Object { Write-Warning "    $_" }
}

if (-not $IncludeHelper) {
    $helperThere = (Test-Path 'C:\Program Files\LegionHelper') -or
                   [bool](Get-ScheduledTask -TaskName 'LegionTelemetryHelper' -ErrorAction SilentlyContinue)
    if ($helperThere) {
        Write-Host ""
        Write-Host "The Lenovo helper is still installed (it is a separate, optional component)." -ForegroundColor DarkGray
        Write-Host "To remove it too, re-run as Administrator with -IncludeHelper." -ForegroundColor DarkGray
    }
}
