#Requires -RunAsAdministrator
<#
    Read-only discovery pass over Lenovo's root\wmi interfaces.

    WHY THIS EXISTS
    ---------------
    This BIOS (RYCN29WW) exposes no documented "current fan RPM" method:
    LENOVO_GAMEZONE_DATA has only GetSmartFanMode / GetFanCoolingStatus, and
    LENOVO_FAN_METHOD only has Fan_Get_Table / Fan_Set_Table. The route
    LenovoLegionToolkit uses is LENOVO_OTHER_METHOD.GetFeatureValue(id), where the
    supported ids vary per model. Rather than hardcode ids that may be wrong for
    this machine, this script enumerates what the firmware reports as supported and
    then reads each one, so the values can be identified from their actual ranges.

    SAFETY
    ------
    Getters only. SetFeatureValue, Fan_Set_Table and every other mutating method are
    never called, so this cannot change a fan curve, power limit or thermal mode.
    Nothing is installed and nothing is left running.
#>

$ErrorActionPreference = "SilentlyContinue"

function Show-Header($text) {
    Write-Host ""
    Write-Host "=== $text ===" -ForegroundColor Cyan
}

$report = [ordered]@{}

# --- 1. What the firmware says it supports ----------------------------------
Show-Header "Supported capability IDs"
$caps = @()
foreach ($cls in "LENOVO_CAPABILITY_DATA_00", "LENOVO_CAPABILITY_DATA_01", "LENOVO_CAPABILITY_DATA_02") {
    $rows = Get-CimInstance -Namespace root\wmi -ClassName $cls -ErrorAction SilentlyContinue
    foreach ($r in $rows) {
        # The three classes carry slightly different shapes; take whichever id field exists.
        $id = if ($null -ne $r.IDs) { $r.IDs } else { $r.Capability }
        if ($null -eq $id) { continue }
        $caps += [pscustomobject]@{
            Class = $cls.Replace("LENOVO_CAPABILITY_DATA_", "CAP")
            ID    = ("0x{0:X8}" -f [uint32]$id)
            Min   = $r.MinValue
            Max   = $r.MaxValue
            Def   = $r.DefaultValue
            Step  = $r.Step
        }
    }
}
if ($caps.Count -gt 0) {
    $caps | Sort-Object ID | Format-Table -AutoSize | Out-String -Width 100 | Write-Host
} else {
    Write-Host "  (none readable)" -ForegroundColor DarkGray
}
$report.capabilities = $caps

