<#
    probe-acer-wmi.ps1 - read-only probe of Acer's ACPI-WMI gaming interface.

    Enumerates the Acer WMI classes, reads the AcerGamingFunction method table,
    and invokes GET methods only. No Set* method, service, registry value, or
    firmware state is changed. The raw values let us decode the profiles, fan
    modes and misc settings for this model before any write is implemented.

    Requires an elevated PowerShell window: enumerating the root\WMI ACPI
    instance returns Access denied at medium integrity.

    Exit codes: 0 ok | 1 not elevated or report write failed |
                2 AcerGamingFunction missing | 3 instance unavailable
#>
[CmdletBinding()]
param(
    [ValidateRange(0, 255)]
    [int]$MaxSelector = 7,

    [string]$OutFile
)

$ErrorActionPreference = 'Stop'

$script:ReportLines = New-Object 'System.Collections.Generic.List[string]'

function Write-Report {
    param(
        [string]$Text = ''
    )

    $script:ReportLines.Add($Text)
    Write-Output $Text
}

function ConvertTo-ProbeUInt64 {
    param(
        $Value
    )

    if ($null -eq $Value) {
        return $null
    }
    if ($Value -is [string]) {
        $text = $Value.Trim()
        if ($text -match '^0[xX]([0-9a-fA-F]+)$') {
            return [Convert]::ToUInt64($Matches[1], 16)
        }
        if ($text -match '^\d+$') {
            return [uint64]$text
        }
        return $null
    }
    try {
        return [uint64]$Value
    } catch {
        return $null
    }
}

function Format-ProbePropertyValue {
    param(
        $Value
    )

    if ($null -eq $Value) {
        return '<null>'
    }
    if ($Value -is [byte[]]) {
        $bytes = @($Value | ForEach-Object { '{0:X2}' -f $_ })
        return ('bytes[{0}]={1}' -f $Value.Length, ($bytes -join ' '))
    }
    $number = ConvertTo-ProbeUInt64 -Value $Value
    if ($null -ne $number) {
        return ('{0} (0x{0:X})' -f $number)
    }
    return ('{0}' -f $Value)
}

function Format-ProbeResult {
    param(
        $Result
    )

    $parts = @()
    foreach ($property in $Result.PSObject.Properties) {
        if ($property.Name -like 'PS*') {
            continue
        }
        if (@('CimClass', 'CimInstanceProperties', 'CimSystemProperties') -contains $property.Name) {
            continue
        }
        $parts += ('{0}={1}' -f $property.Name, (Format-ProbePropertyValue -Value $property.Value))
    }
    if ($parts.Count -eq 0) {
        return '<no properties>'
    }
    return ($parts -join '; ')
}

function Invoke-ProbeGet {
    param(
        [Parameter(Mandatory = $true)]
        $Instance,

        [Parameter(Mandatory = $true)]
        [string]$MethodName,

        [Parameter(Mandatory = $true)]
        [uint32]$Selector
    )

    $u32Message = $null
    try {
        return Invoke-CimMethod -InputObject $Instance -MethodName $MethodName -Arguments @{ gmInput = [uint32]$Selector } -ErrorAction Stop
    } catch {
        $u32Message = $_.Exception.Message
    }
    try {
        return Invoke-CimMethod -InputObject $Instance -MethodName $MethodName -Arguments @{ gmInput = [int32]$Selector } -ErrorAction Stop
    } catch {
        throw ('uint32 failed ({0}); int32 failed ({1})' -f $u32Message, $_.Exception.Message)
    }
}

$exitCode = 0

Write-Report '=== Acer ACPI-WMI read-only probe ==='
Write-Report ('Date: {0}' -f (Get-Date).ToString('o'))
Write-Report ''

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
$isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

Write-Report ('Elevated: {0}' -f $isAdmin)
Write-Report ''

