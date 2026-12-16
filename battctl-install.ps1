<#
    battctl-install.ps1 - one-time elevated setup.
      * copies the worker to C:\Program Files\battctl  (admin-only, safe for SYSTEM to run)
      * creates the mailbox C:\ProgramData\battctl\mailbox and grants the invoking user Modify
      * registers the on-demand scheduled task "BattCtl" (SYSTEM, highest privileges, 60s cap)
      * registers the boot/resume scheduled task "BattCtlResume" (SYSTEM, highest privileges)
      * registers the battery-history sampler task "BattCtlHistory" (SYSTEM, every 5 min)
      * registers the gaming power-context task "BattCtlPower" (SYSTEM, every 1 min;
        applies the saved AC/DC gaming mode+fan preference for the active context)
      * registers the hidden on-demand recovery task "BattCtlRecovery"
        (SYSTEM, highest privileges, 60s cap; re-enables BattCtl without UAC)
      * creates C:\ProgramData\battctl\history and grants the invoking user read
    Self-elevates via UAC on the first run. Re-run it any time to update.
    -Quiet skips self-elevation and the interactive output (used by the Inno Setup
    installer, which is already elevated and captures no console).
#>
param(
    [switch]$Quiet,
    [switch]$ProvisionOnly
)
$ErrorActionPreference = 'Stop'

# All user-facing messages go through here so -Quiet can silence them without
# scattering conditionals over every line.
function Say([string]$Message) {
    if (-not $Quiet) { Write-Host $Message }
}

