#Requires -RunAsAdministrator
<#
    One-time elevated setup for legion-stat's privileged telemetry helper.

    Run this ONCE in an ADMIN PowerShell on the Windows side. After that, your
    normal (non-admin) `legion-stat` command in WSL can read exact Lenovo data
    (Fn+Q power mode, hybrid GPU mode, Lenovo CPU/GPU sensors, SSD wear) by
    triggering the task this script creates -- no password, no elevation of your
    daily terminal.

    SECURITY MODEL (read this):
      - The helper script lives in C:\Program Files\LegionHelper, which only
        Administrators/SYSTEM can write to. A non-admin process therefore CANNOT
        modify what runs as SYSTEM -- it can only trigger it. This closes the
        privilege-escalation hole a world-writable folder (e.g. C:\LegionHelper)
        would open.
      - The task takes no parameters and always runs one fixed, read-only script.
      - Output is written by SYSTEM to the same protected folder; you read it.

    To remove everything later:
      Unregister-ScheduledTask -TaskName 'LegionTelemetryHelper' -Confirm:$false
      Remove-Item 'C:\Program Files\LegionHelper' -Recurse -Force
#>

$ErrorActionPreference = "Stop"

$InstallDir = "C:\Program Files\LegionHelper"
$ScriptPath = Join-Path $InstallDir "query.ps1"     # legacy, removed below
$HelperPath = Join-Path $InstallDir "LegionHelper.exe"
$OutputPath = Join-Path $InstallDir "telemetry.json"
$TaskName   = "LegionTelemetryHelper"

Write-Host "== legion-stat privileged helper setup ==" -ForegroundColor Cyan

# --- 1. Protected install directory --------------------------------------------
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null

# Enforce ACLs explicitly (don't just trust inheritance):
#   SYSTEM + Administrators = full;  Users = read/execute only (cannot modify).
icacls $InstallDir /inheritance:r /grant:r `
    "*S-1-5-18:(OI)(CI)F" `
    "*S-1-5-32-544:(OI)(CI)F" `
    "*S-1-5-32-545:(OI)(CI)RX" | Out-Null

# --- 2. The privileged helper (compiled, read-only, no parameters) -------------
# LegionHelper.exe replaces the PowerShell query script this used to write.
# Each PowerShell run cost ~8.6 s of CPU; the helper is started once, answers
# "poll now" signals from the collector in milliseconds, and exits on its own
# two minutes after the app stops asking. See LegionHelper.cs.
$HelperSrc = Join-Path $PSScriptRoot "bin\LegionHelper.exe"
if (-not (Test-Path $HelperSrc)) {
    throw "bin\LegionHelper.exe not found -- run windows-helper/build.sh first"
}
# Stop a running copy so the file can be replaced.
Get-Process LegionHelper -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300
Copy-Item $HelperSrc $HelperPath -Force
Write-Host "  Installed $HelperPath"

# The old per-sample PowerShell script is no longer used.
Remove-Item $ScriptPath -Force -ErrorAction SilentlyContinue

# --- 3. Register the task: SYSTEM, highest privilege, NO trigger (manual only) --
# No execution time limit (PT0S): the helper ends itself when idle. IgnoreNew
# makes a Run while it is already alive a no-op.
$action = New-ScheduledTaskAction -Execute $HelperPath
$principal = New-ScheduledTaskPrincipal -UserId "S-1-5-18" -LogonType ServiceAccount -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit (New-TimeSpan -Seconds 0) -MultipleInstances IgnoreNew -Priority 7
Register-ScheduledTask -TaskName $TaskName -Action $action -Principal $principal `
    -Settings $settings -Description "Read-only Lenovo sensor helper for Legion Vitals" -Force | Out-Null
Write-Host "  Registered task '$TaskName' (runs as SYSTEM, no timer)"

# --- 4. Allow standard users to RUN (not modify) the task ----------------------
# Without this, a non-admin `Start-ScheduledTask` gets Access Denied.
try {
    $svc = New-Object -ComObject "Schedule.Service"
    $svc.Connect()
    $folder = $svc.GetFolder("\")
    $task = $folder.GetTask($TaskName)
    $sddl = $task.GetSecurityDescriptor(0xF)   # DACL_SECURITY_INFORMATION
    if ($sddl -notmatch "\(A;;[^;]*;;;AU\)") {
        # Read + Execute for Authenticated Users -> can enumerate and run, cannot modify.
        $sddl += "(A;;0x1200a9;;;AU)"
        $task.SetSecurityDescriptor($sddl, 0)
        Write-Host "  Granted Authenticated Users run-only permission on the task"
    }
} catch {
    Write-Warning "Could not set run permission for standard users: $($_.Exception.Message)"
    Write-Warning "If 'legion-stat' reports the helper as unavailable, grant 'Users' the"
    Write-Warning "Run permission on the '$TaskName' task manually in Task Scheduler."
}

# --- 5. Smoke test -------------------------------------------------------------
Write-Host "`nVerifying helper ACLs (Users should be (RX), not (F)/(M)/(W)):" -ForegroundColor Cyan
icacls $HelperPath

Write-Host "`nTriggering a test run..." -ForegroundColor Cyan
Start-ScheduledTask -TaskName $TaskName
Start-Sleep -Seconds 2
if (Test-Path $OutputPath) {
    Write-Host "Output produced:" -ForegroundColor Green
    Get-Content $OutputPath
} else {
    Write-Warning "No output yet -- the task may still be starting. Re-run 'legion-stat' shortly."
}

Write-Host "`nDone. In WSL, 'legion-stat' will now pick up the exact Lenovo data automatically." -ForegroundColor Green
