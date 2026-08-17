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
$ScriptPath = Join-Path $InstallDir "query.ps1"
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

# --- 2. The privileged query script (fixed, read-only, no parameters) ----------
# NOTE: single-quoted here-string -> nothing below is expanded by THIS script.
$queryScript = @'
# Runs as SYSTEM via the LegionTelemetryHelper scheduled task. Read-only.
$ErrorActionPreference = "SilentlyContinue"
$out = [ordered]@{}
$out.collected_at_ms = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()

# Lenovo Gamezone WMI -- the same interface Legion Space / LenovoLegionToolkit use.
try {
    $gz = Get-CimInstance -Namespace root\wmi -ClassName LENOVO_GAMEZONE_DATA -ErrorAction Stop
    $out.raw_smart_fan_mode = (Invoke-CimMethod -InputObject $gz -MethodName GetSmartFanMode).Data
    $out.raw_thermal_mode   = (Invoke-CimMethod -InputObject $gz -MethodName GetThermalMode).Data
    $out.raw_igpu_mode      = (Invoke-CimMethod -InputObject $gz -MethodName GetIGPUModeStatus).Data
    $out.raw_igpu_supported = (Invoke-CimMethod -InputObject $gz -MethodName IsSupportIGPUMode).Data
    $out.lenovo_cpu_temp_c  = (Invoke-CimMethod -InputObject $gz -MethodName GetCPUTemp).Data
    $out.lenovo_gpu_temp_c  = (Invoke-CimMethod -InputObject $gz -MethodName GetGPUTemp).Data
    $out.lenovo_query_ok = $true
} catch {
    $out.lenovo_query_ok = $false
    $out.lenovo_error = "$($_.Exception.Message)"
}

# --- Fan RPM and EC temperature sensors -------------------------------------
# LENOVO_GAMEZONE_DATA has no fan-speed method and its GetCPUTemp/GetGPUTemp both
# return 0 on this BIOS (RYCN29WW). The working route is
# LENOVO_OTHER_METHOD.GetFeatureValue, whose ids were discovered on this machine
# with windows-helper/probe-sensors.ps1:
#
#   0x04030001 / 0x04030002  fan 1 / fan 2 tachometer, RPM
#   0x05<n>0000              EC temperature sensor <n>, degrees C
#
# The sensor numbering matches Sensor_ID in LENOVO_FAN_TABLE_DATA (1, 4 and 5 on
# this chassis), which is also where the fan RPM range comes from. Getters only.
$out.fans = @()
$out.lenovo_sensors = @()
try {
    $om = Get-CimInstance -Namespace root\wmi -ClassName LENOVO_OTHER_METHOD -ErrorAction Stop

    foreach ($f in @(@{id=1; fid=0x04030001}, @{id=2; fid=0x04030002})) {
        try {
            $v = (Invoke-CimMethod -InputObject $om -MethodName GetFeatureValue `
                    -Arguments @{ IDs = [uint32]$f.fid } -ErrorAction Stop).value
            # A stopped fan legitimately reads 0; only absurd values are rejected.
            if ($null -ne $v -and $v -lt 30000) {
                $out.fans += [ordered]@{ id = $f.id; rpm = [int]$v }
            }
        } catch {}
    }

    foreach ($s in 1, 2, 3, 4, 5, 6) {
        try {
            $id = [uint32](0x05000000 -bor ($s -shl 16))
            $v = (Invoke-CimMethod -InputObject $om -MethodName GetFeatureValue `
                    -Arguments @{ IDs = $id } -ErrorAction Stop).value
            if ($null -ne $v -and $v -gt 0 -and $v -lt 125) {
                $out.lenovo_sensors += [ordered]@{ id = $s; c = [int]$v }
            }
        } catch {}
    }
    $out.sensor_query_ok = $true
} catch {
    $out.sensor_query_ok = $false
}

# Fan RPM limits, used to scale the fan gauges rather than assuming a ceiling.
try {
    $ft = Get-CimInstance -Namespace root\wmi -ClassName LENOVO_FAN_TABLE_DATA -ErrorAction Stop |
          Select-Object -First 1
    if ($ft) {
        $out.fan_min_rpm = [int]$ft.CurrentFanMinSpeed
        $out.fan_max_rpm = [int]$ft.CurrentFanMaxSpeed
    }
} catch {}

# SSD reliability counters (requires elevation).
try {
    $rel = Get-PhysicalDisk | Get-StorageReliabilityCounter -ErrorAction Stop | Select-Object -First 1
    $out.ssd_wear_pct      = $rel.Wear
    $out.ssd_temp_c        = $rel.Temperature
    $out.ssd_poweronhours  = $rel.PowerOnHours
    $out.ssd_reliability_ok = $true
} catch {
    $out.ssd_reliability_ok = $false
}

# Atomic write: temp file then move, so a concurrent reader never sees a partial file.
$json  = $out | ConvertTo-Json -Depth 4 -Compress
$tmp   = "C:\Program Files\LegionHelper\telemetry.json.tmp"
$final = "C:\Program Files\LegionHelper\telemetry.json"
Set-Content -Path $tmp -Value $json -Encoding UTF8
Move-Item -Path $tmp -Destination $final -Force
'@

Set-Content -Path $ScriptPath -Value $queryScript -Encoding UTF8
Write-Host "  Wrote $ScriptPath"

# --- 3. Register the task: SYSTEM, highest privilege, NO trigger (manual only) --
$action = New-ScheduledTaskAction -Execute "powershell.exe" `
    -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$ScriptPath`""
$principal = New-ScheduledTaskPrincipal -UserId "S-1-5-18" -LogonType ServiceAccount -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName $TaskName -Action $action -Principal $principal `
    -Settings $settings -Description "Read-only hardware telemetry for legion-stat" -Force | Out-Null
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
Write-Host "`nVerifying script ACLs (Users should be (RX), not (F)/(M)/(W)):" -ForegroundColor Cyan
icacls $ScriptPath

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
