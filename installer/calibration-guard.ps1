<#
    calibration-guard.ps1 - read-only install/uninstall guard.
    Exits 10 only on a firmware-confirmed running calibration cycle. A missing
    provider or an unreadable state warns on stderr and exits 0: an install is
    never blocked by a provider it cannot read. No writes, no task
    registration, no mailbox.
    Must run elevated; every caller already is (Inno Setup, the self-elevating
    install and uninstall scripts). Call sites capture stdout only, so the
    blocking message is written to stdout and warnings to stderr.
    Exit codes: 0 clear or unknown | 10 confirmed active calibration
#>
$ErrorActionPreference = 'Stop'

$RecoveryText = 'Stop calibration in Acer Battery, or run "battctl calibration:off" from an elevated prompt, then try again.'

$bc = $null
try { $bc = Get-WmiObject -Namespace root\wmi -Class BatteryControl -ErrorAction Stop } catch { $bc = $null }
if ($null -eq $bc) {
    [Console]::Error.WriteLine('calibration-guard: BatteryControl provider not found; calibration state unknown. Continuing.')
    exit 0
}

try {
    $r = $bc.GetBatteryHealthControlStatus([byte]1, [byte]1, [byte[]]@(0, 0))
    # Same read hazards as the worker's Read-Control: a short uReturn indexes
    # as $null ([int]$null is 0, a fake success) and a short uFunctionStatus
    # would read as "calibration off". Both are unknown, and unknown continues.
    if ($null -eq $r.uReturn -or $r.uReturn.Count -lt 1 -or [int]$r.uReturn[0] -ne 0) {
        [Console]::Error.WriteLine('calibration-guard: BatteryControl returned failure; calibration state unknown. Continuing.')
        exit 0
    }
    if ($null -eq $r.uFunctionStatus -or $r.uFunctionStatus.Count -lt 2) {
        [Console]::Error.WriteLine('calibration-guard: no calibration byte returned; calibration state unknown. Continuing.')
        exit 0
    }
    # Any used status byte outside 0/1 is malformed, not "off": same
    # classification as the worker's Read-Control.
    $calibrationByte = [int]$r.uFunctionStatus[1]
    if ($calibrationByte -ne 0 -and $calibrationByte -ne 1) {
        [Console]::Error.WriteLine('calibration-guard: malformed calibration byte; calibration state unknown. Continuing.')
        exit 0
    }
    if ($calibrationByte -eq 1) {
        [Console]::Out.WriteLine('A battery calibration cycle is running. It must be stopped before install or uninstall.')
        [Console]::Out.WriteLine($RecoveryText)
        exit 10
    }
} catch {
    [Console]::Error.WriteLine("calibration-guard: control read failed ($($_.Exception.Message)); calibration state unknown. Continuing.")
    exit 0
}
exit 0
