param(
    [ValidateSet('', 'status', 'on', 'off', 'toggle', 'restore', 'snapshot', 'sample', 'recovery', 'gamingapply',
        'gpu:status', 'gpu:on', 'gpu:off',
        'gaming:status', 'gaming:mode:quiet', 'gaming:mode:default', 'gaming:mode:extreme',
        'gaming:mode:ac:quiet', 'gaming:mode:ac:default', 'gaming:mode:ac:extreme',
        'gaming:mode:dc:quiet', 'gaming:mode:dc:default', 'gaming:mode:dc:extreme',
        'gaming:fan:auto', 'gaming:fan:max', 'gaming:fan:ac:auto', 'gaming:fan:ac:max',
        'gaming:fan:dc:auto', 'gaming:fan:dc:max', 'gaming:fan:custom:*', 'gaming:fan:ac:custom:*',
        'gaming:fan:dc:custom:*',
        'disks:status')]
    [string]$Action = ''
)

<#
    battctl-worker.ps1
    Executed by the "BattCtl" scheduled task as NT AUTHORITY\SYSTEM.
    Pinned to Windows PowerShell 5.1 (Get-WmiObject is unavailable in PS7).

    Interface (root\WMI : BatteryControl):
        SetBatteryHealthControl(uBatteryNo=1, uFunctionMask, uFunctionStatus=0|1, uReservedIn[5])
        GetBatteryHealthControlStatus(uBatteryNo=1, uFunctionQuery=1, uReserved[2])
      .uReturn[0]          = 0 on success
      mask 1 (charge limit):
        .uFunctionStatus[0] = 1 -> limit ON (80%) | 0 -> limit OFF (100%)
      mask 2 (battery calibration):
        .uFunctionStatus[1] = 1 -> cycle ON | 0 -> cycle OFF
        .uFunctionList      = bit 2 set -> the firmware supports calibration

    Mailbox (C:\ProgramData\battctl\mailbox):
        request.txt : "<nonce>|<command>"
                      command in {status,on,off,toggle,snapshot,calibration:on,
                                  calibration:off,calibration:status,
                                  gpu:status,gpu:on,gpu:off,
                                  gaming:status,gaming:mode:quiet,gaming:mode:default,
                                  gaming:mode:extreme,gaming:fan:auto,gaming:fan:max,
                                  gaming:fan:custom:<cpuPercent>:<gpuPercent>,
                                  plus the per-power-context forms
                                  gaming:mode:<ac|dc>:<quiet|default|extreme>,
                                  gaming:fan:<ac|dc>:auto, gaming:fan:<ac|dc>:max,
                                  gaming:fan:<ac|dc>:custom:<cpuPercent>:<gpuPercent>}
                      plus the app-only management commands (never exposed by
                      battctl.ps1; see "Services & Startup" in the spec):
                                  task:enable:<BattCtl|BattCtlHistory|BattCtlResume>
                                  task:disable:<BattCtl|BattCtlHistory|BattCtlResume>
                                  service:<auto|manual>:<base64url service name>
        result.txt  : "<nonce>|<exitcode>" NL <message lines...>

    Exit: 0 ok | 1 wmi/provider failure | 2 feature absent (or no NVIDIA dGPU for gpu:*;
          or no AcerGamingFunction instance for gaming:*)
          | 4 bad request | 5 refused by a safety guard (gpu:* display guard, or the
            gaming:* manual-write-to-active-context power guard; saving an
            inactive-context preference and gamingapply are never refused)
          | 6 refused while a battery calibration cycle is running
          | 7 management refused: the named task or service is unknown, denied,
            protected, unsupported, or its recovery precondition is missing;
            no write was attempted

    -Action recovery is the hidden BattCtlRecovery task's mode: it consumes
    the mailbox itself (nonce-tagged like every other request), accepts only
    task:enable:BattCtl, and exists so the app can re-enable a disabled BattCtl
    task without UAC.

    Firmware access is serialized with the Global\battctl-firmware mutex
    (Invoke-FirmwareLocked): every BatteryControl read-modify-write, every
    AcerGamingFunction gaming read/write, and the
    snapshot/status control read hold it, so a mailbox command and a direct
    boot/restore run can never interleave their read-modify-write pairs.
    Its bounded 10 s wait keeps every path inside the task's 60 s cap.

    Snapshot schema 4 adds a "calibration" object
    (supported / on / startedAt, startedAt always null in v1).

    Snapshot schema 5 adds a "gaming" object
    (present / powerMode / batteryBoost / cpuTempC / gpuTempC / systemTempC /
    cpuFanRpm / gpuFanRpm / cpuFanMode / gpuFanMode / cpuFanPercent /
    gpuFanPercent / coolBoost / error; null means unknown, never coerced).

    Snapshot schema 6 adds per-power-context gaming preferences to the
    "gaming" object (desiredAcMode / desiredDcMode / desiredAcFan /
    desiredDcFan / desiredAcFanCpu / desiredAcFanGpu / desiredDcFanCpu /
    desiredDcFanGpu / powerContext; all null when no preference is saved).
    The firmware fields keep their schema-5 meaning: current values only.
#>
$ErrorActionPreference = 'Stop'

$Mailbox = 'C:\ProgramData\battctl\mailbox'
$ReqPath = Join-Path $Mailbox 'request.txt'
$ResPath = Join-Path $Mailbox 'result.txt'
$DataDir = 'C:\ProgramData\battctl'
$DesiredPath = Join-Path $DataDir 'desired.txt'
$RestoreLogPath = Join-Path $DataDir 'restore.log'
$HistoryDir = Join-Path $DataDir 'history'
$HistoryRetentionDays = 90

$script:msg = New-Object System.Collections.Generic.List[string]
function Say([string]$s) { $script:msg.Add([string]$s) }
function Emit([string]$nonce, [int]$code) {
    $lines = @("$nonce|$code") + $script:msg
    [IO.File]::WriteAllLines($ResPath, $lines, (New-Object System.Text.UTF8Encoding($false)))
    exit $code
}

