using System.Text.Json.Serialization;

namespace BattCtl.App.Services;

public sealed class Snapshot
{
    [JsonPropertyName("schema")]
    public int? Schema { get; set; }

    [JsonPropertyName("limitOn")]
    public bool? LimitOn { get; set; }

    [JsonPropertyName("desired")]
    public bool? Desired { get; set; }

    [JsonPropertyName("supported")]
    public bool? Supported { get; set; }

    [JsonPropertyName("battery")]
    public BatteryInfo? Battery { get; set; }

    [JsonPropertyName("calibration")]
    public CalibrationInfo? Calibration { get; set; }

    [JsonPropertyName("gpu")]
    public GpuInfo? Gpu { get; set; }

    [JsonPropertyName("gaming")]
    public GamingInfo? Gaming { get; set; }

    [JsonPropertyName("disks")]
    public List<DiskInfo>? Disks { get; set; }

    [JsonPropertyName("restoreLog")]
    public List<RestoreLogEntry>? RestoreLog { get; set; }

    [JsonPropertyName("installedAt")]
    public string? InstalledAt { get; set; }
}

public sealed class DiskInfo
{
    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("firmware")]
    public string? Firmware { get; set; }

    // Legacy name used by current worker; keep reading either "serial" or masked.
    [JsonPropertyName("serial")]
    public string? Serial { get; set; }

    [JsonPropertyName("serialMasked")]
    public string? SerialMasked { get; set; }

    [JsonPropertyName("sizeGb")]
    public double? SizeGb { get; set; }

    [JsonPropertyName("sizeBytes")]
    public long? SizeBytes { get; set; }

    [JsonPropertyName("healthPercent")]
    public int? HealthPercent { get; set; }

    [JsonPropertyName("totalBytes")]
    public long? TotalBytes { get; set; }

    [JsonPropertyName("freeBytes")]
    public long? FreeBytes { get; set; }

    [JsonPropertyName("usagePercent")]
    public int? UsagePercent { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("health")]
    public string? Health { get; set; }

    [JsonPropertyName("temperatureC")]
    public double? TemperatureC { get; set; }

    [JsonPropertyName("powerOnHours")]
    public long? PowerOnHours { get; set; }

    [JsonPropertyName("interfaceType")]
    public string? InterfaceType { get; set; }

    [JsonPropertyName("mediaType")]
    public string? MediaType { get; set; }

    [JsonPropertyName("healthReason")]
    public string? HealthReason { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    // Normalized view for the UI: status, masked serial, sizeGb derived.
    public string? EffectiveStatus => string.IsNullOrWhiteSpace(Status) ? Health : Status;
    public int? EffectiveHealthPercent => HealthPercent ?? (EffectiveStatus switch
    {
        "good" => 100,
        "warning" => 70,
        "bad" => 20,
        _ => (int?)null
    });
    public int? EffectiveUsagePercent => UsagePercent;
    public string? EffectiveSerial => SerialMasked ?? Serial;
    public double? EffectiveSizeGb
    {
        get
        {
            if (SizeGb is not null)
            {
                return SizeGb;
            }

            if (SizeBytes is long bytes and > 0)
            {
                return bytes / (1024.0 * 1024 * 1024);
            }

            return null;
        }
    }

    public string? EffectiveHealthReason => HealthReason ?? Reason;
}

public sealed class BatteryInfo
{
    [JsonPropertyName("present")]
    public bool? Present { get; set; }

    [JsonPropertyName("percent")]
    public int? Percent { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("powerOnline")]
    public bool? PowerOnline { get; set; }

    [JsonPropertyName("designCapacityMWh")]
    public int? DesignCapacityMWh { get; set; }

    [JsonPropertyName("fullChargeCapacityMWh")]
    public int? FullChargeCapacityMWh { get; set; }

    [JsonPropertyName("wearPercent")]
    public double? WearPercent { get; set; }

    [JsonPropertyName("cycleCount")]
    public int? CycleCount { get; set; }

    [JsonPropertyName("voltageMv")]
    public int? VoltageMv { get; set; }