# --- 2. Read every supported id, plus a sweep of the sensor ranges -----------
# 0x0403xxxx and 0x0404xxxx are where Legion firmware groups fan/thermal sensors.
Show-Header "GetFeatureValue results"
$om = Get-CimInstance -Namespace root\wmi -ClassName LENOVO_OTHER_METHOD -ErrorAction SilentlyContinue
$values = @()
if ($om) {
    $ids = New-Object System.Collections.Generic.List[uint32]
    foreach ($c in $caps) { $ids.Add([Convert]::ToUInt32($c.ID, 16)) }
    foreach ($base in 0x04030000, 0x04040000, 0x05040000) {
        for ($i = 0; $i -lt 32; $i++) { $ids.Add([uint32]($base + $i)) }
    }

    foreach ($id in ($ids | Sort-Object -Unique)) {
        try {
            $r = Invoke-CimMethod -InputObject $om -MethodName GetFeatureValue `
                    -Arguments @{ IDs = [uint32]$id } -ErrorAction Stop
            if ($null -eq $r -or $null -eq $r.value) { continue }
            $v = [uint32]$r.value
            # 0xFFFFFFFF and 0 are the usual "unsupported" answers; keep 0 but flag it.
            if ($v -eq 4294967295) { continue }

            $guess = ""
            if ($v -ge 800 -and $v -le 9000) { $guess = "<- fan RPM?" }
            elseif ($v -ge 20 -and $v -le 110) { $guess = "<- temperature C?" }

            $values += [pscustomobject]@{
                ID = ("0x{0:X8}" -f $id); Value = $v; Guess = $guess
            }
        } catch { }
    }
}
if ($values.Count -gt 0) {
    $values | Format-Table -AutoSize | Out-String -Width 100 | Write-Host
} else {
    Write-Host "  (LENOVO_OTHER_METHOD not readable or no ids answered)" -ForegroundColor DarkGray
}
$report.feature_values = $values

# --- 3. Fan tables: give us the fan count and the RPM ceiling ---------------
Show-Header "Fan tables"
$fanTable = Get-CimInstance -Namespace root\wmi -ClassName LENOVO_FAN_TABLE_DATA -ErrorAction SilentlyContinue |
    Select-Object Fan_Id, Sensor_ID, CurrentFanMinSpeed, CurrentFanMaxSpeed, DesignMaxFanSpeedNumber, FanSpeedStep, Mode
if ($fanTable) {
    $fanTable | Format-Table -AutoSize | Out-String -Width 120 | Write-Host
} else {
    Write-Host "  LENOVO_FAN_TABLE_DATA not readable" -ForegroundColor DarkGray
}
$report.fan_table = $fanTable

$fanMax = Get-CimInstance -Namespace root\wmi -ClassName LENOVO_FAN_MAX_SPEED_DATA -ErrorAction SilentlyContinue |
    Select-Object Fan_Id, Fan_CurrentMaxSpeed, Fan_DefaultMaxSpeed, Fan_Flag
if ($fanMax) {
    $fanMax | Format-Table -AutoSize | Out-String -Width 120 | Write-Host
} else {
    Write-Host "  LENOVO_FAN_MAX_SPEED_DATA not readable ('Not supported' is normal)" -ForegroundColor DarkGray
}
$report.fan_max = $fanMax

# --- 4. GetDataByCommand, the other route LLT uses for sensor blocks ---------
Show-Header "GetDataByCommand probe"
$byCmd = @()
if ($om) {
    foreach ($cmd in 0x04030000, 0x04040000) {
        for ($i = 0; $i -lt 8; $i++) {
            try {
                $r = Invoke-CimMethod -InputObject $om -MethodName GetDataByCommand `
                        -Arguments @{ Command = [uint32]$cmd; IDs = [uint32]$i } -ErrorAction Stop
                if ($r -and $r.DataSize -gt 0) {
                    $byCmd += [pscustomobject]@{
                        Command = ("0x{0:X8}" -f $cmd); ID = $i
                        Size = $r.DataSize; Data = ($r.Data -join ",")
                    }
                }
            } catch { }
        }
    }
}
if ($byCmd.Count -gt 0) {
    $byCmd | Format-Table -AutoSize | Out-String -Width 120 | Write-Host
} else {
    Write-Host "  (nothing returned)" -ForegroundColor DarkGray
}
$report.by_command = $byCmd

# --- 5. Gamezone sanity check ------------------------------------------------
Show-Header "LENOVO_GAMEZONE_DATA"
$gz = Get-CimInstance -Namespace root\wmi -ClassName LENOVO_GAMEZONE_DATA -ErrorAction SilentlyContinue
if ($gz) {
    $gzOut = [ordered]@{
        SmartFanMode     = (Invoke-CimMethod -InputObject $gz -MethodName GetSmartFanMode).Data
        ThermalMode      = (Invoke-CimMethod -InputObject $gz -MethodName GetThermalMode).Data
        FanCoolingStatus = (Invoke-CimMethod -InputObject $gz -MethodName GetFanCoolingStatus).Data
        CPUTemp          = (Invoke-CimMethod -InputObject $gz -MethodName GetCPUTemp).Data
        GPUTemp          = (Invoke-CimMethod -InputObject $gz -MethodName GetGPUTemp).Data
    }
    $gzOut.GetEnumerator() | ForEach-Object { "  {0,-18} {1}" -f $_.Key, $_.Value } | Write-Host
    $report.gamezone = $gzOut
} else {
    Write-Host "  not readable" -ForegroundColor DarkGray
}

# --- Save a machine-readable copy -------------------------------------------
$outFile = Join-Path $env:TEMP "legion-sensor-probe.json"
$report | ConvertTo-Json -Depth 6 | Set-Content -Path $outFile -Encoding UTF8

Write-Host ""
Write-Host "Saved full report to: $outFile" -ForegroundColor Green
Write-Host "Nothing was installed and no setting was changed." -ForegroundColor DarkGray
Write-Host ""
Write-Host "Run the fan probe twice - once idle, once with the fans audibly spun up -" -ForegroundColor Yellow
Write-Host "so the id whose value tracks fan speed can be identified with confidence." -ForegroundColor Yellow