function Log-Direct([string]$s) {
    if ([string]::IsNullOrEmpty($Action)) { return }
    try {
        New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
        $line = '[{0}] {1}' -f (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'), $s
        Add-Content -LiteralPath $RestoreLogPath -Value $line -Encoding ASCII
        $lines = [IO.File]::ReadAllLines($RestoreLogPath)
        if ($lines.Count -gt 200) {
            $keep = $lines[($lines.Count - 200)..($lines.Count - 1)]
            [IO.File]::WriteAllLines($RestoreLogPath, $keep, (New-Object System.Text.ASCIIEncoding))
        }
    } catch {
        # Logging must not change the worker exit code or operation outcome.
        Write-Debug $_.Exception.Message
    }
}

function Direct-Exit([int]$code, [string]$message) {
    if (-not [string]::IsNullOrEmpty($message)) { Log-Direct $message }
    exit $code
}

function Save-DesiredState([int]$state) {
    New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
    [IO.File]::WriteAllText($DesiredPath, [string]$state, (New-Object System.Text.UTF8Encoding($false)))
}

# ---------------- Gaming power-context preferences --------------------------
# One preferred gaming mode and fan behavior per power context (AC / DC),
# stored like the charge-limit desired.txt: UTF-8 no BOM, one value per
# file in $DataDir. gamingapply (the BattCtlPower task and the restore
# path) applies the active context's preferences; the manual commands
# save them. An absent, empty or invalid file reads as $null (no
# preference) - never as a guessed value.

function Get-GamingPreferencePath([string]$Kind, [string]$Context) {
    return Join-Path $DataDir ('gaming-{0}-{1}.txt' -f $Kind, $Context)
}

function Save-GamingPreference([string]$Kind, [string]$Context, [string]$Value) {
    # Callers validate first; this writes exactly what it is given.
    New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
    [IO.File]::WriteAllText((Get-GamingPreferencePath $Kind $Context), $Value, (New-Object System.Text.UTF8Encoding($false)))
}

function Read-GamingPreference([string]$Kind, [string]$Context) {
    # Validated content or $null. Mode: quiet|default|extreme. Fan: auto,
    # max, or custom:<cpu>:<gpu> with both percents in 20..100 (the file is
    # only ever written with validated values; anything else is ignored).
    $text = $null
    try { $text = [IO.File]::ReadAllText((Get-GamingPreferencePath $Kind $Context)) } catch { return $null }
    if ($null -eq $text) { return $null }
    $text = $text.Trim()
    if ($Kind -eq 'mode') {
        if ($text -in @('quiet', 'default', 'extreme')) { return $text }
        return $null
    }
    if ($text -in @('auto', 'max')) { return $text }
    $customFileMatch = [regex]::Match($text, '^custom:(\d+):(\d+)$')
    if ($customFileMatch.Success) {
        $cpuFile = [int]$customFileMatch.Groups[1].Value
        $gpuFile = [int]$customFileMatch.Groups[2].Value
        if ($cpuFile -ge 20 -and $cpuFile -le 100 -and $gpuFile -ge 20 -and $gpuFile -le 100) { return $text }
    }
    return $null
}

function Get-GamingPowerContext {
    # Active context from the battery telemetry: 'ac' / 'dc', or $null when
    # the power state is unknown. Unknown never guesses a context.
    $telemetry = Get-BatteryTelemetry
    if ($telemetry.powerOnline -eq $true) { return 'ac' }
    if ($telemetry.powerOnline -eq $false) { return 'dc' }
    return $null
}

function Get-GamingDesiredSnapshot {
    # The schema-6 desired* + powerContext fields. Dict values are $null
    # when the preference file is absent/empty/invalid. Fan cpu/gpu are
    # set only when that context's fan is custom. powerOnly $null when the
    # power state is unknown.
    $desired = [ordered]@{
        desiredAcMode = $null
        desiredDcMode = $null
        desiredAcFan = $null
        desiredDcFan = $null
        desiredAcFanCpu = $null
        desiredAcFanGpu = $null
        desiredDcFanCpu = $null
        desiredDcFanGpu = $null
        powerContext = $null
    }
    $acMode = Read-GamingPreference 'mode' 'ac'
    $dcMode = Read-GamingPreference 'mode' 'dc'
    $acFan = Read-GamingPreference 'fan' 'ac'
    $dcFan = Read-GamingPreference 'fan' 'dc'
    $desired.desiredAcMode = $acMode
    $desired.desiredDcMode = $dcMode
    foreach ($fanEntry in @(
        @{ Fan = $acFan; Kind = 'desiredAcFan'; CpuKey = 'desiredAcFanCpu'; GpuKey = 'desiredAcFanGpu' },
        @{ Fan = $dcFan; Kind = 'desiredDcFan'; CpuKey = 'desiredDcFanCpu'; GpuKey = 'desiredDcFanGpu' })) {
        if ($null -eq $fanEntry.Fan) { continue }
        $fanCustomMatch = [regex]::Match($fanEntry.Fan, '^custom:(\d+):(\d+)$')
        if ($fanCustomMatch.Success) {
            $desired[$fanEntry.Kind] = 'custom'
            $desired[$fanEntry.CpuKey] = [int]$fanCustomMatch.Groups[1].Value
            $desired[$fanEntry.GpuKey] = [int]$fanCustomMatch.Groups[2].Value
        } else {
            $desired[$fanEntry.Kind] = $fanEntry.Fan
        }
    }
    $desired.powerContext = Get-GamingPowerContext
    return $desired
}

function Invoke-GamingOperationModeVerified([string]$ModeName) {
    # Caller holds the firmware lock. Throws with the actual firmware
    # state in the message when read-back does not match.
    $modeByte = $null
    switch ($ModeName) {
        'quiet' { $modeByte = 0 }
        'default' { $modeByte = 1 }
        'extreme' { $modeByte = 4 }
    }
    $payload = ([uint64]$modeByte -shl 8) -bor [uint64]0x0B
    $null = Invoke-AcerGamingSet -MethodName 'SetGamingMiscSetting' -Payload $payload
    Start-Sleep -Milliseconds 700
    $actual = Get-GamingOperationMode
    if ($actual -ne $ModeName) {
        $seen = if ($null -eq $actual) { 'unknown' } else { $actual }
        throw ('operation mode write to {0} did not verify on read-back (now: {1}); the firmware rejected or ignored the change' -f $ModeName, $seen)
    }
}

function Invoke-GamingFanBehaviorVerified([string]$TargetWord) {
    # Caller holds the firmware lock. $TargetWord is 'auto' or 'turbo'.
    $targetMode = 1
    if ($TargetWord -eq 'turbo') { $targetMode = 2 }
    $payload = ([uint64]9) -bor ([uint64]$targetMode -shl 16) -bor ([uint64]$targetMode -shl 22)
    $null = Invoke-AcerGamingSet -MethodName 'SetGamingFanBehavior' -Payload $payload
    Start-Sleep -Milliseconds 700
    $actual = Get-GamingFanModes
    if ($null -eq $actual -or $actual.cpu -ne $TargetWord -or $actual.gpu -ne $TargetWord) {
        $seen = 'unknown'
        if ($null -ne $actual) { $seen = ('cpu={0}, gpu={1}' -f $actual.cpu, $actual.gpu) }
        throw ('fan behavior write to {0} did not verify on read-back (now: {1})' -f $TargetWord, $seen)
    }
}

function Invoke-GamingFanCustomVerified([int]$CpuPercent, [int]$GpuPercent) {
    # Caller holds the firmware lock. Behavior first, then the two speeds,
    # then one combined read-back. On any failure the firmware is left
    # exactly as it stands and the error reports what was verified: no
    # silent rollback is attempted.
    $behaviorPayload = ([uint64]9) -bor ([uint64]3 -shl 16) -bor ([uint64]3 -shl 22)
    $null = Invoke-AcerGamingSet -MethodName 'SetGamingFanBehavior' -Payload $behaviorPayload
    try {
        $cpuPayload = ([uint64]$CpuPercent -shl 8) -bor [uint64]1
        $null = Invoke-AcerGamingSet -MethodName 'SetGamingFanSpeed' -Payload $cpuPayload
        $gpuPayload = ([uint64]$GpuPercent -shl 8) -bor [uint64]4
        $null = Invoke-AcerGamingSet -MethodName 'SetGamingFanSpeed' -Payload $gpuPayload
    } catch {
        throw ('custom fan speeds were only partially applied ({0}); fan behavior is now custom, speeds are unverified. No rollback was attempted.' -f $_.Exception.Message)
    }
    Start-Sleep -Milliseconds 700
    $actualModes = Get-GamingFanModes
    $actualCpu = Get-GamingPackedValue 'GetGamingFanSpeed' 1
    $actualGpu = Get-GamingPackedValue 'GetGamingFanSpeed' 4
    $problems = @()
    if ($null -eq $actualModes -or $actualModes.cpu -ne 'custom' -or $actualModes.gpu -ne 'custom') {
        $problems += 'fan behavior is not custom/custom on read-back'
    }
    if ($actualCpu -ne $CpuPercent) { $problems += ('cpu fan percent reads back {0}, wanted {1}' -f $actualCpu, $CpuPercent) }
    if ($actualGpu -ne $GpuPercent) { $problems += ('gpu fan percent reads back {0}, wanted {1}' -f $actualGpu, $GpuPercent) }
    if ($problems.Count -gt 0) {
        throw ('custom fan write did not verify ({0}); the firmware was left as-is, no rollback was attempted.' -f ($problems -join '; '))
    }
}

function Invoke-GamingApplyCurrentContext {
    # Applies the saved mode+fan preference for the power context that is
    # active right now. Shared by -Action gamingapply (the BattCtlPower
    # poll) and the restore path. Returns @{ code; message } and never
    # throws. Idempotent: a preference the firmware already matches is a
    # no-op, so the 1-minute poll writes rarely. No powerOnline -> no-op
    # (never guesses); no saved preference -> no-op; gaming instance
    # absent -> no-op 0 (a machine without the interface must not error
    # the task). The AC/40% guard does NOT apply here: the DC preference
    # exists to be applied unplugged. Every write is read-back verified;
    # a verify failure is code 1 with the actual firmware state and no
    # rollback.
    $context = Get-GamingPowerContext
    $contextWord = 'unknown'
    if ($null -ne $context) { $contextWord = $context }
    if ($null -eq $context) {
        return @{ code = 0; message = 'gamingapply: power state unknown; nothing applied.' }
    }
    $desiredMode = Read-GamingPreference 'mode' $context
    $desiredFan = Read-GamingPreference 'fan' $context
    if ($null -eq $desiredMode -and $null -eq $desiredFan) {
        return @{ code = 0; message = ('gamingapply: no saved gaming preference for context {0}; nothing applied.' -f $context) }
    }
    if ($null -eq (Get-AcerGamingInstance)) {
        return @{ code = 0; message = 'gamingapply: AcerGamingFunction instance not found; nothing applied.' }
    }
    try {
        $changed = $null
        Invoke-FirmwareLocked {
            $changed = @()
            if ($null -ne $desiredMode) {
                $actualMode = Get-GamingOperationMode
                if ($actualMode -ne $desiredMode) {
                    Invoke-GamingOperationModeVerified $desiredMode
                    $changed += ('mode=' + $desiredMode)
                }
            }
            if ($null -ne $desiredFan) {
                $fanCustomApply = [regex]::Match($desiredFan, '^custom:(\d+):(\d+)$')
                if ($desiredFan -eq 'auto' -or $desiredFan -eq 'max') {
                    $wantedWord = 'auto'
                    if ($desiredFan -eq 'max') { $wantedWord = 'turbo' }
                    $actualFanModes = Get-GamingFanModes
                    if ($null -eq $actualFanModes -or $actualFanModes.cpu -ne $wantedWord -or $actualFanModes.gpu -ne $wantedWord) {
                        Invoke-GamingFanBehaviorVerified $wantedWord
                        $changed += ('fan=' + $desiredFan)
                    }
                } elseif ($fanCustomApply.Success) {
                    $desiredCpu = [int]$fanCustomApply.Groups[1].Value
                    $desiredGpu = [int]$fanCustomApply.Groups[2].Value
                    $actualFanModes = Get-GamingFanModes
                    $actualCpuPct = Get-GamingPackedValue 'GetGamingFanSpeed' 1
                    $actualGpuPct = Get-GamingPackedValue 'GetGamingFanSpeed' 4
                    $customMatches = ($null -ne $actualFanModes -and $actualFanModes.cpu -eq 'custom' -and
                        $actualFanModes.gpu -eq 'custom' -and $actualCpuPct -eq $desiredCpu -and $actualGpuPct -eq $desiredGpu)
                    if (-not $customMatches) {
                        Invoke-GamingFanCustomVerified $desiredCpu $desiredGpu
                        $changed += ('fan=custom:{0}:{1}' -f $desiredCpu, $desiredGpu)
                    }
                }
            }
        }
        if ($changed.Count -gt 0) {
            return @{ code = 0; message = ('gamingapply: applied saved {0} preference ({1}).' -f $context, ($changed -join ', ')) }
        }
        return @{ code = 0; message = ('gamingapply: firmware already matches the saved {0} gaming preference; nothing applied.' -f $context) }
    } catch {
        return @{ code = 1; message = ('gamingapply failed for context {0}: {1}' -f $contextWord, $_.Exception.Message) }
    }
}

function Read-Limit {
    $r = $bc.GetBatteryHealthControlStatus([byte]1, [byte]1, [byte[]]@(0, 0))
    if ([int]$r.uReturn[0] -ne 0) { return $null }
    return [int]$r.uFunctionStatus[0]
}
function Write-Limit([int]$on) {
    $r = $bc.SetBatteryHealthControl([byte]1, [byte]1, [byte]$on, [byte[]]@(0, 0, 0, 0, 0))
    return ([int]$r.uReturn -eq 0)
}
function Write-Calibration([bool]$on) {
    # Mask 2 is the calibration bit; status byte 1 starts the firmware cycle,
    # 0 stops it. Deliberately a separate call from Write-Limit so a calibration
    # write can never carry the limit bit.
    $statusByte = 0
    if ($on) { $statusByte = 1 }
    $r = $bc.SetBatteryHealthControl([byte]1, [byte]2, [byte]$statusByte, [byte[]]@(0, 0, 0, 0, 0))
    return ([int]$r.uReturn -eq 0)
}
function Read-Control {
    # One GetBatteryHealthControlStatus call covering both firmware bits. The
    # single-bit Read-Limit stays for the non-calibration paths.
    try {
        $r = $bc.GetBatteryHealthControlStatus([byte]1, [byte]1, [byte[]]@(0, 0))
        # Same short-array hazard as uFunctionStatus below: a null or short
        # uReturn indexes as $null and [int]$null is 0, which would read as
        # success. Fail closed unless the array proves a real 0 return.
        if ($null -eq $r.uReturn -or $r.uReturn.Count -lt 1 -or [int]$r.uReturn[0] -ne 0) { return $null }
        # PowerShell indexes past a short array as $null and [byte]$null becomes
        # 0, which would read a short uFunctionStatus as "calibration off" — so
        # a null or short array is unknown, fail closed.
        if ($null -eq $r.uFunctionStatus -or $r.uFunctionStatus.Count -lt 2) { return $null }
        $statusBytes = [byte[]]@($r.uFunctionStatus[0], $r.uFunctionStatus[1], $r.uFunctionStatus[2],
            $r.uFunctionStatus[3], $r.uFunctionStatus[4])
        # A malformed byte is unknown, never "off": any used status byte outside
        # 0/1 makes the whole read unusable so every caller fails closed on $null.
        $healthByte = [int]$statusBytes[0]
        $calibrationByte = [int]$statusBytes[1]
        if ($healthByte -ne 0 -and $healthByte -ne 1) { return $null }
        if ($calibrationByte -ne 0 -and $calibrationByte -ne 1) { return $null }
        return [pscustomobject]@{
            Ok = $true
            HealthOn = ([int]$statusBytes[0] -eq 1)
            CalibrationOn = ([int]$statusBytes[1] -eq 1)
            CalibrationSupported = (([int]$r.uFunctionList -band 2) -ne 0)
            FunctionList = [int]$r.uFunctionList
            FunctionStatus = $statusBytes
        }
    } catch { return $null }
}
function Invoke-FirmwareLocked([scriptblock]$Body) {
    # Serializes every BatteryControl read-modify-write. AbandonedMutexException
    # counts as acquired: a dead previous holder left the firmware state valid,
    # refusing the command here would block it forever. Timeout throws so the
    # caller's normal failure path reports it (exit 1); the bounded wait keeps
    # every command inside the scheduled task's 60-second cap.
    $mutex = New-Object System.Threading.Mutex($false, 'Global\battctl-firmware')
    $held = $false
    try {
        try { $held = $mutex.WaitOne([TimeSpan]::FromSeconds(10)) }
        catch [System.Threading.AbandonedMutexException] { $held = $true }
        if (-not $held) { throw 'timed out waiting for the firmware mutex' }
        return & $Body
    } finally {
        if ($held) { $null = $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}
function Describe([int]$s) {
    if ($s -eq 1) { return 'ON  (charge limited to 80%)' }
    if ($s -eq 0) { return 'OFF (charges to 100%)' }
    return "UNKNOWN ($s)"
}

function Get-NullableNumber($Object, [string]$Name) {
    if ($null -eq $Object) { return $null }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property -or $null -eq $property.Value) { return $null }
    try {
        $number = [long]$property.Value
        if ($number -ge 4294967295) { return $null }
        return $number
    } catch { return $null }
}

function Get-NullableBoolean($Value) {
    if ($null -eq $Value) { return $null }
    try { return [bool]$Value } catch { return $null }
}

# ---------------- GPU ---------------------------------------------------------
# The dedicated GPU is a plain PnP device: disabling it is the supported Windows
# path and Windows persists the state across reboots. No boot-time re-apply here
# on purpose: a blind disable at boot is the one scenario that can leave the user
# with no screen.

function Find-NvidiaGpu {
    # Throws when the PnpDevice module/cmdlet is unavailable so callers can
    # distinguish "no GPU" (exit 2) from "cannot enumerate" (exit 1).
    $device = Get-PnpDevice -Class Display -PresentOnly -ErrorAction Stop |
        Where-Object { $_.InstanceId -match '^PCI\\VEN_10DE&DEV_' } |
        Select-Object -First 1
    return $device
}

function Get-GpuState {
    # Seven keys, always emitted; $null means unknown. Never throws: the
    # snapshot and the UI treat an error key as "state unknown".
    $state = [ordered]@{
        present = $false
        name = $null
        enabled = $null
        instanceId = $null
        drivingDisplay = $null
        problemCode = $null
        error = $null
    }
    try {
        try {
            $device = Find-NvidiaGpu
        } catch {
            $state.error = "cannot enumerate PnP display devices: $($_.Exception.Message)"
            return $state
        }
        if ($null -eq $device) { return $state }
        $state.present = $true
        $state.name = $device.FriendlyName
        $state.instanceId = $device.InstanceId
        $status = $null
        try { $status = [string]$device.Status } catch { $status = $null }
        $problem = $null
        try { $problem = [int]$device.Problem } catch { $problem = $null }
        $state.problemCode = $problem
        if ($status -eq 'OK') {
            $state.enabled = $true
        } elseif ($problem -eq 22) {
            $state.enabled = $false
        }
        # drivingDisplay: the NVIDIA adapter owns the panel when its
        # Win32_VideoController reports an active horizontal resolution.
        $driving = $null
        try {
            $controller = Get-WmiObject -Namespace root\cimv2 -Class Win32_VideoController -ErrorAction Stop |
                Where-Object { $_.PNPDeviceID -eq $device.InstanceId } |
                Select-Object -First 1
            if ($null -ne $controller) {
                $res = Get-NullableNumber $controller 'CurrentHorizontalResolution'
                $driving = ($null -ne $res -and $res -gt 0)
            }
        } catch { $driving = $null }
        $state.drivingDisplay = $driving
    } catch {
        $state.error = $_.Exception.Message
    }
    return $state
}

function Invoke-GpuSet([bool]$enable) {
    # Named Invoke- rather than Set- on purpose: this is a non-interactive
    # scheduled-task worker, so there is no ShouldProcess/-Confirm surface to
    # offer, and the Set- verb would only add a PSScriptAnalyzer warning.
    try {
        try {
            $device = Find-NvidiaGpu
        } catch {
            return @{ ok = $false; code = 1; message = ("cannot enumerate PnP display devices: " + $_.Exception.Message) }
        }
        if ($null -eq $device) {
            return @{ ok = $false; code = 2; message = 'no NVIDIA dedicated GPU found.' }
        }
        $state = Get-GpuState
        if ($state.enabled -eq $enable) {
            $word = if ($enable) { 'already enabled' } else { 'already disabled' }
            return @{ ok = $true; code = 0; message = "Dedicated GPU: $word -> $($state.name)" }
        }
        if ($enable) {
            Enable-PnpDevice -InstanceId $device.InstanceId -Confirm:$false -ErrorAction Stop
        } else {
            Disable-PnpDevice -InstanceId $device.InstanceId -Confirm:$false -ErrorAction Stop
        }
        # Verify with a bounded loop; a disable can take a moment to settle.
        for ($i = 0; $i -lt 10; $i++) {
            Start-Sleep -Milliseconds 500
            $check = Get-GpuState
            if ($check.enabled -eq $enable) {
                $word = if ($enable) { 'enabled' } else { 'disabled' }
                return @{ ok = $true; code = 0; message = "Dedicated GPU: $word -> $($state.name)" }
            }
        }
        $state = Get-GpuState
        $now = if ($state.enabled -eq $true) { 'enabled' } elseif ($state.enabled -eq $false) { 'disabled' } else { 'unknown' }
        return @{ ok = $false; code = 1; message = "the GPU state did not reach '$(if ($enable) { 'enabled' } else { 'disabled' })' within 5 seconds (now: $now)." }
    } catch {
        return @{ ok = $false; code = 1; message = $_.Exception.Message }
    }
}

function Get-GpuSnapshotObject {
    return Get-GpuState
}

# ---------------- Gaming (AcerGamingFunction, root\WMI) ---------------------
# NitroSense bridge for the AN515-57 (verified read-only by probe-acer-wmi.ps1
# and by the NitroSense V31 decompilation; the FanControl.AcerNitro plugin for
# the same model agrees on the write encodings). Every value below is decoded
# from the packed 64-bit gmOutput word, and every gaming write is verified by
# an immediate read-back: a write whose read-back does not match is an error
# (exit 1), never a claimed success. $null means unknown everywhere; nothing
# unknown is ever coerced to false or 0.
#
#   GetGamingSysInfo(selector)      value = (word >> 8) & 0xFFFF, status = word & 0xFF
#     0x0101 CPU temp C, 0x0201 CPU fan RPM, 0x0301 system temp C,
#     0x0601 GPU fan RPM, 0x0A01 GPU temp C,
#     2      BatteryBoost: bit 40 of the RAW word is 1 -> boost on
#   GetGamingFanSpeed(1|4)          CPU/GPU fan percent, same packed word
#   GetGamingFanBehavior(9)         CPU mode = (word >> 8) & 0x3,
#                                   GPU mode = (word >> 14) & 0x3
#                                   (1 Auto, 2 Turbo/Max, 3 Custom)
#   GetGamingMiscSetting(0x0B)      operation mode byte = (word >> 8) & 0xFF
#                                   (0 Quiet, 1 Default, 4 Extreme; the enum's
#                                   2/3/5 are never exposed for this model)
#   GetGamingMiscSetting(0x207)     CoolBoost candidate: byte (word >> 8) & 0xFF,
#                                   only 0/1 decode to a bool; anything else
#                                   (the probe saw 0xFF) stays $null. No write.
#
# Writes (gmInput is uint64; the status byte of gmOutput must be 0):
#   SetGamingMiscSetting((mode << 8) | 0x0B)
#   SetGamingFanBehavior(9 | (cpuMode << 16) | (gpuMode << 22))
#   SetGamingFanSpeed((percent << 8) | fanId)   fanId CPU=1, GPU=4
# GetGamingProfile(0) is not decoded and is never written.

$script:AcerGamingInstance = $null
$script:AcerGamingInstanceLoaded = $false

function Get-AcerGamingInstance {
    # One cached instance per worker run. $null means the class/instance is
    # absent (or unreachable) on this machine: snapshot reports present=false
    # and gaming commands exit 2. Callers that must tell "absent" from "read
    # failed" use an explicit getter call, which still throws on failure.
    if ($script:AcerGamingInstanceLoaded) { return $script:AcerGamingInstance }
    $script:AcerGamingInstanceLoaded = $true
    try {
        $instance = Get-WmiObject -Namespace root\wmi -Class AcerGamingFunction -ErrorAction Stop |
            Select-Object -First 1
    } catch { $instance = $null }
    $script:AcerGamingInstance = $instance
    return $instance
}

function ConvertTo-GamingUInt64($Value) {
    if ($null -eq $Value) { return $null }
    if ($Value -is [string]) {
        $text = $Value.Trim()
        if ($text -match '^0[xX]([0-9a-fA-F]+)$') {
            try { return [Convert]::ToUInt64($Matches[1], 16) } catch { return $null }
        }
        if ($text -match '^-?\d+$') {
            try { return [uint64]$text } catch { return $null }
        }
        return $null
    }
    try { return [uint64]$Value } catch { return $null }
}

function Invoke-AcerGamingGet {
    param(
        [Parameter(Mandatory = $true)][string]$MethodName,
        [Parameter(Mandatory = $true)][uint32]$Selector
    )
    # Returns the uint64 gmOutput word. Throws when the instance is absent or
    # the call fails, so callers fail closed instead of reading a default.
    # The uint32 -> int32 fallback mirrors probe-acer-wmi.ps1: some provider
    # builds reject the unsigned selector type.
    $instance = Get-AcerGamingInstance
    if ($null -eq $instance) { throw 'AcerGamingFunction instance not found.' }
    $u32Message = $null
    try {
        $result = $instance.$MethodName([uint32]$Selector)
    } catch {
        $u32Message = $_.Exception.Message
        $result = $null
    }
    if ($null -eq $result) {
        try {
            $result = $instance.$MethodName([int32]$Selector)
        } catch {
            throw ('{0} failed (uint32: {1}; int32: {2})' -f $MethodName, $u32Message, $_.Exception.Message)
        }
    }
    if ($null -eq $result) { throw ('{0} returned no result.' -f $MethodName) }
    $word = $null
    try { $word = ConvertTo-GamingUInt64 $result.gmOutput } catch { $word = $null }
    if ($null -eq $word) {
        # Some bindings surface the word under a different out-parameter name;
        # accept any single 64-bit-looking property before giving up.
        foreach ($property in $result.PSObject.Properties) {
            if ($property.Name -like 'PS*') { continue }
            $candidate = ConvertTo-GamingUInt64 $property.Value
            if ($null -ne $candidate) { $word = $candidate; break }
        }
    }
    if ($null -eq $word) { throw ('{0} returned no numeric gmOutput.' -f $MethodName) }
    return $word
}

function Invoke-AcerGamingSet {
    param(
        [Parameter(Mandatory = $true)][string]$MethodName,
        [Parameter(Mandatory = $true)][uint64]$Payload
    )
    # Returns $true only when the provider answered with status byte 0.
    # Throws on a missing instance or a provider error so callers fail closed.
    $instance = Get-AcerGamingInstance
    if ($null -eq $instance) { throw 'AcerGamingFunction instance not found.' }
    $result = $instance.$MethodName([uint64]$Payload)
    if ($null -eq $result) { throw ('{0} returned no result.' -f $MethodName) }
    $word = $null
    try { $word = ConvertTo-GamingUInt64 $result.gmOutput } catch { $word = $null }
    if ($null -eq $word) {
        foreach ($property in $result.PSObject.Properties) {
            if ($property.Name -like 'PS*') { continue }
            $candidate = ConvertTo-GamingUInt64 $property.Value
            if ($null -ne $candidate) { $word = $candidate; break }
        }
    }
    if ($null -eq $word) { throw ('{0} returned no numeric gmOutput.' -f $MethodName) }
    $status = [int]($word -band [uint64]0xFF)
    if ($status -ne 0) {
        throw ('{0} returned status {1}.' -f $MethodName, $status)
    }
    return $true
}

function Get-GamingPackedValue {
    param([Parameter(Mandatory = $true)][string]$MethodName,
          [Parameter(Mandatory = $true)][uint32]$Selector)
    # Null on any failure (exception, missing word, nonzero status byte):
    # an unreadable value is unknown, never 0.
    try {
        $word = Invoke-AcerGamingGet -MethodName $MethodName -Selector $Selector
    } catch { return $null }
    if (([int]($word -band [uint64]0xFF)) -ne 0) { return $null }
    return [int](($word -shr 8) -band [uint64]0xFFFF)
}

function ConvertTo-GamingFanMode([int]$Mode) {
    switch ($Mode) {
        1 { return 'auto' }
        2 { return 'turbo' }
        3 { return 'custom' }
        default { return $null }
    }
}

function Get-GamingState {
    # Mirrors the snapshot "gaming" object. present=false only when the
    # AcerGamingFunction instance itself is absent/unreachable; a failed
    # individual read leaves its own field null and the rest populated.
    # Never throws: the snapshot path reports it, gaming:status reads it.
    $state = [ordered]@{
        present = $false
        powerMode = $null
        batteryBoost = $null
        cpuTempC = $null
        gpuTempC = $null
        systemTempC = $null
        cpuFanRpm = $null
        gpuFanRpm = $null
        cpuFanMode = $null
        gpuFanMode = $null
        cpuFanPercent = $null
        gpuFanPercent = $null
        coolBoost = $null
        desiredAcMode = $null
        desiredDcMode = $null
        desiredAcFan = $null
        desiredDcFan = $null
        desiredAcFanCpu = $null
        desiredAcFanGpu = $null
        desiredDcFanCpu = $null
        desiredDcFanGpu = $null
        powerContext = $null
        error = $null
    }
    try {
        $instance = Get-AcerGamingInstance
        if ($null -eq $instance) { return $state }
        $state.present = $true
        $state.cpuTempC = Get-GamingPackedValue 'GetGamingSysInfo' 0x0101
        $state.cpuFanRpm = Get-GamingPackedValue 'GetGamingSysInfo' 0x0201
        $state.systemTempC = Get-GamingPackedValue 'GetGamingSysInfo' 0x0301
        $state.gpuFanRpm = Get-GamingPackedValue 'GetGamingSysInfo' 0x0601
        $state.gpuTempC = Get-GamingPackedValue 'GetGamingSysInfo' 0x0A01
        $state.cpuFanPercent = Get-GamingPackedValue 'GetGamingFanSpeed' 1
        $state.gpuFanPercent = Get-GamingPackedValue 'GetGamingFanSpeed' 4

        # BatteryBoost: bit 40 of the raw SysInfo(2) word (NitroSense
        # CommonFunction.get_wmi_battery_boost_status). Null unless the read
        # succeeded with status byte 0 -- never a forced false.
        try {
            $boostWord = Invoke-AcerGamingGet -MethodName 'GetGamingSysInfo' -Selector 2
            if (([int]($boostWord -band [uint64]0xFF)) -eq 0) {
                $state.batteryBoost = ((($boostWord -shr 40) -band [uint64]0xFF) -eq [uint64]1)
            }
        } catch { $state.batteryBoost = $null }

        # Fan behavior bitmap 9 (CPU+GPU): CPU mode bits 8-9, GPU bits 14-15.
        try {
            $behaviorWord = Invoke-AcerGamingGet -MethodName 'GetGamingFanBehavior' -Selector 9
            if (([int]($behaviorWord -band [uint64]0xFF)) -eq 0) {
                $state.cpuFanMode = ConvertTo-GamingFanMode ([int](($behaviorWord -shr 8) -band [uint64]0x3))
                $state.gpuFanMode = ConvertTo-GamingFanMode ([int](($behaviorWord -shr 14) -band [uint64]0x3))
            }
        } catch {
            $state.cpuFanMode = $null
            $state.gpuFanMode = $null
        }

        # Operation mode byte: only 0/1/4 decode for this model.
        $modeByte = Get-GamingPackedValue 'GetGamingMiscSetting' 0x0B
        if ($null -ne $modeByte) {
            switch ($modeByte) {
                0 { $state.powerMode = 'quiet' }
                1 { $state.powerMode = 'default' }
                4 { $state.powerMode = 'extreme' }
                default { $state.powerMode = $null }
            }
        }

        # CoolBoost candidate 0x207: only a clean 0/1 byte decodes (the probe
        # read 0xFF there, which must stay unknown). Read-only in this lane.
        $coolByte = Get-GamingPackedValue 'GetGamingMiscSetting' 0x0207
        if ($null -ne $coolByte) {
            if ($coolByte -eq 0) { $state.coolBoost = $false }
            elseif ($coolByte -eq 1) { $state.coolBoost = $true }
            else { $state.coolBoost = $null }
        }
    } catch {
        $state.error = $_.Exception.Message
    }
    # Saved per-context preferences + active context (schema 6). Read from
    # the preference files and BatteryStatus only, so they populate even
    # when the gaming instance itself is absent above.
    $desiredSnapshot = Get-GamingDesiredSnapshot
    foreach ($desiredKey in $desiredSnapshot.Keys) { $state[$desiredKey] = $desiredSnapshot[$desiredKey] }
    return $state
}

function Get-GamingSnapshotObject {
    # Snapshot gaming reads hold the firmware lock like every other gaming
    # operation. A lock failure (timeout) degrades to present=$false with the
    # error set instead of throwing out of Get-SnapshotJson.
    try {
        return Invoke-FirmwareLocked { Get-GamingState }
    } catch {
        return [ordered]@{
            present = $false
            powerMode = $null
            batteryBoost = $null
            cpuTempC = $null
            gpuTempC = $null
            systemTempC = $null
            cpuFanRpm = $null
            gpuFanRpm = $null
            cpuFanMode = $null
            gpuFanMode = $null
            cpuFanPercent = $null
            gpuFanPercent = $null
            coolBoost = $null
            desiredAcMode = $null
            desiredDcMode = $null
            desiredAcFan = $null
            desiredDcFan = $null
            desiredAcFanCpu = $null
            desiredAcFanGpu = $null
            desiredDcFanCpu = $null
            desiredDcFanGpu = $null
            powerContext = $null
            error = $_.Exception.Message
        }
    }
}

function Test-GamingPowerGuard {
    # NitroSense refuses mode/fan changes unless AC is connected and the
    # battery is at 40% or more. Guard here, before any gaming write.
    # Returns $null when the write may proceed, or the refusal message.
    # An unreadable percent does not refuse on its own (only a readable
    # percent below 40 does); an unreadable powerOnline always refuses,
    # because "unknown" must never read as "on AC".
    # This guard applies only to manual writes to the ACTIVE context
    # (Invoke-GamingCommand). Saving a preference for the inactive context
    # and the automatic gamingapply path never consult it.
    $telemetry = Get-BatteryTelemetry
    if ($telemetry.powerOnline -ne $true) {
        return 'REFUSED: gaming changes need AC power connected (the charger appears unplugged or its state is unknown). Plug in the charger and retry.'
    }
    if ($null -ne $telemetry.percent -and $telemetry.percent -lt 40) {
        return ('REFUSED: gaming changes need the battery at 40% or more (currently {0}%). Charge the battery and retry.' -f $telemetry.percent)
    }
    return $null
}

function Get-GamingOperationMode {
    # Verified operation mode string ('quiet'|'default'|'extreme') or $null
    # when the read failed or the byte is outside the exposed enum.
    $modeByte = Get-GamingPackedValue 'GetGamingMiscSetting' 0x0B
    if ($null -eq $modeByte) { return $null }
    switch ($modeByte) {
        0 { return 'quiet' }
        1 { return 'default' }
        4 { return 'extreme' }
        default { return $null }
    }
}

function Get-GamingFanModes {
    # @{ cpu = ...; gpu = ... } decoded from the behavior bitmap word, or
    # $null when the read failed / the status byte is nonzero. Each side is
    # $null when its 2-bit mode is outside 1..3.
    try {
        $word = Invoke-AcerGamingGet -MethodName 'GetGamingFanBehavior' -Selector 9
    } catch { return $null }
    if (([int]($word -band [uint64]0xFF)) -ne 0) { return $null }
    return @{
        cpu = ConvertTo-GamingFanMode ([int](($word -shr 8) -band [uint64]0x3))
        gpu = ConvertTo-GamingFanMode ([int](($word -shr 14) -band [uint64]0x3))
    }
}

function Invoke-GamingCommand([string]$cmd) {
    # gaming:* never touches BatteryControl, so this dispatches before the
    # BatteryControl lookup (with gpu:*). Every write is followed by a
    # read-back verification under the firmware lock; a mismatch is exit 1
    # with the actual firmware state in the message, never a claimed
    # success.
    #
    # Two addressing forms, same behavior:
    #   context-less (gaming:mode:quiet, gaming:fan:auto, ...) targets the
    #     ACTIVE context: apply now under the AC/40% guard, then save as
    #     the active context's preference once write+verify succeeded.
    #   explicit context (gaming:mode:ac:quiet, gaming:fan:dc:custom:..)
    #     targets that context: when it is the active one, the same
    #     guarded apply + save-on-verify; otherwise save only (exit 0,
    #     nothing applied, the power guard never consulted).
    $isWrite = ($cmd -like 'gaming:mode:*' -or $cmd -like 'gaming:fan:*')

    if ($cmd -eq 'gaming:status') {
        $state = $null
        try { $state = Invoke-FirmwareLocked { Get-GamingState } }
        catch { $state = $null }
        if ($null -eq $state) {
            $failure = 'could not read gaming state (firmware lock unavailable).'
            if ($directMode) { Direct-Exit 1 ('ERROR: ' + $failure) }
            Say ('ERROR: ' + $failure); Emit $nonce 1
        }
        if (-not $state.present) {
            $missing = 'AcerGamingFunction instance not found; this firmware exposes no gaming interface.'
            if ($directMode) { Direct-Exit 2 $missing }
            Say ('ERROR: ' + $missing); Emit $nonce 2
        }
        $fanLine = 'none'
        if ($null -ne $state.desiredAcFan) {
            $fanLine = $state.desiredAcFan
        }
        if ($null -ne $state.desiredDcFan) {
            if ($fanLine -eq 'none') { $fanLine = $state.desiredDcFan } else { $fanLine = $fanLine + ', ' + $state.desiredDcFan }
        }
        $line = ('Gaming: powerMode={0}, batteryBoost={1}, cpuTempC={2}, gpuTempC={3}, ' +
            'systemTempC={4}, cpuFanRpm={5}, gpuFanRpm={6}, cpuFanMode={7}, gpuFanMode={8}, ' +
            'cpuFanPercent={9}, gpuFanPercent={10}, coolBoost={11}, powerContext={12}, ' +
            'desiredAcMode={13}, desiredDcMode={14}, desiredFans={15}.') -f `
            $state.powerMode, $state.batteryBoost, $state.cpuTempC, $state.gpuTempC,
            $state.systemTempC, $state.cpuFanRpm, $state.gpuFanRpm, $state.cpuFanMode,
            $state.gpuFanMode, $state.cpuFanPercent, $state.gpuFanPercent, $state.coolBoost,
            $state.powerContext, $state.desiredAcMode, $state.desiredDcMode, $fanLine
        if ($directMode) { Direct-Exit 0 $line }
        Say $line
        Emit $nonce 0
    }

    if ($isWrite) {
        # Parse and validate the target first: a malformed command is exit 4
        # before the instance check, the guard, any write or any save.
        $targetContext = $null
        $targetKind = $null
        $targetValue = $null
        $cpuPercent = $null
        $gpuPercent = $null
        $badRequest = $null
        if ($cmd -like 'gaming:mode:*') {
            $targetKind = 'mode'
            $modeRest = $cmd.Substring('gaming:mode:'.Length)
            if ($modeRest -match '^(ac|dc):(quiet|default|extreme)$') {
                $targetContext = $Matches[1]
                $targetValue = $Matches[2]
            } elseif ($modeRest -in @('quiet', 'default', 'extreme')) {
                $targetValue = $modeRest
            } else {
                $badRequest = "unknown gaming mode: $cmd (expected quiet, default or extreme, optionally prefixed ac: or dc:)."
            }
        } elseif ($cmd -like 'gaming:fan:*') {
            $targetKind = 'fan'
            $fanRest = $cmd.Substring('gaming:fan:'.Length)
            if ($fanRest -match '^(ac|dc):(auto|max)$') {
                $targetContext = $Matches[1]
                $targetValue = $Matches[2]
            } elseif ($fanRest -in @('auto', 'max')) {
                $targetValue = $fanRest
            } elseif ($fanRest -match '^(ac|dc):custom:(\d+):(\d+)$') {
                $targetContext = $Matches[1]
                $cpuPercent = [int]$Matches[2]
                $gpuPercent = [int]$Matches[3]
                $targetValue = ('custom:{0}:{1}' -f $cpuPercent, $gpuPercent)
            } elseif ($fanRest -match '^custom:(\d+):(\d+)$') {
                $cpuPercent = [int]$Matches[1]
                $gpuPercent = [int]$Matches[2]
                $targetValue = ('custom:{0}:{1}' -f $cpuPercent, $gpuPercent)
            } else {
                $badRequest = "bad gaming fan command: $cmd (expected auto, max or custom:<cpuPercent>:<gpuPercent>, optionally prefixed ac: or dc:)."
            }
            if ($null -eq $badRequest -and $targetKind -eq 'fan' -and $null -ne $cpuPercent -and
                ($cpuPercent -lt 20 -or $cpuPercent -gt 100 -or $gpuPercent -lt 20 -or $gpuPercent -gt 100)) {
                $badRequest = ('fan percent out of range (20..100): cpu={0}, gpu={1}.' -f $cpuPercent, $gpuPercent)
            }
        }
        if ($null -ne $badRequest) {
            if ($directMode) { Direct-Exit 4 $badRequest }
            Say ('ERROR: ' + $badRequest); Emit $nonce 4
        }

        # The context this command targets. A context-less command targets
        # the active context, which is computed only now (after validation).
        $applyNow = $false
        if ($null -ne $targetContext) {
            $activeContext = Get-GamingPowerContext
            $applyNow = ($activeContext -eq $targetContext)
        } else {
            $targetContext = Get-GamingPowerContext
            $applyNow = $true
        }

        if ($applyNow) {
            # Present check first: an absent interface is exit 2, not a
            # guard refusal or a write failure. Then the power guard.
            if ($null -eq (Get-AcerGamingInstance)) {
                $missing = 'AcerGamingFunction instance not found; this firmware exposes no gaming interface.'
                if ($directMode) { Direct-Exit 2 $missing }
                Say ('ERROR: ' + $missing); Emit $nonce 2
            }
            $refusal = Test-GamingPowerGuard
            if ($null -ne $refusal) {
                if ($directMode) { Direct-Exit 5 $refusal }
                Say $refusal
                Emit $nonce 5
            }
            try {
                Invoke-FirmwareLocked {
                    if ($targetKind -eq 'mode') {
                        Invoke-GamingOperationModeVerified $targetValue
                        $done = ('Gaming operation mode set and verified: {0} (saved as the {1} preference).' -f $targetValue, $targetContext)
                    } elseif ($targetValue -eq 'auto' -or $targetValue -eq 'max') {
                        $targetWord = 'auto'
                        if ($targetValue -eq 'max') { $targetWord = 'turbo' }
                        Invoke-GamingFanBehaviorVerified $targetWord
                        $done = ('Gaming fans set to {0} for both fans and verified (saved as the {1} fan preference).' -f $(if ($targetWord -eq 'turbo') { 'turbo (max)' } else { $targetWord }), $targetContext)
                    } else {
                        Invoke-GamingFanCustomVerified $cpuPercent $gpuPercent
                        $done = ('Gaming fans custom set and verified: cpu {0}%, gpu {1}% (saved as the {2} fan preference).' -f $cpuPercent, $gpuPercent, $targetContext)
                    }
                    # Save only after write+verify succeeded.
                    Save-GamingPreference $targetKind $targetContext $targetValue
                    if ($directMode) { Direct-Exit 0 $done }
                    Say $done
                    Emit $nonce 0
                }
            } catch {
                if ($directMode) { Direct-Exit 1 ('ERROR: ' + $_.Exception.Message) }
                Say ('ERROR: ' + $_.Exception.Message); Emit $nonce 1
            }
        }

        # Inactive explicit context: save the preference only. No write, no
        # instance check and no power guard - this is the whole point of
        # the DC/AC split.
        Save-GamingPreference $targetKind $targetContext $targetValue
        $contextWord = 'battery'
        if ($targetContext -eq 'ac') { $contextWord = 'charger (AC)' }
        if ($targetKind -eq 'mode') {
            $savedOnly = ('Gaming mode {0} saved for when on {1}; not applied now.' -f $targetValue, $contextWord)
        } elseif ($targetValue -eq 'max') {
            $savedOnly = ('Gaming fans max saved for when on {0}; not applied now.' -f $contextWord)
        } else {
            $savedOnly = ('Gaming fan {0} saved for when on {1}; not applied now.' -f $targetValue, $contextWord)
        }
        if ($directMode) { Direct-Exit 0 $savedOnly }
        Say $savedOnly
        Emit $nonce 0
    }

    # Unreachable with the current whitelist. Terminate rather than fall
    # through to the charge-limit write below.
    if ($directMode) { Direct-Exit 4 "unknown gaming command: $cmd" }
    Say "ERROR: unknown gaming command: $cmd"; Emit $nonce 4
}

function Invoke-GpuCommand([string]$cmd) {
    $gpuState = $null
    if ($cmd -eq 'gpu:status') {
        $gpuState = Get-GpuState
        if (-not $gpuState.present) {
            $missing = 'no NVIDIA dedicated GPU found.'
            if ($directMode) { Direct-Exit 2 $missing }
            Say ('ERROR: ' + $missing); Emit $nonce 2
        }
        $word = if ($gpuState.enabled -eq $true) { 'enabled' } elseif ($gpuState.enabled -eq $false) { 'disabled' } else { 'unknown' }
        $line = "Dedicated GPU: $word -> $($gpuState.name)"
        if ($directMode) { Direct-Exit 0 $line }
        Say $line
        Emit $nonce 0
    }

    if ($cmd -eq 'gpu:on') {
        $result = Invoke-GpuSet $true
        if ($result.code -eq 0) {
            if ($directMode) { Direct-Exit 0 $result.message }
            Say $result.message
            Emit $nonce 0
        }
        if ($result.code -eq 2) {
            if ($directMode) { Direct-Exit 2 $result.message }
            Say ('ERROR: ' + $result.message); Emit $nonce 2
        }
        if ($directMode) { Direct-Exit 1 ('ERROR: ' + $result.message) }
        Say ('ERROR: ' + $result.message); Emit $nonce 1
    }

    if ($cmd -eq 'gpu:off') {
        $gpuState = Get-GpuState
        if (-not $gpuState.present) {
            if ($directMode) { Direct-Exit 2 'no NVIDIA dedicated GPU found.' }
            Say 'ERROR: no NVIDIA dedicated GPU found.'; Emit $nonce 2
        }
        # G5: already off is a no-op, and must not be refused by the display
        # guards below (a disabled GPU cannot be driving a screen).
        if ($gpuState.enabled -eq $false) {
            $already = "Dedicated GPU: already disabled -> $($gpuState.name)"
            if ($directMode) { Direct-Exit 0 $already }
            Say $already; Emit $nonce 0
        }
        # G1: disabling the adapter that owns the panel blanks the screen.
        if ($gpuState.drivingDisplay -eq $true) {
            $refusal = 'REFUSED: the NVIDIA GPU is driving a display; disabling it would blank that screen.'
            if ($directMode) { Direct-Exit 5 $refusal }
            Say $refusal
            Emit $nonce 5
        }
        # G2: with no other live adapter, disabling could leave no display at all.
        $otherDriving = $false
        try {
            $controllers = Get-WmiObject -Namespace root\cimv2 -Class Win32_VideoController -ErrorAction Stop
            foreach ($controller in $controllers) {
                if ($controller.PNPDeviceID -eq $gpuState.instanceId) { continue }
                $res = Get-NullableNumber $controller 'CurrentHorizontalResolution'
                if ($null -ne $res -and $res -gt 0) { $otherDriving = $true; break }
            }
        } catch { $otherDriving = $false }
        if (-not $otherDriving) {
            $refusal = 'REFUSED: no other display adapter is driving a screen; disabling the GPU could leave you with no display.'
            if ($directMode) { Direct-Exit 5 $refusal }
            Say $refusal
            Emit $nonce 5
        }
        $result = Invoke-GpuSet $false
        if ($result.code -eq 0) {
            if ($directMode) { Direct-Exit 0 $result.message }
            Say $result.message
            Emit $nonce 0
        }
        if ($result.code -eq 2) {
            if ($directMode) { Direct-Exit 2 $result.message }
            Say ('ERROR: ' + $result.message); Emit $nonce 2
        }
        if ($directMode) { Direct-Exit 1 ('ERROR: ' + $result.message) }
        Say ('ERROR: ' + $result.message); Emit $nonce 1
    }

    # Unreachable with the current whitelist. Terminate rather than fall through
    # to the charge-limit write below.
    if ($directMode) { Direct-Exit 4 "unknown GPU command: $cmd" }
    Say "ERROR: unknown GPU command: $cmd"; Emit $nonce 4
}

function Get-SnapshotRestoreLog {
    $entries = New-Object 'System.Collections.Generic.List[object]'
    try {
        if (-not (Test-Path -LiteralPath $RestoreLogPath -PathType Leaf)) { return ,@() }
        $lines = [IO.File]::ReadAllLines($RestoreLogPath)
        $valid = $true
        for ($i = 0; $i -lt $lines.Length; $i++) {
            $match = [regex]::Match($lines[$i], '^\[(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\] (.*)$')
            if (-not $match.Success) { $valid = $false; break }
            $parsedAt = [DateTime]::MinValue
            $ok = [DateTime]::TryParseExact(
                $match.Groups[1].Value,
                'yyyy-MM-dd HH:mm:ss',
                [Globalization.CultureInfo]::InvariantCulture,
                [Globalization.DateTimeStyles]::None,
                [ref]$parsedAt
            )
            if (-not $ok) { $valid = $false; break }
            $entries.Add([pscustomobject][ordered]@{
                at = $parsedAt.ToString('yyyy-MM-ddTHH:mm:ss', [Globalization.CultureInfo]::InvariantCulture)
                message = $match.Groups[2].Value
            })
        }
        if (-not $valid) { return ,@() }
        $entryArray = $entries.ToArray()
        if ($entryArray.Count -gt 20) {
            return ,$entryArray[($entryArray.Count - 20)..($entryArray.Count - 1)]
        }
        return ,$entryArray
    } catch {
        return ,@()
    }
}

function Get-BatteryTelemetry {
    # Every key is always present; $null means unknown. Shared by the snapshot
    # and the history sampler so the two readings can never drift apart.
    $battery = [ordered]@{
        present = $false
        percent = $null
        state = $null
        powerOnline = $null
        designCapacityMWh = $null
        fullChargeCapacityMWh = $null
        wearPercent = $null
        cycleCount = $null
        voltageMv = $null
        rateMw = $null
        remainingCapacityMWh = $null
        estimatedMinutes = $null
    }

    $staticData = $null
    try { $staticData = Get-WmiObject -Namespace root\WMI -Class BatteryStaticData -ErrorAction Stop | Select-Object -First 1 } catch { $staticData = $null }

    $cycleCountData = $null
    try { $cycleCountData = Get-WmiObject -Namespace root\WMI -Class BatteryCycleCount -ErrorAction Stop | Select-Object -First 1 } catch { $cycleCountData = $null }

    $fullCapacityData = $null
    try { $fullCapacityData = Get-WmiObject -Namespace root\WMI -Class BatteryFullChargedCapacity -ErrorAction Stop | Select-Object -First 1 } catch { $fullCapacityData = $null }

    $batteryStatusData = $null
    try { $batteryStatusData = Get-WmiObject -Namespace root\WMI -Class BatteryStatus -ErrorAction Stop | Select-Object -First 1 } catch { $batteryStatusData = $null }

    $win32Battery = $null
    try { $win32Battery = Get-WmiObject -Namespace root\cimv2 -Class Win32_Battery -ErrorAction Stop | Select-Object -First 1 } catch { $win32Battery = $null }

    $designCapacity = Get-NullableNumber $staticData 'DesignedCapacity'
    $cycleCount = Get-NullableNumber $cycleCountData 'CycleCount'
    $fullChargeCapacity = Get-NullableNumber $fullCapacityData 'FullChargedCapacity'
    $remainingCapacity = Get-NullableNumber $batteryStatusData 'RemainingCapacity'
    $voltage = Get-NullableNumber $batteryStatusData 'Voltage'
    $rate = Get-NullableNumber $batteryStatusData 'Rate'
    $estimatedPercent = Get-NullableNumber $win32Battery 'EstimatedChargeRemaining'
    $win32State = Get-NullableNumber $win32Battery 'BatteryStatus'
    $charging = $null
    $discharging = $null
    $powerOnline = $null
    if ($null -ne $batteryStatusData) {
        $charging = Get-NullableBoolean $batteryStatusData.Charging
        $discharging = Get-NullableBoolean $batteryStatusData.Discharging
        $powerOnline = Get-NullableBoolean $batteryStatusData.PowerOnline
    }

    $state = 'Unknown'
    if ($null -ne $batteryStatusData) {
        if ($null -ne $charging -and $charging) {
            $state = 'Charging'
        } elseif ($null -ne $discharging -and $discharging) {
            $state = 'Discharging'
        } elseif ($null -ne $charging -and $null -ne $discharging) {
            $state = 'NotCharging'
        }
    } elseif ($null -ne $win32State) {
        switch ([int]$win32State) {
            1 { $state = 'Discharging' }
            { $_ -in 6, 7, 8, 9 } { $state = 'Charging' }
            { $_ -in 2, 3, 11 } { $state = 'NotCharging' }
            default { $state = 'Unknown' }
        }
    }

    $percent = $null
    # Match the OS taskbar/Settings reading when available; capacity math is only a fallback.
    if ($null -ne $estimatedPercent -and $estimatedPercent -ge 0 -and $estimatedPercent -le 100) {
        $percent = [int]$estimatedPercent
    } elseif ($null -ne $remainingCapacity -and $null -ne $fullChargeCapacity -and $fullChargeCapacity -ne 0) {
        $percent = [int][Math]::Round(
            (([double]$remainingCapacity / [double]$fullChargeCapacity) * 100),
            [MidpointRounding]::AwayFromZero
        )
    }

    $wearPercent = $null
    if ($null -ne $designCapacity -and $designCapacity -ne 0 -and
        $null -ne $fullChargeCapacity -and $fullChargeCapacity -ne 0) {
        if ($fullChargeCapacity -gt $designCapacity) {
            $wearPercent = 0
        } else {
            $wearPercent = [Math]::Round((1 - ([double]$fullChargeCapacity / [double]$designCapacity)) * 100, 1)
        }
    }

    $estimatedMinutes = $null
    if ($state -eq 'Discharging' -and $null -ne $rate -and $rate -lt 0 -and $null -ne $remainingCapacity) {
        $estimatedMinutes = [long][Math]::Round(([Math]::Abs([double]$remainingCapacity) / [Math]::Abs([double]$rate)) * 60)
    }

    $battery.present = ($null -ne $staticData -or $null -ne $fullCapacityData -or
        $null -ne $batteryStatusData -or $null -ne $win32Battery)
    $battery.percent = $percent
    $battery.state = $state
    $battery.powerOnline = $powerOnline
    $battery.designCapacityMWh = $designCapacity
    $battery.fullChargeCapacityMWh = $fullChargeCapacity
    $battery.wearPercent = $wearPercent
    $battery.cycleCount = $cycleCount
    $battery.voltageMv = $voltage
    $battery.rateMw = $rate
    $battery.remainingCapacityMWh = $remainingCapacity
    $battery.estimatedMinutes = $estimatedMinutes
    return $battery
}

function Get-MaskedSerial {
    param([string]$SerialNumber)
    if ([string]::IsNullOrWhiteSpace($SerialNumber)) { return $null }
    $s = $SerialNumber.Trim()
    if ($s.Length -le 4) { return '****' }
    $last4 = $s.Substring($s.Length - 4)
    return '****' + $last4
}

function Get-DiskHealthState {
    param(
        [Nullable[bool]]$PredictFailure,
        [string]$Reason
    )
    if ($PredictFailure -eq $true) {
        if (-not [string]::IsNullOrWhiteSpace($Reason) -and $Reason -match '(?i)temp|heat|thermal') {
            return 'warning'
        }
        return 'bad'
    }
    if ($PredictFailure -eq $false) { return 'good' }
    if (-not [string]::IsNullOrWhiteSpace($Reason)) { return 'warning' }
    return 'unknown'
}

function Get-DisksSnapshot {
    # Never throws: every WMI/storage call is guarded, returns @()
    # on failure so the worker + snapshot JSON stay well-formed.
    # Schema 7: added healthPercent, totalBytes, freeBytes, usagePercent
    # (compatible extension inside disks[] — no schema bump needed).
    $empty = @()
    try {
        $drivesRaw = $null
        try { $drivesRaw = Get-WmiObject -Class Win32_DiskDrive -ErrorAction Stop } catch { $drivesRaw = $null }
        $drives = @()
        if ($null -ne $drivesRaw) {
            if ($drivesRaw -is [Array]) { $drives = $drivesRaw } else { $drives = @($drivesRaw) }
        }

        $predList = @()
        try { $predList = @(Get-WmiObject -Namespace root\wmi -Class MSStorageDriver_FailurePredictStatus -ErrorAction Stop) } catch { $predList = @() }
        $dataList = @()
        try { $dataList = @(Get-WmiObject -Namespace root\wmi -Class MSStorageDriver_FailurePredictData -ErrorAction Stop) } catch { $dataList = @() }

        $relCounters = @()
        try {
            $phys = @()
            try { $phys = @(Get-PhysicalDisk -ErrorAction Stop) } catch { $phys = @() }
            foreach ($pd in $phys) {
                try {
                    $rc = Get-StorageReliabilityCounter -PhysicalDisk $pd -ErrorAction Stop
                    if ($null -ne $rc) { $relCounters += $rc }
                } catch { $null = $_ }
            }
        } catch { $null = $_; $relCounters = @() }

        $result = @()
        for ($idx = 0; $idx -lt $drives.Count; $idx++) {
            try {
                $dd = $drives[$idx]
                $model = $null; try { $model = $dd.Model } catch { $null = $_; $model = $null }
                $firmware = $null; try { $firmware = $dd.FirmwareRevision } catch { $null = $_; $firmware = $null }
                $iface = $null; try { $iface = $dd.InterfaceType } catch { $null = $_; $iface = $null }
                $media = $null; try { $media = $dd.MediaType } catch { $null = $_; $media = $null }
                $serialRaw = $null; try { $serialRaw = $dd.SerialNumber } catch { $null = $_; $serialRaw = $null }
                $size = $null; try { $size = $dd.Size } catch { $null = $_; $size = $null }
                $deviceId = $null; try { $deviceId = $dd.DeviceID } catch { $null = $_; $deviceId = $null }
                $pnpId = $null; try { $pnpId = $dd.PNPDeviceID } catch { $null = $_; $pnpId = $null }

                $masked = $null
                try { $masked = Get-MaskedSerial -SerialNumber $serialRaw } catch { $null = $_; $masked = $null }

                $predictStatus = $null
                $reasonCode = $null
                if ($predList.Count -gt 0) {
                    $candidate = $null
                    if ($idx -lt $predList.Count) { $candidate = $predList[$idx] }
                    if ($null -eq $candidate -and $predList.Count -eq $drives.Count) { $candidate = $predList[$idx] }
                    if ($null -eq $candidate) {
                        foreach ($pp in $predList) {
                            try { if ($pp.InstanceName -like "*$($dd.Index)*") { $candidate = $pp; break } } catch { $null = $_ }
                        }
                    }
                    if ($null -eq $candidate -and $predList.Count -gt 0) { $candidate = $predList[0] }
                    if ($null -ne $candidate) {
                        try { $predictStatus = [bool]$candidate.PredictFailure } catch { $null = $_; $predictStatus = $null }
                        try { $reasonCode = [string]$candidate.Reason } catch { $null = $_; $reasonCode = $null }
                    }
                }

                $tempC = $null
                $poh = $null
                try {
                    $dataCandidate = $null
                    if ($dataList.Count -gt 0) {
                        if ($idx -lt $dataList.Count) { $dataCandidate = $dataList[$idx] }
                        if ($null -eq $dataCandidate) { $dataCandidate = $dataList[0] }
                    }
                    if ($null -ne $dataCandidate -and $null -ne $dataCandidate.VendorSpecific) {
                        $vs = $dataCandidate.VendorSpecific
                        for ($off = 2; $off + 12 -le $vs.Length; $off += 12) {
                            try {
                                $attrId = [int]$vs[$off]
                                if ($attrId -eq 0) { continue }
                                if ($attrId -eq 194) {
                                    try { $tempC = [int]$vs[$off + 5] } catch { $null = $_ }
                                }
                                if ($attrId -eq 9) {
                                    try {
                                        $h = ([int]$vs[$off + 5]) -bor ([int]$vs[$off + 6] -shl 8) -bor ([int]$vs[$off + 7] -shl 16)
                                        $poh = $h
                                    } catch { $null = $_ }
                                }
                            } catch { $null = $_ }
                        }
                    }
                } catch { $null = $_ }

                try {
                    if ($null -ne $relCounters -and $relCounters.Count -gt 0) {
                        $rcMatch = $null
                        if ($idx -lt $relCounters.Count) { $rcMatch = $relCounters[$idx] }
                        if ($null -eq $rcMatch) { $rcMatch = $relCounters[0] }
                        if ($null -ne $rcMatch) {
                            if ($null -eq $tempC) {
                                try { if ($null -ne $rcMatch.Temperature) { $tempC = [int]$rcMatch.Temperature } } catch { $null = $_ }
                            }
                            if ($null -eq $poh) {
                                try { if ($null -ne $rcMatch.PowerOnHours) { $poh = [int]$rcMatch.PowerOnHours } } catch { $null = $_ }
                            }
                        }
                    }
                } catch { $null = $_ }

                $health = 'unknown'
                try { $health = Get-DiskHealthState -PredictFailure $predictStatus -Reason $reasonCode } catch { $null = $_; $health = 'unknown' }

                $healthPercent = $null
                try {
                    switch ($health) {
                        'good' { $healthPercent = 100; break }
                        'warning' { $healthPercent = 70; break }
                        'bad' { $healthPercent = 20; break }
                        default { $healthPercent = $null; break }
                    }
                } catch { $null = $_; $healthPercent = $null }

                $physIndex = $null
                try { $physIndex = $dd.Index } catch { $null = $_; $physIndex = $null }
                if ($null -eq $physIndex) { $physIndex = $idx }

                $totalBytes = $null
                $freeBytes = $null
                $usagePercent = $null
                try {
                    $partitions = @()
                    try {
                        $q = "DiskIndex=$physIndex"
                        $partitions = @(Get-WmiObject -Class Win32_DiskPartition -Filter $q -ErrorAction Stop)
                    } catch { $null = $_; $partitions = @() }

                    $sumSize = [int64]0
                    $sumFree = [int64]0
                    $foundAny = $false
                    foreach ($part in $partitions) {
                        try {
                            $assoc = @()
                            try {
                                $partId = $null; try { $partId = $part.DeviceID } catch { $null = $_ }
                                if ($null -ne $partId) {
                                    $assocQ = "Associators of {Win32_DiskPartition.DeviceID=`"$partId`"} Where AssocClass=Win32_LogicalDiskToPartition"
                                    $assoc = @(Get-WmiObject -Query $assocQ -ErrorAction Stop)
                                }
                            } catch { $null = $_; $assoc = @() }
                            foreach ($ld in $assoc) {
                                try {
                                    $ldSize = $null; try { $ldSize = $ld.Size } catch { $null = $_ }
                                    $ldFree = $null; try { $ldFree = $ld.FreeSpace } catch { $null = $_ }
                                    if ($null -ne $ldSize) {
                                        try {
                                            $s = [int64]$ldSize
                                            $sumSize += $s
                                            $foundAny = $true
                                            if ($null -ne $ldFree) {
                                                try { $sumFree += [int64]$ldFree } catch { $null = $_ }
                                            }
                                        } catch { $null = $_ }
                                    }
                                } catch { $null = $_ }
                            }
                        } catch { $null = $_ }
                    }
                    if ($foundAny -and $sumSize -gt 0) {
                        $totalBytes = $sumSize
                        $freeBytes = $sumFree
                        try {
                            $used = $sumSize - $sumFree
                            if ($used -lt 0) { $used = 0 }
                            $usagePercent = [int][Math]::Round(($used / $sumSize) * 100)
                            if ($usagePercent -lt 0) { $usagePercent = 0 }
                            if ($usagePercent -gt 100) { $usagePercent = 100 }
                        } catch { $null = $_; $usagePercent = $null }
                    }
                } catch { $null = $_; $totalBytes = $null; $freeBytes = $null; $usagePercent = $null }

                $entry = [ordered]@{
                    index = $idx
                    model = $model
                    firmware = $firmware
                    serial = $null
                    serialMasked = $masked
                    sizeBytes = $size
                    sizeGb = $null
                    status = $health
                    health = $health
                    healthPercent = $healthPercent
                    totalBytes = $totalBytes
                    freeBytes = $freeBytes
                    usagePercent = $usagePercent
                    temperatureC = $tempC
                    powerOnHours = $poh
                    interfaceType = $iface
                    mediaType = $media
                    healthReason = $reasonCode
                    reason = $reasonCode
                }
                $result += $entry
            } catch {
                $null = $_
                continue
            }
        }
        return $result
    } catch {
        $null = $_
        return $empty
    }
}