    [JsonPropertyName("rateMw")]
    public int? RateMw { get; set; }

    [JsonPropertyName("remainingCapacityMWh")]
    public int? RemainingCapacityMWh { get; set; }

    [JsonPropertyName("estimatedMinutes")]
    public int? EstimatedMinutes { get; set; }
}

// Mirrors the worker's "calibration" snapshot object. Null means unknown for
// every field: an unreadable provider must never be read as "unsupported" or
// "off", so nothing here coerces to false.
public sealed class CalibrationInfo
{
    [JsonPropertyName("supported")]
    public bool? Supported { get; set; }

    [JsonPropertyName("on")]
    public bool? On { get; set; }

    [JsonPropertyName("startedAt")]
    public string? StartedAt { get; set; }
}

public sealed class GpuInfo
{
    [JsonPropertyName("present")]
    public bool? Present { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }

    [JsonPropertyName("instanceId")]
    public string? InstanceId { get; set; }

    [JsonPropertyName("drivingDisplay")]
    public bool? DrivingDisplay { get; set; }

    [JsonPropertyName("problemCode")]
    public int? ProblemCode { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

// Mirrors the worker's "gaming" snapshot object (NitroSense bridge: power
// mode, fan control, temperatures). Null means unknown for every field; an
// unreadable firmware interface must never be read as "off" or "0", so
// nothing here coerces to a default.
public sealed class GamingInfo
{
    [JsonPropertyName("present")]
    public bool? Present { get; set; }

    [JsonPropertyName("powerMode")]
    public string? PowerMode { get; set; }

    // Per-context saved preferences (schema 6): what the user picked for
    // the charger (AC) and for unplugged operation (DC). Null means the
    // preference was never set for that context. The percents are only
    // present when that context's saved fan mode is custom.
    [JsonPropertyName("desiredAcMode")]
    public string? DesiredAcMode { get; set; }

    [JsonPropertyName("desiredDcMode")]
    public string? DesiredDcMode { get; set; }

    [JsonPropertyName("desiredAcFan")]
    public string? DesiredAcFan { get; set; }

    [JsonPropertyName("desiredDcFan")]
    public string? DesiredDcFan { get; set; }

    [JsonPropertyName("desiredAcFanCpu")]
    public int? DesiredAcFanCpu { get; set; }

    [JsonPropertyName("desiredAcFanGpu")]
    public int? DesiredAcFanGpu { get; set; }

    [JsonPropertyName("desiredDcFanCpu")]
    public int? DesiredDcFanCpu { get; set; }

    [JsonPropertyName("desiredDcFanGpu")]
    public int? DesiredDcFanGpu { get; set; }

    // The context the machine is in right now: "ac" on the charger, "dc"
    // on battery, null when the worker did not report one.
    [JsonPropertyName("powerContext")]
    public string? PowerContext { get; set; }

    [JsonPropertyName("batteryBoost")]
    public bool? BatteryBoost { get; set; }

    [JsonPropertyName("cpuTempC")]
    public int? CpuTempC { get; set; }

    [JsonPropertyName("gpuTempC")]
    public int? GpuTempC { get; set; }

    [JsonPropertyName("systemTempC")]
    public int? SystemTempC { get; set; }

    [JsonPropertyName("cpuFanRpm")]
    public int? CpuFanRpm { get; set; }

    [JsonPropertyName("gpuFanRpm")]
    public int? GpuFanRpm { get; set; }

    [JsonPropertyName("cpuFanMode")]
    public string? CpuFanMode { get; set; }

    [JsonPropertyName("gpuFanMode")]
    public string? GpuFanMode { get; set; }

    [JsonPropertyName("cpuFanPercent")]
    public int? CpuFanPercent { get; set; }

    [JsonPropertyName("gpuFanPercent")]
    public int? GpuFanPercent { get; set; }

    [JsonPropertyName("coolBoost")]
    public bool? CoolBoost { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public sealed class RestoreLogEntry
{
    [JsonPropertyName("at")]
    public string? At { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }
}
