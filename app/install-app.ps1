<#
    Installs the dashboard to a local Windows folder. No admin rights needed.

    WHY COPY OFF THE WSL PATH
    -------------------------
    Running the exe straight from \\wsl.localhost\... makes Windows show
    "We can't verify who created this file" on every single launch, because UNC
    paths are treated as an untrusted zone. Copying to a local NTFS folder ends
    that permanently.

    It also fixes two other things we hit:
      * Windows caches executables by path over WSL interop, so replacing a .exe
        in place could keep running the stale image.
      * The Run key and Start Menu shortcut need a stable local path to point at.

    Target is %LOCALAPPDATA%\Programs\LegionVitals -- the conventional per-user
    location (the same place VS Code and similar tools install), so this needs no
    elevation and touches nothing machine-wide.
#>

param(
    # Directory holding the freshly built LegionVitals.exe and legion-collector.exe.
    [Parameter(Mandatory = $true)][string]$SourceDir,
    # Register to start automatically at login (appears in Task Manager > Startup).
    [switch]$Startup
)

$ErrorActionPreference = "Stop"

$InstallDir = Join-Path $env:LOCALAPPDATA "Programs\LegionVitals"
$AppExe = Join-Path $InstallDir "LegionVitals.exe"

Write-Host "== Legion Vitals install ==" -ForegroundColor Cyan
Write-Host "  from: $SourceDir"
Write-Host "  to:   $InstallDir"

# --- 1. stop a running copy, otherwise the file is locked -----------------------
Get-Process LegionVitals -ErrorAction SilentlyContinue | ForEach-Object {
    Write-Host "  stopping running instance (pid $($_.Id))"
    $_.Kill(); $_.WaitForExit(4000)
}
Get-Process legion-collector -ErrorAction SilentlyContinue | ForEach-Object {
    $_.Kill(); $_.WaitForExit(2000)
}

# --- 2. copy the payload -------------------------------------------------------
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null

$app = Get-ChildItem -Path $SourceDir -Filter "LegionVitals.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $app) { throw "LegionVitals.exe not found in $SourceDir - run app/build.sh first" }
Copy-Item $app.FullName $AppExe -Force

# The collector may carry a content-hash suffix; the app accepts either name, but
# normalising to the plain name here keeps the install folder tidy.
$col = Get-ChildItem -Path $SourceDir -Filter "legion-collector*.exe" -ErrorAction SilentlyContinue |
       Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $col) { throw "legion-collector*.exe not found in $SourceDir - run collector/build.sh first" }
Copy-Item $col.FullName (Join-Path $InstallDir "legion-collector.exe") -Force

# The .config files sit beside their exe and carry the GC settings (no
# background GC thread, workstation heap). Without them the CLR silently falls
# back to defaults and the process is measurably fatter.
Get-ChildItem -Path $SourceDir -Filter "*.exe.config" -ErrorAction SilentlyContinue | ForEach-Object {
    Copy-Item $_.FullName (Join-Path $InstallDir $_.Name) -Force
}

# Remove any stale hashed collectors left by earlier installs.
Get-ChildItem -Path $InstallDir -Filter "legion-collector-*.exe" -ErrorAction SilentlyContinue |
    Remove-Item -Force -ErrorAction SilentlyContinue

Write-Host "  copied $([math]::Round(((Get-Item $AppExe).Length + (Get-Item (Join-Path $InstallDir 'legion-collector.exe')).Length)/1KB)) KB" -ForegroundColor Green

# --- 3. the uninstaller, copied in so it lives at a stable local path ----------
# Settings' Uninstall button has to invoke something that will still be there
# later; pointing it at the WSL copy would break the moment the repo moves.
Copy-Item (Join-Path $PSScriptRoot "uninstall-app.ps1") (Join-Path $InstallDir "uninstall-app.ps1") -Force

# --- 4. register in Settings > Apps > Installed apps ---------------------------
# Windows builds that list from the Uninstall registry key, not from the file
# system, so an app that merely copies files in is invisible there. HKCU is the
# right hive for a per-user install and needs no elevation.
$uninstKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\LegionVitals"
New-Item -Path $uninstKey -Force | Out-Null
$sizeKb = [int](((Get-ChildItem $InstallDir -File | Measure-Object -Property Length -Sum).Sum) / 1KB)
$props = @{
    DisplayName     = "Legion Vitals"
    DisplayVersion  = "1.0.0"
    Publisher       = "abiram"
    InstallLocation = $InstallDir
    InstallDate     = (Get-Date -Format "yyyyMMdd")
    DisplayIcon     = "$AppExe,0"
    UninstallString = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$InstallDir\uninstall-app.ps1`""
    EstimatedSize   = $sizeKb          # Settings shows this as the app's size
    NoModify        = 1                # no "Modify" button; there is nothing to modify
    NoRepair        = 1
    URLInfoAbout    = "https://github.com/Abiram116/Legion-Telemetry"
}
foreach ($k in $props.Keys) {
    $type = if ($k -in @("EstimatedSize", "NoModify", "NoRepair")) { "DWord" } else { "String" }
    New-ItemProperty -Path $uninstKey -Name $k -Value $props[$k] -PropertyType $type -Force | Out-Null
}
Write-Host "  registered in Settings > Apps > Installed apps ($sizeKb KB)" -ForegroundColor Green

# --- 5. Start Menu shortcut, so Windows Search can find it ---------------------
# Search indexes the Start Menu; without a shortcut here the app is unfindable by
# name no matter where the exe lives.
$startMenu = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs"
$lnk = Join-Path $startMenu "Legion Vitals.lnk"
$shell = New-Object -ComObject WScript.Shell
$sc = $shell.CreateShortcut($lnk)
$sc.TargetPath = $AppExe
$sc.WorkingDirectory = $InstallDir
$sc.IconLocation = "$AppExe,0"
$sc.Description = "Live hardware telemetry for the Legion 5"
$sc.Save()
Write-Host "  Start Menu shortcut: $lnk" -ForegroundColor Green

# --- 6. optional auto-start ----------------------------------------------------
if ($Startup) {
    $runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
    New-Item -Path $runKey -Force | Out-Null
    # --tray so a boot-time launch goes to the notification area rather than
    # throwing a window at you during login.
    Set-ItemProperty -Path $runKey -Name "LegionVitals" -Value "`"$AppExe`" --tray"

    # Clear any previous Task Manager "disabled" record, otherwise the entry looks
    # registered but Windows keeps refusing to launch it.
    $approved = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"
    if (Test-Path $approved) {
        Remove-ItemProperty -Path $approved -Name "LegionVitals" -ErrorAction SilentlyContinue
    }
    Write-Host "  registered for startup (toggle it in Task Manager > Startup apps)" -ForegroundColor Green
}

Write-Host ""
Write-Host "Done. Launch it from the Start menu by typing: Legion Vitals" -ForegroundColor Green
Write-Host "Installed exe: $AppExe" -ForegroundColor DarkGray