function Get-DisksStatusLine {
    param([array]$Disks)
    if ($null -eq $Disks -or $Disks.Count -eq 0) { return 'Disks: no disks detected.' }
    $parts = @()
    foreach ($d in $Disks) {
        try {
            $m = $d.model
            if ([string]::IsNullOrWhiteSpace($m)) { $m = 'Disk' + $d.index }
            $h = $d.health
            if ([string]::IsNullOrWhiteSpace($h)) { $h = 'unknown' }
            $hUp = $h.ToUpper()
            $t = ''
            if ($null -ne $d.temperatureC) { $t = (' {0}C' -f $d.temperatureC) }
            $u = ''
            try { if ($null -ne $d.usagePercent) { $u = (' {0}% used' -f $d.usagePercent) } } catch { $null = $_ }
            $s = ''
            if ($null -ne $d.serialMasked) { $s = (' {0}' -f $d.serialMasked) }
            $parts += ('{0} {1}{2}{3}{4}' -f $m, $hUp, $t, $u, $s)
        } catch { $null = $_ }
    }
    if ($parts.Count -eq 0) { return 'Disks: no disks detected.' }
    return ('Disks: {0} | {1}' -f $Disks.Count, ($parts -join '; '))
}


function Get-SnapshotJson([Nullable[bool]]$supported) {
    $desiredValue = $null
    try {
        $desiredText = [IO.File]::ReadAllText($DesiredPath)
        if ($desiredText.Trim() -match '^[01]$') { $desiredValue = ([int]$desiredText.Trim() -eq 1) }
    } catch { $desiredValue = $null }

    $restoreEntries = Get-SnapshotRestoreLog
    $installedAt = $null
    try {
        if (Test-Path -LiteralPath $DataDir -PathType Container) {
            $installedAt = (Get-Item -LiteralPath $DataDir).CreationTime.ToString(
                'yyyy-MM-ddTHH:mm:ss', [Globalization.CultureInfo]::InvariantCulture
            )
        }
    } catch { $installedAt = $null }

    $limitOn = $null
    # Unknown until a control read proves otherwise: a transient read failure
    # or mutex timeout must stay supported/on null, never "unsupported".
    $calibration = [ordered]@{
        supported = $null
        on = $null
        startedAt = $null
    }
    # $supported is three-state: $true = provider present, $false = provider
    # missing (the only state allowed to claim "calibration unsupported"),
    # $null = the snapshot itself failed for an unknown reason — no control
    # read, everything about support stays null. Never coerce to [bool]: a
    # null would silently become $false.
    if ($null -ne $supported) {
        if ($supported) {
            # One control read under the firmware lock so a mailbox command or a
            # direct restore run cannot interleave with it. A failed read leaves
            # limitOn null and calibration unknown (both null).
            $control = $null
            try { $control = Invoke-FirmwareLocked { Read-Control } } catch { $control = $null }
            if ($null -ne $control) {
                $limitOn = $control.HealthOn
                $calibration.supported = $control.CalibrationSupported
                $calibration.on = $control.CalibrationOn
            }
        } else {
            # Degraded provider path: the only payload allowed to claim
            # "calibration unsupported" is the no-provider one.
            $calibration.supported = $false
        }
    }

    $supportedValue = $null
    if ($null -ne $supported) { $supportedValue = [bool]$supported }

    $battery = Get-BatteryTelemetry
    $snapshot = [ordered]@{
        schema = 7
        limitOn = $limitOn
        desired = $desiredValue
        supported = $supportedValue
        calibration = $calibration
        battery = $battery
        gpu = (Get-GpuSnapshotObject)
        gaming = (Get-GamingSnapshotObject)
        disks = (Get-DisksSnapshot)
        restoreLog = $restoreEntries
        installedAt = $installedAt
    }
    $json = ConvertTo-Json -InputObject $snapshot -Depth 8 -Compress
    if ($json.Contains("`r") -or $json.Contains("`n")) { $json = $json -replace '[\r\n]', '' }
    if ($json.Contains("`r") -or $json.Contains("`n")) { throw 'Snapshot JSON contains a newline.' }
    return $json
}