$SourceDir = Split-Path -Parent $PSCommandPath
$TargetDir = 'C:\Program Files\battctl'
$DataDir   = 'C:\ProgramData\battctl'
$Mailbox   = Join-Path $DataDir 'mailbox'
$HistoryDir = Join-Path $DataDir 'history'
$TaskName  = 'BattCtl'
$ResumeTaskName = 'BattCtlResume'
$HistoryTaskName = 'BattCtlHistory'
$PowerTaskName = 'BattCtlPower'
$RecoveryTaskName = 'BattCtlRecovery'
$WorkerSrc = Join-Path $SourceDir 'battctl-worker.ps1'
$WorkerDst = Join-Path $TargetDir 'battctl-worker.ps1'
$FrontendPsSrc  = Join-Path $SourceDir 'battctl.ps1'
$FrontendCmdSrc = Join-Path $SourceDir 'battctl.cmd'

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
           ).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin -and -not $Quiet) {
    Say 'Elevating (UAC)...'
    $p = Start-Process powershell.exe -Verb RunAs -Wait -PassThru -ArgumentList @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`""
    )
    # The elevated child's console closes immediately, so its blocking message
    # would be lost; the parent repeats it here. -Quiet (Inno) stays silent:
    # Setup shows its own message.
    if ($p.ExitCode -eq 10) {
        Say 'A battery calibration cycle is running. Stop calibration in Acer Battery, or run "battctl calibration:off" from a command prompt, then try again.'
    }
    exit $p.ExitCode
}

# Blocks on a firmware-confirmed calibration cycle; an unreadable provider
# warns and lets the install continue. The repo keeps the guard in installer\,
# the Inno copy beside this script. stdout-only capture, and the call runs at
# 'Continue': a redirected guard warning would otherwise terminate the script
# ($ErrorActionPreference = 'Stop').
$GuardSrc = Join-Path $SourceDir 'installer\calibration-guard.ps1'
if (-not (Test-Path $GuardSrc)) { $GuardSrc = Join-Path $SourceDir 'calibration-guard.ps1' }
if (Test-Path $GuardSrc) {
    $prevEap = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $guardOut = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $GuardSrc
    } finally {
        $ErrorActionPreference = $prevEap
    }
    if ($LASTEXITCODE -eq 10) {
        foreach ($line in @($guardOut)) { if ("$line".Trim() -ne '') { Say "$line" } }
        exit 10
    }
}

New-Item -ItemType Directory -Force -Path $TargetDir | Out-Null
New-Item -ItemType Directory -Force -Path $Mailbox   | Out-Null
New-Item -ItemType Directory -Force -Path $HistoryDir | Out-Null

# The Inno Setup installer already copied the worker and CLI into place, so
# -ProvisionOnly skips the source checks and copy and only does the plumbing
# (tasks, PATH, mailbox ACL).
if (-not $ProvisionOnly) {
    if (-not (Test-Path $WorkerSrc)) { Write-Error "worker source not found: $WorkerSrc"; exit 1 }
    if (-not (Test-Path $FrontendPsSrc)) { Write-Error "front-end source not found: $FrontendPsSrc"; exit 1 }
    if (-not (Test-Path $FrontendCmdSrc)) { Write-Error "command wrapper source not found: $FrontendCmdSrc"; exit 1 }

    Copy-Item -Path $WorkerSrc -Destination $WorkerDst -Force
    Copy-Item -Path $FrontendPsSrc -Destination (Join-Path $TargetDir 'battctl.ps1') -Force
    Copy-Item -Path $FrontendCmdSrc -Destination (Join-Path $TargetDir 'battctl.cmd') -Force
}

$machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
$targetPathKey = $TargetDir.TrimEnd([char]'\')
$pathEntries = @($machinePath -split ';' | Where-Object { $_ -ne '' })
$targetOnPath = $false
foreach ($entry in $pathEntries) {
    if ($entry.TrimEnd([char]'\') -ieq $targetPathKey) {
        $targetOnPath = $true
        break
    }
}
if ($targetOnPath) {
    Say "$TargetDir is already on the Machine PATH."
} else {
    if ([string]::IsNullOrEmpty($machinePath)) {
        $newMachinePath = $TargetDir
    } elseif ($machinePath.EndsWith(';')) {
        $newMachinePath = $machinePath + $TargetDir
    } else {
        $newMachinePath = $machinePath + ';' + $TargetDir
    }
    [Environment]::SetEnvironmentVariable('Path', $newMachinePath, 'Machine')
    Say "Added $TargetDir to the Machine PATH."
}

# Mailbox must be writable by the normal user (medium IL); worker dir stays admin-only.
$me = "$env:USERDOMAIN\$env:USERNAME"
$null = icacls $Mailbox /grant "${me}:(OI)(CI)M"
$null = icacls (Split-Path $Mailbox -Parent) /grant "${me}:(OI)(CI)M"
# History is written by SYSTEM; the app only reads it, so read is enough even
# though the parent directory grant above also reaches it.
$null = icacls $HistoryDir /grant "${me}:(OI)(CI)R"

$action = New-ScheduledTaskAction -Execute 'powershell.exe' `
    -Argument ('-NoProfile -ExecutionPolicy Bypass -File "' + $WorkerDst + '"')
$resumeAction = New-ScheduledTaskAction -Execute 'powershell.exe' `
    -Argument ('-NoProfile -ExecutionPolicy Bypass -File "' + $WorkerDst + '" -Action restore')
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit (New-TimeSpan -Seconds 60) -MultipleInstances IgnoreNew

Register-ScheduledTask -TaskName $TaskName -Action $action -Principal $principal -Settings $settings -Force | Out-Null

function Grant-TaskInteractiveUsersRun([string]$Name) {
    # Allow the normal (medium-IL) user to trigger the task without a UAC prompt.
    try {
        $sddl = 'D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGX;;;IU)'
        $svc  = New-Object -ComObject 'Schedule.Service'
        $svc.Connect()
        $root = $svc.GetFolder('\')
        $t = $root.GetTask($Name)
        $t.SetSecurityDescriptor($sddl, 0)
        Say ("Task security descriptor updated (Interactive Users may Run): " + $Name)
    } catch {
        Say ("Note: could not set task SDDL automatically for " + $Name + ": " + $_.Exception.Message)
    }
}

Grant-TaskInteractiveUsersRun $TaskName

$boot = New-ScheduledTaskTrigger -AtStartup
$boot.Delay = 'PT20S'
$cls = Get-CimClass -Namespace root/Microsoft/Windows/TaskScheduler -ClassName MSFT_TaskEventTrigger
$evt = New-CimInstance -CimClass $cls -ClientOnly
$evt.Enabled = $true
$evt.Delay = 'PT20S'
$evt.Subscription = '<QueryList><Query Id="0" Path="System"><Select Path="System">*[System[Provider[@Name=''Microsoft-Windows-Power-Troubleshooter''] and EventID=1]]</Select></Query></QueryList>'
Register-ScheduledTask -TaskName $ResumeTaskName -Action $resumeAction -Principal $principal -Settings $settings `
    -Trigger @($boot, $evt) -Force | Out-Null
Grant-TaskInteractiveUsersRun $ResumeTaskName

# Battery history sampler: every 5 minutes forever. StartWhenAvailable covers
# wake-ups missed while asleep (honest gaps, not missed windows). The repetition
# duration is long but bounded: [TimeSpan]::MaxValue serializes to
# P99999999DT23H59M59S, which Task Scheduler rejects with 0x80041318, and a
# re-install/update re-registers the task long before 10 years pass.
$historyAction = New-ScheduledTaskAction -Execute 'powershell.exe' `
    -Argument ('-NoProfile -ExecutionPolicy Bypass -File "' + $WorkerDst + '" -Action sample')
$historyTrigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) `
    -RepetitionInterval (New-TimeSpan -Minutes 5) -RepetitionDuration (New-TimeSpan -Days 3650)
$historySettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit (New-TimeSpan -Minutes 2) -MultipleInstances IgnoreNew -StartWhenAvailable
Register-ScheduledTask -TaskName $HistoryTaskName -Action $historyAction -Principal $principal `
    -Trigger $historyTrigger -Settings $historySettings -Force -ErrorAction Stop | Out-Null
# Harmless for a read-only sampler, and it keeps the task visible to a
# non-elevated `schtasks /query` for troubleshooting.
Grant-TaskInteractiveUsersRun $HistoryTaskName

# Gaming power-context apply: polls once a minute (gamingapply is idempotent
# and writes only when the firmware differs from the saved preference for
# the active context), so a charger plug/unplug applies the matching
# preference within about a minute. Trade-off: up to ~1 minute of latency
# after a power-source change, in exchange for no unverified event trigger.
# The 60 s cap stays: one run reads telemetry + at most a few verified
# writes. StartWhenAvailable covers wake-ups missed while asleep.
$powerAction = New-ScheduledTaskAction -Execute 'powershell.exe' `
    -Argument ('-NoProfile -ExecutionPolicy Bypass -File "' + $WorkerDst + '" -Action gamingapply')
$powerTrigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) `
    -RepetitionInterval (New-TimeSpan -Minutes 1) -RepetitionDuration (New-TimeSpan -Days 3650)
$powerSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit (New-TimeSpan -Seconds 60) -MultipleInstances IgnoreNew -StartWhenAvailable
Register-ScheduledTask -TaskName $PowerTaskName -Action $powerAction -Principal $principal `
    -Trigger $powerTrigger -Settings $powerSettings -Force -ErrorAction Stop | Out-Null