if (-not $isAdmin) {
    Write-Report 'ERROR: run this from an elevated PowerShell window; root\WMI ACPI instances deny medium-integrity callers.'
    $exitCode = 1
} else {
    try {
        $computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $bios = Get-CimInstance -ClassName Win32_BIOS -ErrorAction Stop
        $os = Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction Stop
        Write-Report '--- Machine ---'
        Write-Report ('Manufacturer: {0}' -f $computer.Manufacturer)
        Write-Report ('Model: {0}' -f $computer.Model)
        Write-Report ('BIOS: {0} {1}' -f $bios.Manufacturer, $bios.SMBIOSBIOSVersion)
        Write-Report ('OS: {0}' -f $os.Caption)
        Write-Report ''
    } catch {
        Write-Report ('ERROR reading machine identity: {0}' -f $_.Exception.Message)
    }

    Write-Report '--- Acer WMI classes (root\WMI) ---'
    $acerClasses = @(Get-CimClass -Namespace 'root\WMI' -ClassName 'Acer*' -ErrorAction SilentlyContinue)
    if ($acerClasses.Count -eq 0) {
        Write-Report '  (none)'
        Write-Report 'ERROR: no Acer WMI classes found; this firmware does not expose the gaming interface.'
        $exitCode = 2
    } else {
        foreach ($acerClass in $acerClasses) {
            Write-Report ('  {0}' -f $acerClass.CimClassName)
        }
    }

    if ($exitCode -eq 0) {
        $gamingClass = Get-CimClass -Namespace 'root\WMI' -ClassName 'AcerGamingFunction' -ErrorAction SilentlyContinue
        if (-not $gamingClass) {
            Write-Report 'ERROR: AcerGamingFunction is not available.'
            $exitCode = 2
        } else {
            Write-Report ''
            Write-Report '--- AcerGamingFunction metadata ---'
            $guid = ($gamingClass.CimClassQualifiers | Where-Object { $_.Name -eq 'guid' }).Value
            $description = ($gamingClass.CimClassQualifiers | Where-Object { $_.Name -eq 'Description' }).Value
            Write-Report ('GUID: {0}' -f $guid)
            Write-Report ('Description: {0}' -f $description)
            Write-Report 'Methods:'
            foreach ($method in $gamingClass.CimClassMethods) {
                $parameters = @()
                foreach ($parameter in $method.Parameters) {
                    $parameters += ('{0}:{1}' -f $parameter.Name, $parameter.CimType)
                }
                Write-Report ('  {0}({1})' -f $method.Name, ($parameters -join ', '))
            }

            $instances = @()
            try {
                $instances = @(Get-CimInstance -Namespace 'root\WMI' -ClassName 'AcerGamingFunction' -ErrorAction Stop)
            } catch {
                Write-Report ''
                Write-Report ('ERROR enumerating AcerGamingFunction instances: {0}' -f $_.Exception.Message)
                $exitCode = 3
            }

            if ($instances.Count -eq 0) {
                Write-Report ''
                Write-Report 'ERROR: no AcerGamingFunction instance was returned.'
                if ($exitCode -eq 0) {
                    $exitCode = 3
                }
            } else {
                Write-Report ''
                Write-Report '--- AcerGamingFunction instances ---'
                foreach ($instanceItem in $instances) {
                    Write-Report ('  {0} (Active={1})' -f $instanceItem.InstanceName, $instanceItem.Active)
                }

                $instance = $instances[0]
                $selectorMethods = @(
                    'GetGamingProfile',
                    'GetGamingLED',
                    'GetGamingSysInfo',
                    'GetGamingRgbKb',
                    'GetGamingProfileSetting',
                    'GetGamingLEDBehavior',
                    'GetGamingLEDColor',
                    'GetGamingFanBehavior',
                    'GetGamingFanSpeed',
                    'GetGamingMiscSetting'
                )

                foreach ($methodName in $selectorMethods) {
                    Write-Report ''
                    Write-Report ('--- {0} (selectors 0..{1}) ---' -f $methodName, $MaxSelector)
                    for ($selector = 0; $selector -le $MaxSelector; $selector++) {
                        try {
                            $result = Invoke-ProbeGet -Instance $instance -MethodName $methodName -Selector ([uint32]$selector)
                            Write-Report ('  [{0,3}] {1}' -f $selector, (Format-ProbeResult -Result $result))
                        } catch {
                            Write-Report ('  [{0,3}] ERROR: {1}' -f $selector, $_.Exception.Message)
                        }
                    }
                }

                $knownSelectors = @(
                    @{ MethodName = 'GetGamingSysInfo'; Selector = 0x0101; Label = 'CPU temperature' },
                    @{ MethodName = 'GetGamingSysInfo'; Selector = 0x0201; Label = 'CPU fan RPM' },
                    @{ MethodName = 'GetGamingSysInfo'; Selector = 0x0301; Label = 'System temperature' },
                    @{ MethodName = 'GetGamingSysInfo'; Selector = 0x0601; Label = 'GPU fan RPM' },
                    @{ MethodName = 'GetGamingSysInfo'; Selector = 0x0A01; Label = 'GPU temperature' },
                    @{ MethodName = 'GetGamingFanBehavior'; Selector = 0x0009; Label = 'CPU+GPU fan mode' },
                    @{ MethodName = 'GetGamingFanBehavior'; Selector = 0x0001; Label = 'CPU fan mode' },
                    @{ MethodName = 'GetGamingFanBehavior'; Selector = 0x0008; Label = 'GPU fan mode' },
                    @{ MethodName = 'GetGamingFanSpeed'; Selector = 0x0001; Label = 'CPU fan percent' },
                    @{ MethodName = 'GetGamingFanSpeed'; Selector = 0x0004; Label = 'GPU fan percent' },
                    @{ MethodName = 'GetGamingMiscSetting'; Selector = 0x000B; Label = 'Operation mode' },
                    @{ MethodName = 'GetGamingMiscSetting'; Selector = 0x000A; Label = 'WMIGetFunction(10) candidate' },
                    @{ MethodName = 'GetGamingMiscSetting'; Selector = 0x0108; Label = 'WMIGetFunction(264) candidate' },
                    @{ MethodName = 'GetGamingMiscSetting'; Selector = 0x0207; Label = 'CoolBoost candidate (WMIGetFunction 519)' },
                    @{ MethodName = 'GetGamingProfileSetting'; Selector = 0x000A; Label = 'WMIGetFunction(10) candidate' },
                    @{ MethodName = 'GetGamingProfileSetting'; Selector = 0x0108; Label = 'WMIGetFunction(264) candidate' },
                    @{ MethodName = 'GetGamingProfileSetting'; Selector = 0x0207; Label = 'CoolBoost candidate (WMIGetFunction 519)' },
                    @{ MethodName = 'GetGamingProfile'; Selector = 0x000A; Label = 'WMIGetFunction(10) candidate' },
                    @{ MethodName = 'GetGamingProfile'; Selector = 0x0108; Label = 'WMIGetFunction(264) candidate' },
                    @{ MethodName = 'GetGamingProfile'; Selector = 0x0207; Label = 'CoolBoost candidate (WMIGetFunction 519)' },
                    @{ MethodName = 'GetGamingSysInfo'; Selector = 0x000A; Label = 'WMIGetFunction(10) candidate' },
                    @{ MethodName = 'GetGamingSysInfo'; Selector = 0x0108; Label = 'WMIGetFunction(264) candidate' },
                    @{ MethodName = 'GetGamingSysInfo'; Selector = 0x0207; Label = 'CoolBoost candidate (WMIGetFunction 519)' }
                )
                Write-Report ''
                Write-Report '--- Known and candidate selectors ---'
                foreach ($known in $knownSelectors) {
                    try {
                        $result = Invoke-ProbeGet -Instance $instance -MethodName $known.MethodName -Selector ([uint32]$known.Selector)
                        Write-Report ('  {0} {1}(0x{1:X}) [{2}] -> {3}' -f $known.MethodName, $known.Selector, $known.Label, (Format-ProbeResult -Result $result))
                    } catch {
                        Write-Report ('  {0} {1}(0x{1:X}) [{2}] -> ERROR: {3}' -f $known.MethodName, $known.Selector, $known.Label, $_.Exception.Message)
                    }
                }

                $noInputMethods = @('GetGamingFanTable', 'GetGamingKBBacklight', 'GetCPUOverclockingProfile')
                foreach ($methodName in $noInputMethods) {
                    Write-Report ''
                    Write-Report ('--- {0} (no gmInput) ---' -f $methodName)
                    try {
                        $result = Invoke-CimMethod -InputObject $instance -MethodName $methodName -ErrorAction Stop
                        Write-Report ('  {0}' -f (Format-ProbeResult -Result $result))
                    } catch {
                        Write-Report ('  ERROR: {0}' -f $_.Exception.Message)
                    }
                }
            }
        }
    }

    Write-Report ''
    Write-Report '--- NitroSense registry state ---'
    $fanKey = 'HKLM:\SOFTWARE\OEM\NitroSense\FanControl'
    if (Test-Path -Path $fanKey) {
        $key = Get-Item -Path $fanKey
        foreach ($valueName in $key.GetValueNames()) {
            Write-Report ('  {0} = {1}' -f $valueName, $key.GetValue($valueName))
        }
    } else {
        Write-Report '  (FanControl key not present)'
    }

    Write-Report ''
    Write-Report 'Done. No Set* method was called.'
}

if ($OutFile) {
    try {
        $outputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutFile)
        [IO.File]::WriteAllLines($outputPath, $script:ReportLines.ToArray(), (New-Object System.Text.UTF8Encoding($false)))
        Write-Output ('Report written to {0}' -f $outputPath)
    } catch {
        [Console]::Error.WriteLine(('Failed to write report to {0}: {1}' -f $OutFile, $_.Exception.Message))
        $exitCode = 1
    }
}

exit $exitCode