function Write-SnapshotResult([string]$json, [int]$code) {
    if ($directMode) {
        Write-Output $json
        exit $code
    }
    Say $json
    Emit $nonce $code
}

function Add-HistorySample {
    # One JSONL line per sample in a per-LOCAL-day file. Throws on failure so
    # the caller can turn it into exit 1; a missing battery writes nothing.
    $battery = Get-BatteryTelemetry
    if (-not $battery.present -or $null -eq $battery.percent) { return }

    # limitSet is the desired state from desired.txt, not the firmware
    # read-back, so the 80% guide still draws when the provider is unreadable.
    $limitSet = $null
    try {
        $desiredText = [IO.File]::ReadAllText($DesiredPath)
        if ($desiredText.Trim() -match '^[01]$') { $limitSet = ([int]$desiredText.Trim() -eq 1) }
    } catch { $limitSet = $null }

    # Invariant culture everywhere: the reader parses with InvariantCulture too.
    $stamp = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ', [Globalization.CultureInfo]::InvariantCulture)
    $record = [ordered]@{
        v = 1
        t = $stamp
        pct = $battery.percent
        state = $battery.state
        ac = $battery.powerOnline
        rateMw = $battery.rateMw
        remMWh = $battery.remainingCapacityMWh
        fullMWh = $battery.fullChargeCapacityMWh
        designMWh = $battery.designCapacityMWh
        cycleCount = $battery.cycleCount
        limitSet = $limitSet
    }
    $json = ConvertTo-Json -InputObject $record -Depth 4 -Compress
    if ($json.Contains("`r") -or $json.Contains("`n")) { $json = $json -replace '[\r\n]', '' }
    if ($json.Contains("`r") -or $json.Contains("`n")) { throw 'History JSON contains a newline.' }

    $dayStamp = (Get-Date).ToString('yyyyMMdd', [Globalization.CultureInfo]::InvariantCulture)
    $historyFile = Join-Path $HistoryDir ("battery-$dayStamp.jsonl")
    New-Item -ItemType Directory -Force -Path $HistoryDir | Out-Null

    # One writer (SYSTEM) but the app reads concurrently, so appends are
    # serialized process-wide; 5 s is generous for a one-line append.
    $mutex = New-Object System.Threading.Mutex($false, 'Global\battctl-history')
    $held = $false
    try {
        try { $held = $mutex.WaitOne([TimeSpan]::FromSeconds(5)) } catch [System.Threading.AbandonedMutexException] { $held = $true }
        if (-not $held) { throw 'timed out waiting for the history mutex' }
        $utf8 = New-Object System.Text.UTF8Encoding($false)
        $attempt = 0
        while ($true) {
            try {
                [IO.File]::AppendAllText($historyFile, $json + "`r`n", $utf8)
                break
            } catch {
                $attempt++
                if ($attempt -gt 1) { throw }
                # A sharing violation means a reader still holds the file; one
                # short retry covers it without blocking the task.
                Start-Sleep -Milliseconds 250
            }
        }
    } finally {
        if ($null -ne $mutex) {
            if ($held) { $null = $mutex.ReleaseMutex() }
            $mutex.Dispose()
        }
    }

    # Retention runs on every sample and touches only battery-*.jsonl day files.
    $cutoff = (Get-Date).Date.AddDays(-$HistoryRetentionDays)
    try {
        Get-ChildItem -LiteralPath $HistoryDir -Filter 'battery-*.jsonl' -File -ErrorAction Stop | ForEach-Object {
            $nameMatch = [regex]::Match($_.Name, '^battery-(\d{8})\.jsonl$')
            if ($nameMatch.Success) {
                $fileDate = [DateTime]::MinValue
                $parsed = [DateTime]::TryParseExact(
                    $nameMatch.Groups[1].Value,
                    'yyyyMMdd',
                    [Globalization.CultureInfo]::InvariantCulture,
                    [Globalization.DateTimeStyles]::None,
                    [ref]$fileDate
                )
                if ($parsed -and $fileDate -lt $cutoff) {
                    Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue
                }
            }
        }
    } catch {
        # Retention must never fail the sample; swallow like Log-Direct does.
        Write-Debug ('history retention failed: ' + $_.Exception.Message)
    }
}