Grant-TaskInteractiveUsersRun $PowerTaskName

# Hidden on-demand recovery task: the app's only way to re-enable a disabled
# BattCtl task without UAC. Trigger-only (the app runs it after writing a
# nonce-tagged request) and never a user-facing background task; the worker's
# -Action recovery mode accepts only task:enable:BattCtl from the mailbox.
$recoveryAction = New-ScheduledTaskAction -Execute 'powershell.exe' `
    -Argument ('-NoProfile -ExecutionPolicy Bypass -File "' + $WorkerDst + '" -Action recovery')
$recoverySettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit (New-TimeSpan -Seconds 60) -MultipleInstances IgnoreNew -Hidden
Register-ScheduledTask -TaskName $RecoveryTaskName -Action $recoveryAction -Principal $principal `
    -Settings $recoverySettings -Force | Out-Null
# Interactive users must be able to trigger it without UAC: that is the whole
# point of the recovery path.
Grant-TaskInteractiveUsersRun $RecoveryTaskName

Say ''
Say 'Installed:'
Say ("  worker : $WorkerDst")
Say ("  mailbox: $Mailbox")
Say ("  task   : $TaskName  (SYSTEM / highest / on-demand)")
Say ("  resume : $ResumeTaskName  (SYSTEM / highest / boot and resume)")
Say ("  history: $HistoryTaskName  (SYSTEM / highest / sample every 5 min)")
Say ("  power  : $PowerTaskName  (SYSTEM / highest / gamingapply every 1 min)")
Say ''
Say 'Test with:  battctl status (smoke test; a new terminal may be required for battctl to be found)'
exit 0