# ---------------- services & startup management -------------------------------
# task:*/service:* mailbox commands for the app's Services & Startup page.
# The worker owns the policy: the UI's CanToggle flag is not a security
# boundary. Dispatch happens before the BatteryControl lookup and every path
# terminates via Emit, so a management command can never fall through to
# charge-limit code.

$ManagementServiceDenyList = @(
    'WinDefend', 'MsMpSvc', 'MDCoreSvc', 'WdNisSvc', 'Sense',
    'SecurityHealthService', 'wscsvc', 'mpssvc', 'MpsSvc', 'BFE',
    'RpcSs', 'RpcEptMapper', 'RpcLocator', 'DcomLaunch', 'PlugPlay',
    'Power', 'EventLog', 'SamSs', 'Schedule', 'ProfSvc',
    'Winmgmt', 'Appinfo', 'LanmanWorkstation', 'LanmanServer', 'Dhcp',
    'Dnscache', 'NlaSvc', 'NSI', 'WaaSMedicSvc', 'TrustedInstaller',
    'wuauserv', 'WSLService', 'BattCtlRecovery'
)

function Encode-Base64UrlUtf8([string]$value) {
    # Unpadded Base64URL of the UTF-8 name; the app encodes the same way.
    $bytes = [Text.Encoding]::UTF8.GetBytes($value)
    return [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function Decode-Base64UrlUtf8([string]$value) {
    # Strict unpadded Base64URL: alphabet check first, then the standard
    # decoder. Returns $null on any deviation. The result is only ever used as
    # a name; no command is ever built from it.
    if ([string]::IsNullOrEmpty($value) -or $value -notmatch '^[A-Za-z0-9_-]+$') { return $null }
    $padded = $value.Replace('-', '+').Replace('_', '/')
    switch ($padded.Length % 4) {
        2 { $padded += '==' }
        3 { $padded += '=' }
        0 { }
        default { return $null }
    }
    try { return [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($padded)) } catch { return $null }
}

function Test-ManagementServiceDenied([string]$name) {
    # Windows service names are case-insensitive, so the deny-list is too.
    foreach ($entry in $script:ManagementServiceDenyList) {
        if ($name -ieq $entry) { return $true }
    }
    return $false
}

function Get-ManagementTaskDefinition {
    # Fixed allow-list: the only tasks a management command may mutate.
    # BattCtlRecovery is deliberately absent - it is enable-only through the
    # recovery mode and never a user-facing toggle target.
    return @(
        @{ Name = 'BattCtl';        Description = 'Runs the privileged battery worker when the app sends a request.' }
        @{ Name = 'BattCtlHistory'; Description = 'Records one battery history sample every five minutes.' }
        @{ Name = 'BattCtlResume';  Description = 'Re-applies the saved limit at startup and after resume.' }
    )
}

function Get-ManagementTaskState([string]$name) {
    # One fixed task via the ScheduledTasks cmdlets: exists/enabled/scheduler
    # state/last result. Returns $null when the task is missing.
    $task = Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue
    if ($null -eq $task) { return $null }
    $state = switch ([int]$task.State) {
        1 { 'Disabled' }
        2 { 'Queued' }
        3 { 'Ready' }
        4 { 'Running' }
        default { 'Unknown' }
    }
    $lastResult = $null
    try {
        $info = Get-ScheduledTaskInfo -TaskName $name -ErrorAction Stop
        if ($null -ne $info.LastTaskResult) { $lastResult = [int]$info.LastTaskResult }
    } catch { $lastResult = $null }
    $enabled = $false
    if ($null -ne $task.Settings -and $null -ne $task.Settings.Enabled) { $enabled = [bool]$task.Settings.Enabled }
    return [pscustomobject]@{
        Exists = $true
        Enabled = $enabled
        State = $state
        LastTaskResult = $lastResult
    }
}

function Set-ManagementTaskEnabled([string]$name, [bool]$enabled) {
    # Allow-list re-checked here so the mutation cannot be reached past a
    # dispatch bug. Changes only Enabled, verifies, and rolls the original
    # state back when the write or the verify fails. Returns a refusal, an
    # outcome with a payload line, or a phase-tagged failure; the caller
    # translates that into the mailbox.
    $definition = $null
    foreach ($candidate in Get-ManagementTaskDefinition) {
        if ($candidate.Name -ieq $name) { $definition = $candidate; break }
    }
    if ($null -eq $definition) {
        return @{ refused = $true; reason = 'unknown'; message = ("Task '{0}' is not a BattCtl management target." -f $name) }
    }

    # Disabling BattCtl without a working recovery path would leave the app
    # with no privileged path until a manual schtasks call. Refuse before any
    # write when BattCtlRecovery is missing or disabled.
    if (-not $enabled -and $definition.Name -ieq 'BattCtl') {
        $recovery = Get-ManagementTaskState 'BattCtlRecovery'
        if ($null -eq $recovery -or -not $recovery.Enabled) {
            return @{ refused = $true; reason = 'recovery-missing'; message = 'BattCtlRecovery is missing or disabled; BattCtl cannot be disabled safely.' }
        }
    }

    $current = Get-ManagementTaskState $definition.Name
    if ($null -eq $current) {
        return @{ refused = $true; reason = 'unknown'; message = ("Task '{0}' does not exist." -f $definition.Name) }
    }

    if ($current.Enabled -eq $enabled) {
        # Idempotent: already in the requested state, no write.
        $payload = 'TASK|{0}|{1}|{2}' -f $definition.Name, $(if ($enabled) { 1 } else { 0 }), $current.State
        return @{ ok = $true; code = 0; payload = $payload }
    }

    $before = $current.Enabled
    try {
        if ($enabled) { Enable-ScheduledTask -TaskName $definition.Name -ErrorAction Stop | Out-Null }
        else { Disable-ScheduledTask -TaskName $definition.Name -ErrorAction Stop | Out-Null }
    } catch {
        return @{ ok = $false; code = 1; phase = 'write'; message = ("could not change task '{0}': {1}" -f $definition.Name, $_.Exception.Message) }
    }

    # Verify with a short settle sleep, the same pattern the firmware writes use.
    Start-Sleep -Milliseconds 300
    $verified = $null
    try { $verified = Get-ManagementTaskState $definition.Name } catch { $verified = $null }
    if ($null -eq $verified -or $verified.Enabled -ne $enabled) {
        # Restore the pre-write value through the same privileged path; for a
        # failed BattCtl disable that is an enable, which keeps the app's
        # privileged path alive before this run exits.
        $rollbackError = $null
        try {
            if ($before) { Enable-ScheduledTask -TaskName $definition.Name -ErrorAction Stop | Out-Null }
            else { Disable-ScheduledTask -TaskName $definition.Name -ErrorAction Stop | Out-Null }
        } catch {
            $rollbackError = $_.Exception.Message
        }
        if ($null -ne $rollbackError) {
            return @{ ok = $false; code = 1; phase = 'rollback'; message = ("task '{0}' did not reach the requested state and the original state could not be restored: {1}" -f $definition.Name, $rollbackError) }
        }
        return @{ ok = $false; code = 1; phase = 'verify'; message = ("task '{0}' did not reach the requested state; the original state was restored." -f $definition.Name) }
    }

    $payload = 'TASK|{0}|{1}|{2}' -f $definition.Name, $(if ($enabled) { 1 } else { 0 }), $verified.State
    return @{ ok = $true; code = 0; payload = $payload }
}

function Get-ImageExecutablePath([string]$imagePath) {
    # First executable path from a service ImagePath, quoted or unquoted.
    # Read-only: the path feeds the version-metadata read, never a command.
    $expanded = [Environment]::ExpandEnvironmentVariables($imagePath.Trim())
    if ($expanded.StartsWith('"')) {
        $end = $expanded.IndexOf('"', 1)
        if ($end -gt 1) { return $expanded.Substring(1, $end - 1).Trim() }
        return $expanded.Trim('"').Trim()
    }
    $tokens = @($expanded -split ' ' | Where-Object { $_ -ne '' })
    $candidate = ''
    foreach ($token in $tokens) {
        $next = if ($candidate -eq '') { $token } else { "$candidate $token" }
        if (Test-Path -LiteralPath $next -PathType Leaf) { $candidate = $next; break }
    }
    if ($candidate -eq '' -and $tokens.Count -gt 0) { $candidate = $tokens[0] }
    return $candidate.Trim()
}

function Get-ManagementServiceMetadata([string]$name) {
    # Decoded service name in, policy decision out: a refusal hashtable, or the
    # original StartType, delayed flag, and running state the mutation needs
    # for verify and rollback. Deny-list, protection, driver, per-user,
    # Microsoft, and unknown-publisher services are all refused here.
    $cim = $null
    try {
        $cim = Get-CimInstance -ClassName Win32_Service -Filter ("Name = '{0}'" -f ($name -replace "'", "''")) -ErrorAction Stop
    } catch { $cim = $null }
    if ($null -eq $cim) {
        return @{ refused = $true; reason = 'unknown'; message = ("Service '{0}' was not found." -f $name) }
    }

    $regStart = -1
    $regType = 0
    $launchProtected = 0
    try {
        $key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Services\' + $name, $false)
        if ($null -eq $key) {
            return @{ refused = $true; reason = 'unknown'; message = ("Service '{0}' was not found." -f $name) }
        }
        try {
            $regStart = [int]$key.GetValue('Start', -1)
            $regType = [int]$key.GetValue('Type', 0)
            $launchProtected = [int]$key.GetValue('LaunchProtected', 0)
        } finally {
            $key.Close()
        }
    } catch {
        return @{ refused = $true; reason = 'unknown'; message = ("Service '{0}' could not be read: {1}" -f $name, $_.Exception.Message) }
    }

    if ((($regType -band 0x0F) -ne 0) -or (($regType -band 0x30) -eq 0)) {
        return @{ refused = $true; reason = 'unsupported'; message = ("Service '{0}' is a driver or another non-Win32 service type." -f $name) }
    }
    if ($name -match '_L[0-9A-Fa-f]+$') {
        return @{ refused = $true; reason = 'unsupported'; message = ("Service '{0}' is a per-user service instance." -f $name) }
    }
    if ($launchProtected -ne 0) {
        return @{ refused = $true; reason = 'protected'; message = ("Service '{0}' is a launch-protected service." -f $name) }
    }
    if (Test-ManagementServiceDenied $name) {
        return @{ refused = $true; reason = 'denied'; message = ("Service '{0}' is on the protected deny-list." -f $name) }
    }
    if ($regStart -ne 2 -and $regStart -ne 3) {
        return @{ refused = $true; reason = 'unsupported'; message = ("Service '{0}' has a start type other than Automatic or Manual." -f $name) }
    }

    # Publisher from the executable's version metadata. The path is read,
    # never executed. Microsoft is the publisher or a Windows service host
    # under %SystemRoot%; an unknown publisher is refused.
    $exePath = Get-ImageExecutablePath ([string]$cim.PathName)
    $publisher = ''
    if ($exePath -ne '' -and (Test-Path -LiteralPath $exePath -PathType Leaf)) {
        try {
            $versionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($exePath)
            if ($null -ne $versionInfo.CompanyName) { $publisher = $versionInfo.CompanyName.Trim() }
        } catch { $publisher = '' }
    }
    $isMicrosoft = ($publisher -ne '' -and $publisher.StartsWith('Microsoft', [StringComparison]::OrdinalIgnoreCase)) -or
        ($exePath -ne '' -and $exePath.StartsWith($env:SystemRoot, [StringComparison]::OrdinalIgnoreCase))
    if ($isMicrosoft) {
        return @{ refused = $true; reason = 'denied'; message = ("Service '{0}' is a Microsoft service." -f $name) }
    }
    if ($publisher -eq '') {
        return @{ refused = $true; reason = 'unknown'; message = ("The publisher of service '{0}' could not be identified." -f $name) }
    }

    $delayed = $false
    if ($null -ne $cim.PSObject.Properties['DelayedAutoStart']) { $delayed = [bool]$cim.DelayedAutoStart }
    $state = 'Unknown'
    try {
        $controller = Get-Service -Name $name -ErrorAction Stop
        $state = switch ([int]$controller.Status) {
            1 { 'Stopped' }
            2 { 'StartPending' }
            3 { 'StopPending' }
            4 { 'Running' }
            5 { 'ContinuePending' }
            6 { 'PausePending' }
            7 { 'Paused' }
            default { 'Unknown' }
        }
    } catch { $state = 'Unknown' }

    return @{ metadata = [pscustomobject]@{
        Name = [string]$cim.Name
        Start = $regStart
        DelayedAutoStart = $delayed
        State = $state
    } }
}

function Set-ManagementServiceStartType([string]$name, [string]$target) {
    # Only auto (Automatic) and manual (Manual) are legal mutation targets.
    # Changes only StartType, verifies it plus the delayed flag, and restores
    # the original StartType when the write or the verify fails.
    if ($target -ne 'auto' -and $target -ne 'manual') {
        return @{ refused = $true; reason = 'unsupported'; message = ("Target start type '{0}' is not supported; use auto or manual." -f $target) }
    }

    # The deny policy is applied again inside the mutation path, independent of
    # whatever the caller decided.
    $policy = Get-ManagementServiceMetadata $name
    if ($null -ne $policy.refused) { return $policy }
    $meta = $policy.metadata

    $targetStart = 2
    if ($target -eq 'manual') { $targetStart = 3 }
    $startTypeWord = 'Automatic'
    if ($target -eq 'manual') { $startTypeWord = 'Manual' }

    if ($meta.Start -eq $targetStart) {
        # Idempotent: already in the requested state, no write.
        $payload = 'SERVICE|{0}|{1}|{2}' -f (Encode-Base64UrlUtf8 $meta.Name), $startTypeWord, $meta.State
        return @{ ok = $true; code = 0; payload = $payload }
    }

    try {
        if ($targetStart -eq 2) {
            Set-Service -Name $meta.Name -StartupType Automatic -ErrorAction Stop
            # Set-Service cannot keep a delayed-auto start, so restore the flag
            # the service had before the change.
            if ($meta.DelayedAutoStart) {
                & sc.exe config $meta.Name start= delayed-auto | Out-Null
            }
        }
        else { Set-Service -Name $meta.Name -StartupType Manual -ErrorAction Stop }
    } catch {
        return @{ ok = $false; code = 1; phase = 'write'; message = ("could not change service '{0}': {1}" -f $meta.Name, $_.Exception.Message) }
    }

    # Verify the StartType read-back. The delayed-auto flag only applies to an
    # Automatic start, so a Manual target is not compared against it: Windows
    # reports it as false once the service is Manual.
    Start-Sleep -Milliseconds 300
    $verified = $null
    try { $verified = Get-ManagementServiceMetadata $meta.Name } catch { $verified = $null }
    $verifiedMeta = $null
    if ($null -ne $verified -and $null -eq $verified.refused) { $verifiedMeta = $verified.metadata }
    $delayedOk = $true
    if ($targetStart -eq 2) { $delayedOk = $verifiedMeta.DelayedAutoStart -eq $meta.DelayedAutoStart }
    if ($null -eq $verifiedMeta -or $verifiedMeta.Start -ne $targetStart -or -not $delayedOk) {
        $rollbackError = $null
        try {
            if ($meta.Start -eq 2) { Set-Service -Name $meta.Name -StartupType Automatic -ErrorAction Stop }
            elseif ($meta.Start -eq 3) { Set-Service -Name $meta.Name -StartupType Manual -ErrorAction Stop }
        } catch {
            $rollbackError = $_.Exception.Message
        }
        if ($null -ne $rollbackError) {
            return @{ ok = $false; code = 1; phase = 'rollback'; message = ("service '{0}' did not reach the requested state and the original start type could not be restored: {1}" -f $meta.Name, $rollbackError) }
        }
        return @{ ok = $false; code = 1; phase = 'verify'; message = ("service '{0}' did not reach the requested state; the original start type was restored." -f $meta.Name) }
    }

    $payload = 'SERVICE|{0}|{1}|{2}' -f (Encode-Base64UrlUtf8 $meta.Name), $startTypeWord, $verifiedMeta.State
    return @{ ok = $true; code = 0; payload = $payload }
}

function Invoke-ManagementCommand([string]$command) {
    # $command is the raw, case-preserved mailbox command: the Base64URL
    # service-name field is case-sensitive and must not have been lowercased.
    # Always terminates via Emit.
    if ($command -like 'task:*') {
        $segments = @($command -split ':')
        if ($segments.Count -ne 3 -or ($segments[1] -ne 'enable' -and $segments[1] -ne 'disable')) {
            Say 'ERROR: malformed request.'
            Emit $nonce 4
        }
        $outcome = Set-ManagementTaskEnabled -Name $segments[2] -Enabled ($segments[1] -eq 'enable')
        if ($outcome.refused) {
            Say ('REFUSED|task|' + (Encode-Base64UrlUtf8 $segments[2]) + '|' + $outcome.reason + '|' + $outcome.message)
            Emit $nonce 7
        }
        if ($outcome.ok) {
            Say $outcome.payload
            Emit $nonce 0
        }
        Say ('ERROR|' + $outcome.phase + '|' + $outcome.message)
        Emit $nonce 1
    }

    if ($command -like 'service:*') {
        $segments = @($command -split ':')
        if ($segments.Count -ne 3 -or ($segments[1] -ne 'auto' -and $segments[1] -ne 'manual')) {
            Say 'ERROR: malformed request.'
            Emit $nonce 4
        }
        $name = Decode-Base64UrlUtf8 $segments[2]
        if ($null -eq $name) {
            Say 'ERROR: the service name is not valid Base64URL.'
            Emit $nonce 4
        }
        # Shape check of the decoded name: service names legitimately contain
        # spaces ("Killer Network Service"), so only block a path separator and
        # control characters, which could escape the registry lookup. The WQL
        # filter escapes quotes itself.
        if ([string]::IsNullOrWhiteSpace($name) -or $name.Length -gt 256 -or $name -match '[\\\x00-\x1F]') {
            Say ('REFUSED|service|' + $segments[2] + '|unknown|The decoded service name is not a valid service name.')
            Emit $nonce 7
        }
        $outcome = Set-ManagementServiceStartType -Name $name -Target $segments[1]
        if ($outcome.refused) {
            Say ('REFUSED|service|' + $segments[2] + '|' + $outcome.reason + '|' + $outcome.message)
            Emit $nonce 7
        }
        if ($outcome.ok) {
            Say $outcome.payload
            Emit $nonce 0
        }
        Say ('ERROR|' + $outcome.phase + '|' + $outcome.message)
        Emit $nonce 1
    }

    # Unreachable with the parser whitelist. Terminate rather than fall through
    # to the charge-limit write below.
    Say 'ERROR: malformed request.'
    Emit $nonce 4
}

function Invoke-RecoveryCommand {
    # -Action recovery: the hidden BattCtlRecovery task's mailbox-consuming
    # mode. The app writes the normal nonce-tagged request and triggers this
    # task, because a disabled BattCtl task cannot run to enable itself.
    # Accepts only task:enable:BattCtl; never the restore path, never the
    # BatteryControl dispatch.
    $nonce = ''
    $command = ''
    try { $req = [IO.File]::ReadAllText($ReqPath) } catch { Say 'ERROR: cannot read request file.'; Emit '' 1 }
    $parts = $req.Trim() -split '\|', 2
    if ($parts.Count -ge 1) { $nonce = $parts[0].Trim() }
    if ($parts.Count -ge 2) { $command = $parts[1].Trim() }
    if ($nonce -notmatch '^[0-9A-Za-z]{4,64}$' -or $command -cne 'task:enable:BattCtl') {
        Say 'ERROR: malformed request.'
        Emit $nonce 4
    }

    # The helper must itself be enabled: a disabled helper cannot have been
    # triggered legitimately, and honouring the request would bypass the
    # recovery guard.
    $recovery = Get-ManagementTaskState 'BattCtlRecovery'
    if ($null -eq $recovery -or -not $recovery.Enabled) {
        Say ('REFUSED|task|' + (Encode-Base64UrlUtf8 'BattCtl') + '|recovery-missing|BattCtlRecovery is missing or disabled.')
        Emit $nonce 7
    }

    $outcome = Set-ManagementTaskEnabled -Name 'BattCtl' -Enabled $true
    if ($outcome.refused) {
        Say ('REFUSED|task|' + (Encode-Base64UrlUtf8 'BattCtl') + '|' + $outcome.reason + '|' + $outcome.message)
        Emit $nonce 7
    }
    if ($outcome.ok) {
        Say $outcome.payload
        Emit $nonce 0
    }
    Say ('ERROR|' + $outcome.phase + '|' + $outcome.message)
    Emit $nonce 1
}

$directMode = -not [string]::IsNullOrEmpty($Action)
$command = ''
$commandRaw = ''
if ($directMode) {
    # Recovery mode branches before everything else; see Invoke-RecoveryCommand.
    if ($Action -eq 'recovery') { Invoke-RecoveryCommand }
    $command = $Action.ToLower()
} else {
    # ---------------- parse request ---------------------------------------------
    # $commandRaw keeps the original case: task commands name exact tasks and
    # the Base64URL service-name field is case-sensitive.
    $nonce = ''; $command = ''; $commandRaw = ''
    try { $req = [IO.File]::ReadAllText($ReqPath) } catch { Say 'ERROR: cannot read request file.'; Emit '' 1 }
    $parts = $req.Trim() -split '\|', 2
    if ($parts.Count -ge 1) { $nonce      = $parts[0].Trim() }
    if ($parts.Count -ge 2) { $commandRaw = $parts[1].Trim() }
    $command = $commandRaw.ToLower()
    if ($nonce -notmatch '^[0-9A-Za-z]{4,64}$' -or
        ($command -notmatch '^task:(enable|disable):[A-Za-z0-9_-]+$' -and
         $command -notmatch '^service:(auto|manual):[A-Za-z0-9_-]+$' -and
         $command -notmatch '^gaming:fan:custom:\d+:\d+$' -and
         $command -notmatch '^gaming:fan:(ac|dc):custom:\d+:\d+$' -and
         @('status', 'on', 'off', 'toggle', 'snapshot',
           'calibration:on', 'calibration:off', 'calibration:status',
           'gpu:status', 'gpu:on', 'gpu:off',
           'gaming:status', 'gaming:mode:quiet', 'gaming:mode:default',
           'gaming:mode:extreme', 'gaming:fan:auto', 'gaming:fan:max',
           'gaming:mode:ac:quiet', 'gaming:mode:ac:default',
           'gaming:mode:ac:extreme', 'gaming:mode:dc:quiet',
           'gaming:mode:dc:default', 'gaming:mode:dc:extreme',
           'gaming:fan:ac:auto', 'gaming:fan:ac:max',
           'gaming:fan:dc:auto', 'gaming:fan:dc:max',
           'disks:status') -notcontains $command)) {
        Say 'ERROR: malformed request.'
        Emit $nonce 4
    }
}

if ($directMode -and $command -eq 'restore') {
    $desiredText = $null
    try { $desiredText = [IO.File]::ReadAllText($DesiredPath) } catch { $desiredText = $null }
    if ($null -eq $desiredText -or $desiredText.Trim() -notmatch '^[01]$') {
        # No saved charge-limit state: skip the restore below, but still
        # apply the active context's gaming preference (second restore
        # block). Its exit code governs only in this case.
        $restoreRequested = $false
        $desired = $null
    } else {
        $restoreRequested = $true
        $desired = [int]$desiredText.Trim()
    }
} else {
    $restoreRequested = $false
    $desired = $null
}

# History sampling. Direct mode only, dispatched before the BatteryControl
# search on purpose: sampling must work on models with no Acer provider and
# must never touch $bc or the mailbox.
if ($directMode -and $command -eq 'sample') {
    try { Add-HistorySample; exit 0 } catch {
        Direct-Exit 1 ('history sample failed: ' + $_.Exception.Message)
    }
}

# Gaming power-context apply. Direct mode only (the BattCtlPower task's
# 1-minute poll, and the restore path below): dispatched before the
# BatteryControl lookup like sample, touches no mailbox, and never errors
# on machines without the gaming interface.
if ($directMode -and $command -eq 'gamingapply') {
    $gamingApply = Invoke-GamingApplyCurrentContext
    Direct-Exit $gamingApply.code $gamingApply.message
}

# Management dispatch. Must sit before the BatteryControl lookup, just as the
# GPU dispatch does: task:*/service:* commands never touch the firmware, and a
# fall-through would reach the charge-limit write with $bc = $null. The raw
# command is passed because the Base64URL service-name field is case-sensitive.
# Invoke-ManagementCommand always terminates via Emit.
if ($command -like 'task:*' -or $command -like 'service:*') {
    Invoke-ManagementCommand $commandRaw
}

# ---------------- WMI --------------------------------------------------------
# GPU and gaming commands never touch BatteryControl: they must work even when
# the Acer provider is absent or stuck.
$bc = $null
$attempts = 1
if ($directMode -and $command -eq 'restore') { $attempts = 10 }
if ($command -notlike 'gpu:*' -and $command -notlike 'gaming:*') {
    for ($attempt = 1; $attempt -le $attempts -and $null -eq $bc; $attempt++) {
        try { $bc = Get-WmiObject -Namespace root\wmi -Class BatteryControl -ErrorAction Stop } catch { $bc = $null }
        if ($null -eq $bc -and $attempt -lt $attempts) { Start-Sleep -Seconds 3 }
    }
    if ($null -eq $bc) {
        if ($command -eq 'snapshot') {
            $snapshotJson = Get-SnapshotJson $false
            Write-SnapshotResult $snapshotJson 2
        }
        if ($directMode) {
            Direct-Exit 2 'root\WMI:BatteryControl instance not found; provider did not become ready.'
        } else {
            Say 'ERROR: root\WMI:BatteryControl instance not found.'
            Say '       This firmware does not expose the charge limit, or the WMI provider is not responding.'
            Emit $nonce 2
        }
    }
}


if ($command -eq 'snapshot') {
    $snapshotCode = 0
    $snapshotJson = $null
    try { $snapshotJson = Get-SnapshotJson $true } catch {
        $snapshotCode = 1
        # The snapshot failed for an unknown reason — report unknown state, not
        # "unsupported" (only the no-provider path may claim that).
        $snapshotJson = Get-SnapshotJson $null
    }
    Write-SnapshotResult $snapshotJson $snapshotCode
}

if ($directMode -and $command -eq 'restore' -and $restoreRequested) {
    # Charge-limit restore first (unchanged semantics and exit code), then
    # the gaming preference for the active context. The whole
    # read-compare-write-verify cycle holds the firmware lock; the 700 ms
    # read-back sleep stays inside it. A normal throw (e.g. the bounded
    # mutex wait timing out) is the exit-1 path. The outcome is captured in
    # $script: variables instead of exiting in place so the gaming apply
    # below can run afterwards: a gaming failure is logged but never
    # changes the charge-limit restore exit code.
    $script:restoreOutcomeCode = 1
    $script:restoreOutcomeMessage = 'restore did not run'
    try {
        Invoke-FirmwareLocked {
        $restoreControl = Read-Control
        if ($null -eq $restoreControl) {
            $script:restoreOutcomeCode = 1
            $script:restoreOutcomeMessage = 'could not read control state for restore'
            return
        }
        if ($restoreControl.CalibrationOn) {
            # The running cycle writes the limit itself when it finishes;
            # restoring over it mid-cycle would fight the firmware.
            $script:restoreOutcomeCode = 0
            $script:restoreOutcomeMessage = 'skipped: battery calibration is on'
            return
        }
        $actual = 0
        if ($restoreControl.HealthOn) { $actual = 1 }
        if ($actual -eq $desired) {
            $script:restoreOutcomeCode = 0
            $script:restoreOutcomeMessage = 'already at desired state'
            return
        }
        $writeOk = $false
        try { $writeOk = Write-Limit $desired } catch { $writeOk = $false }
        if (-not $writeOk) {
            $script:restoreOutcomeCode = 1
            $script:restoreOutcomeMessage = ('restore write failed for ' + (Describe $desired))
            return
        }
        Start-Sleep -Milliseconds 700
        $readBack = $null
        try { $readBack = Read-Limit } catch { $readBack = $null }
        if ($null -eq $readBack) {
            $script:restoreOutcomeCode = 1
            $script:restoreOutcomeMessage = 'restore wrote value but read-back failed'
            return
        }
        if ($readBack -ne $desired) {
            $script:restoreOutcomeCode = 1
            $script:restoreOutcomeMessage = ('restore mismatch: wanted ' + (Describe $desired) + ', got ' + (Describe $readBack))
            return
        }
        $script:restoreOutcomeCode = 0
        $script:restoreOutcomeMessage = ('restored desired state: ' + (Describe $readBack))
    }
    } catch {
        $script:restoreOutcomeCode = 1
        $script:restoreOutcomeMessage = ('restore failed: ' + $_.Exception.Message)
    }

    # Gaming: apply the saved preference for the context that is active now
    # (no AC/40% guard - the DC preference exists to be applied unplugged).
    # Absent gaming hardware and no-preference are exit-0 no-ops inside
    # Invoke-GamingApplyCurrentContext. The result is logged and, on
    # failure, appended to the restore message, but the exit code stays the
    # charge-limit restore's: the resume task must not report failure for
    # gaming alone.
    $gamingApply = Invoke-GamingApplyCurrentContext
    Log-Direct ('restore gamingapply: ' + $gamingApply.message + ' (exit ' + $gamingApply.code + ')')
    $restoreMessage = $script:restoreOutcomeMessage
    if ($gamingApply.code -ne 0) {
        $restoreMessage += '; gaming: ' + $gamingApply.message
    }
    Direct-Exit $script:restoreOutcomeCode $restoreMessage
}

if ($directMode -and $command -eq 'restore' -and -not $restoreRequested) {
    # No saved charge-limit desired state (nothing to restore above): the
    # gaming preference for the active context still applies, and its exit
    # code governs - a no-op success when nothing is saved or the gaming
    # interface is absent.
    $gamingApply = Invoke-GamingApplyCurrentContext
    Direct-Exit $gamingApply.code $gamingApply.message
}

# GPU dispatch. Must sit before Read-Limit below: $bc is $null on this path and a
# fall-through would reach Write-Limit with $target = $null and silently clear
# the charge limit. Invoke-GpuCommand always terminates via Emit/Direct-Exit.
if ($command -like 'gpu:*') {
    Invoke-GpuCommand $command
}

# Gaming dispatch. Must sit before Read-Limit below for the same reason as the
# GPU dispatch: $bc is $null on this path. Invoke-GamingCommand always
# terminates via Emit/Direct-Exit.
if ($command -like 'gaming:*') {
    Invoke-GamingCommand $command
}

# ---------------- calibration -------------------------------------------------
# Mailbox-only commands (the -Action ValidateSet deliberately stays without
# them). Every branch below terminates via Emit/Direct-Exit, so a calibration
# command can never fall through to the charge-limit write section.
# ---------------- disks:status (read-only, before calibration) ----------------
if ($command -eq 'disks:status') {
    try {
        $disks = Get-DisksSnapshot
        $line = Get-DisksStatusLine -Disks $disks
        if ($directMode) { Direct-Exit 0 $line }
        Say $line
        Emit $nonce 0
    } catch {
        if ($directMode) { Direct-Exit 1 $_.Exception.Message }
        Say ('ERROR: ' + $_.Exception.Message)
        Emit $nonce 1
    }
}

if ($command -like 'calibration:*') {
    if ($command -eq 'calibration:status') {
        # Read-only: reports both bits, never refuses.
        $control = $null
        try { $control = Invoke-FirmwareLocked { Read-Control } } catch { $control = $null }
        if ($null -eq $control) {
            if ($directMode) { Direct-Exit 1 'could not read control state' }
            Say 'ERROR: could not read control state.'; Emit $nonce 1
        }
        $savedWord = 'none'
        try {
            $savedText = [IO.File]::ReadAllText($DesiredPath)
            if ($savedText.Trim() -match '^[01]$') {
                $savedWord = if ([int]$savedText.Trim() -eq 1) { 'ON (80%)' } else { 'OFF (100%)' }
            }
        } catch { $savedWord = 'none' }
        $calBit = 'not supported'
        if ($control.CalibrationSupported) {
            $calBit = 'OFF'
            if ($control.CalibrationOn) { $calBit = 'ON' }
        }
        $line = ('Battery calibration: supported = {0}, cycle = {1}, limit = {2}, saved limit: {3}.' -f
            $control.CalibrationSupported, $calBit, (Describe ([int]$control.HealthOn)), $savedWord)
        if ($directMode) { Direct-Exit 0 $line }
        Say $line
        Emit $nonce 0
    }

    if ($command -eq 'calibration:on') {
        # A normal throw (e.g. the bounded mutex wait timing out) becomes a
        # written result with exit 1, never a silently dead worker.
        try {
            Invoke-FirmwareLocked {
            $control = Read-Control
            if ($null -eq $control) {
                if ($directMode) { Direct-Exit 1 'could not read control state' }
                Say 'ERROR: could not read control state.'; Emit $nonce 1
            }
            if (-not $control.CalibrationSupported) {
                # Refusal, not failure: the firmware has no calibration bit.
                if ($directMode) { Direct-Exit 6 'Battery calibration is not supported by this firmware.' }
                Say 'ERROR: battery calibration is not supported by this firmware.'; Emit $nonce 6
            }
            if ($control.CalibrationOn) {
                # Already running: no write, no metadata touch, no reset.
                if ($directMode) { Direct-Exit 0 'Calibration is already on.' }
                Say 'Calibration is already on.'
                Emit $nonce 0
            }
            $telemetry = Get-BatteryTelemetry
            if ($telemetry.present -ne $true) {
                if ($directMode) { Direct-Exit 6 'Battery calibration needs a battery present; none was found.' }
                Say 'ERROR: battery calibration needs a battery present; none was found.'; Emit $nonce 6
            }
            if ($telemetry.powerOnline -ne $true) {
                if ($directMode) { Direct-Exit 6 'Battery calibration needs the charger plugged in.' }
                Say 'ERROR: battery calibration needs the charger plugged in.'; Emit $nonce 6
            }
            $writeOk = $false
            try { $writeOk = Write-Calibration $true } catch { $writeOk = $false }
            if (-not $writeOk) {
                if ($directMode) { Direct-Exit 1 'wrote calibration on but SetBatteryHealthControl returned failure' }
                Say 'ERROR: SetBatteryHealthControl(calibration on) returned failure.'; Emit $nonce 1
            }
            Start-Sleep -Milliseconds 700
            $verify = Read-Control
            if ($null -eq $verify -or -not $verify.CalibrationOn) {
                if ($directMode) { Direct-Exit 1 'wrote calibration on but read-back is not on' }
                Say 'ERROR: wrote calibration on but read-back is not on.'; Emit $nonce 1
            }
            if ($directMode) { Direct-Exit 0 'Battery calibration: ON (firmware cycle running).' }
            Say 'Battery calibration: ON (firmware cycle running).'
            Emit $nonce 0
        }
        } catch {
            Say ('ERROR: ' + $_.Exception.Message)
            Emit $nonce 1
        }
    }

    if ($command -eq 'calibration:off') {
        try {
            Invoke-FirmwareLocked {
            $control = Read-Control
            if ($null -eq $control) {
                # Unreadable control: refuse with no writes, the firmware state
                # is unknown and a blind calibration-off could fight a cycle.
                if ($directMode) { Direct-Exit 1 'could not read control state' }
                Say 'ERROR: could not read control state.'; Emit $nonce 1
            }
            if ($control.CalibrationOn) {
                $writeOk = $false
                try { $writeOk = Write-Calibration $false } catch { $writeOk = $false }
                if (-not $writeOk) {
                    if ($directMode) { Direct-Exit 1 'SetBatteryHealthControl(calibration off) returned failure' }
                    Say 'ERROR: SetBatteryHealthControl(calibration off) returned failure.'; Emit $nonce 1
                }
                Start-Sleep -Milliseconds 700
                $verify = Read-Control
                if ($null -eq $verify -or $verify.CalibrationOn) {
                    # Cycle still running: do NOT restore the health mode now,
                    # the firmware owns the limit bit until the cycle ends.
                    if ($directMode) { Direct-Exit 1 'wrote calibration off but read-back is still on' }
                    Say 'ERROR: wrote calibration off but read-back is still on.'; Emit $nonce 1
                }
                $control = $verify
            }
            # Calibration confirmed off. desired.txt decides the restore: only
            # 0/1 counts, anything else is "no saved limit" and the health mode
            # is left exactly as the firmware reports it.
            $savedText = $null
            try { $savedText = [IO.File]::ReadAllText($DesiredPath) } catch { $savedText = $null }
            $saved = $null
            if ($null -ne $savedText -and $savedText.Trim() -match '^[01]$') {
                $saved = [int]$savedText.Trim()
            }
            if ($null -eq $saved) {
                if ($directMode) { Direct-Exit 0 'Battery calibration: OFF. No saved limit to restore.' }
                Say 'Battery calibration: OFF. No saved limit to restore.'
                Emit $nonce 0
            }
            $healthNow = 0
            if ($control.HealthOn) { $healthNow = 1 }
            $savedWord = if ($saved -eq 1) { 'ON (80%)' } else { 'OFF (100%)' }
            $limitLine = 'Battery calibration: OFF. Saved limit already in place: ' + $savedWord + '.'
            if ($healthNow -ne $saved) {
                # The write's return is not consulted on purpose: the read-back
                # below is the source of truth, and an unchanged state surfaces
                # as the health mismatch.
                try { $null = Write-Limit $saved } catch { }
                Start-Sleep -Milliseconds 700
                $verifyControl = $null
                try { $verifyControl = Read-Control } catch { $verifyControl = $null }
                if ($null -eq $verifyControl) {
                    # Cannot confirm what the firmware holds now: fail closed.
                    if ($directMode) { Direct-Exit 1 'wrote the saved limit but control read-back failed' }
                    Say 'ERROR: wrote the saved limit but control read-back failed.'
                    Emit $nonce 1
                }
                if ($verifyControl.CalibrationOn) {
                    # No longer "calibration off" — a failure, not the warning.
                    if ($directMode) { Direct-Exit 1 'battery calibration is running again; the saved limit was not restored' }
                    Say 'ERROR: battery calibration is running again; the saved limit was not restored.'
                    Emit $nonce 1
                }
                $healthBack = 0
                if ($verifyControl.HealthOn) { $healthBack = 1 }
                if ($healthBack -ne $saved) {
                    # Calibration is confirmed off: warning + exit 0 so the app
                    # shows it and its Retry calls calibration:off again.
                    if ($directMode) { Direct-Exit 0 'WARNING: battery calibration is off, but the saved limit was not restored.' }
                    Say 'WARNING: battery calibration is off, but the saved limit was not restored.'
                    Emit $nonce 0
                }
                $limitLine = 'Battery calibration: OFF. Saved limit restored: ' + $savedWord + '.'
            }
            if ($directMode) { Direct-Exit 0 $limitLine }
            Say $limitLine
            Emit $nonce 0
        }
        } catch {
            Say ('ERROR: ' + $_.Exception.Message)
            Emit $nonce 1
        }
    }
}

# ---------------- charge limit (status, on, off, toggle) ----------------------
# 'on', 'off' and 'toggle' hold the firmware lock across the whole
# read-lockout-write-verify-save cycle: the control read doubles as the
# calibration lockout, so a mailbox calibration:on starting a cycle mid-write
# can never interleave, and a running cycle refuses the write outright.
if ($command -eq 'status') {
    # Read-only: reports the limit bit and the calibration bit. A null control
    # read fails closed through the existing provider-failure exit (1).
    $statusControl = $null
    try { $statusControl = Invoke-FirmwareLocked { Read-Control } } catch { $statusControl = $null }
    if ($null -eq $statusControl) {
        if ($directMode) { Direct-Exit 1 'could not read charge-limit status' }
        Say 'ERROR: could not read charge-limit status.'; Emit $nonce 1
    }
    $now = 0
    if ($statusControl.HealthOn) { $now = 1 }
    $calText = 'calibration: not supported'
    if ($statusControl.CalibrationSupported) {
        $calWord = 'OFF'
        if ($statusControl.CalibrationOn) { $calWord = 'ON' }
        $calText = 'calibration: ' + $calWord
    }
    $statusMessage = 'Battery Charge Limit: ' + (Describe $now) + ' | ' + $calText
    if ($directMode) { Direct-Exit 0 $statusMessage }
    Say $statusMessage
    Emit $nonce 0
}

if ($command -in @('on', 'off', 'toggle')) {
    try {
        Invoke-FirmwareLocked {
        # Lockout read comes before the $before read, under the same lock:
        # refusal is decided before any limit write is attempted.
        $lockControl = Read-Control
        if ($null -eq $lockControl) {
            # Provider read failed: the existing failure exit (1), no write.
            if ($directMode) { Direct-Exit 1 ('could not read current state for ' + $command) }
            Say ('ERROR: could not read current state for ' + $command + '.'); Emit $nonce 1
        }
        if ($lockControl.CalibrationOn) {
            # A running cycle owns the limit bit: no write, no desired.txt touch.
            if ($directMode) { Direct-Exit 6 'Battery calibration is on. Stop it before changing the charge limit.' }
            Say 'Battery calibration is on. Stop it before changing the charge limit.'
            Emit $nonce 6
        }
        $before = 0
        if ($lockControl.HealthOn) { $before = 1 }
        $target = $null
        if ($command -eq 'on') { $target = 1 }
        if ($command -eq 'off') { $target = 0 }
        if ($command -eq 'toggle') {
            if ($before -eq 1) { $target = 0 } else { $target = 1 }
        }

        # Unconditional write, then read-back verify (catches silent "ret=0 but EC did not apply").
        if (-not (Write-Limit $target)) {
            $writeError = 'ERROR: SetBatteryHealthControl(' + $target + ') returned failure.'
            if ($directMode) { Direct-Exit 1 $writeError }
            Say $writeError
            Emit $nonce 1
        }
        Start-Sleep -Milliseconds 700
        $after = Read-Limit
        if ($null -eq $after) {
            if ($directMode) { Direct-Exit 1 'wrote value but read-back failed' }
            Say 'ERROR: wrote value but read-back failed.'; Emit $nonce 1
        }
        if ($after -ne $target) {
            $verifyError = 'ERROR: wrote ' + (Describe $target) + ' but read-back is ' + (Describe $after) + '.'
            if ($directMode) { Direct-Exit 1 $verifyError }
            Say $verifyError
            Emit $nonce 1
        }
        $desiredSaveError = $null
        try { Save-DesiredState $target } catch { $desiredSaveError = $_.Exception.Message }
        if ($null -ne $desiredSaveError) {
            if ($directMode) { Direct-Exit 1 ('could not save desired state: ' + $desiredSaveError) }
            Say ('ERROR: could not save desired state: ' + $desiredSaveError)
            Emit $nonce 1
        }
        $state = 'set'
        if ($before -eq $target) { $state = 'already set' }
        $successMessage = 'Battery Charge Limit: ' + $state + ' -> ' + (Describe $after)
        if ($directMode) { Direct-Exit 0 $successMessage }
        Say $successMessage
        Emit $nonce 0
        }
        } catch {
            # Direct-Exit first: a direct run must not write a mailbox result
            # (Emit would clobber result.txt with an empty nonce).
            if ($directMode) { Direct-Exit 1 $_.Exception.Message }
            Say ('ERROR: ' + $_.Exception.Message)
            Emit $nonce 1
        }
    }
