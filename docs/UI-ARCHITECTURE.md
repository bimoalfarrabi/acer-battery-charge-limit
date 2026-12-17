# Acer Battery UI — architecture contract

Replacement front end for Acer Care Center's battery panel, which hangs on
"still initializing". The UI never touches WMI directly: the WMI provider is
only visible to an elevated caller, so every firmware read and write goes
through the existing `BattCtl` SYSTEM scheduled task.

Battery telemetry is the exception: `Windows.System.Power`,
`Windows.Devices.Power`, and `GetSystemPowerStatus` are readable from a medium
IL process, so the app reads them itself and the worker is left with the
firmware state and the few fields only SYSTEM can see.

```
BattCtl.App (WinUI 3, medium IL)
        |  reads directly: PowerManager, Battery.GetReport(), GetSystemPowerStatus
        |  reads directly: history\battery-*.jsonl  (history tier)
        |  writes request.txt, triggers schtasks, polls result.txt  (worker tier only)
        v
C:\ProgramData\battctl\mailbox\   <-- nonce-scoped mailbox
        ^
        |  battctl-worker.ps1 runs as NT AUTHORITY\SYSTEM
        v
root\WMI:BatteryControl + root\WMI:Battery* telemetry
```

The CLI (`battctl.ps1` / `battctl.cmd`) stays byte-compatible. The UI adds the
`snapshot`, `gpu:*` and `gaming:*` worker commands and does not change any
existing one. The
history sampler adds a direct-mode `sample` command; it is never part of the
mailbox. The gaming power-context apply adds a direct-mode `gamingapply`
command; it is never part of the mailbox either.

## Mailbox protocol (v2, backward compatible)

`request.txt` — UTF-8, no BOM, single line:

```
<nonce>|<command>
```

`nonce` matches `^[0-9A-Za-z]{4,64}$`. `command` is one of
`status`, `on`, `off`, `toggle`, `restore`, `snapshot`,
`gpu:status`, `gpu:on`, `gpu:off`, `calibration:on`, `calibration:off`,
`calibration:status`,
`gaming:status`, `gaming:mode:quiet`, `gaming:mode:default`,
`gaming:mode:extreme`, `gaming:fan:auto`, `gaming:fan:max`,
`gaming:fan:custom:<cpuPercent>:<gpuPercent>` (each percent an integer
20..100; the CLI accepts the same single-token form and the worker
re-validates it), plus the per-power-context forms
`gaming:mode:<ac|dc>:<quiet|default|extreme>`,
`gaming:fan:<ac|dc>:auto|max` and
`gaming:fan:<ac|dc>:custom:<cpuPercent>:<gpuPercent>` (see "Gaming power
contexts" below), plus the app-only management commands
`task:enable:<name>`, `task:disable:<name>`, `service:auto:<id>` and
`service:manual:<id>` (below).

`calibration:on` is worker-only: the CLI does not expose it, only the app sends
it (via `battctl-worker.ps1` semantics through the mailbox). The CLI exposes
`calibration:status` and `calibration:off`.

`task:*` and `service:*` are app-only: the CLI (`battctl.ps1`) never exposes
them. The worker accepts them only from the nonce mailbox and dispatches them
before the `BatteryControl` lookup, so they can never reach charge-limit code.
The parser keeps the raw case for these commands — the task names are exact
(`BattCtl`, `BattCtlHistory`, `BattCtlResume`; the hidden `BattCtlRecovery` is
never a mutation target) and the Base64URL service-name field is
case-sensitive.

`result.txt` — UTF-8, no BOM, line-oriented:

```
<nonce>|<exitcode>
<payload line 1>
<payload line 2>
...
```

Exit codes are unchanged from v1:

| code | meaning |
|------|---------|
| 0 | success |
| 1 | WMI / provider failure |
| 2 | `BatteryControl` instance absent (firmware has no charge limit); no NVIDIA dGPU found (`gpu:*`); no `AcerGamingFunction` instance (`gaming:*`) |
| 3 | front end timed out waiting for the task |
| 4 | bad request / mailbox or task missing |
| 5 | refused by a safety guard (`gpu:off` while the GPU drives a display, or with no other live adapter; a manual `gaming:mode:*` / `gaming:fan:*` write to the **active** power context while AC is not connected or a readable battery percent is below 40. Saving a preference for the inactive context never refuses; see "Gaming power contexts") |
| 6 | refused by a calibration guard: a confirmed-active cycle, calibration not supported, or a refused precondition (AC offline, battery absent). An unknown/unreadable control state is not exit 6 — it is exit 1 |
| 7 | management refused: the named task or service is unknown, denied, protected, unsupported, or its recovery precondition is missing. No write was attempted |

### Management commands (task:\*, service:\*)

The Services & Startup page mutates BattCtl scheduled tasks and service start
types only through the SYSTEM worker; the app never touches task or service
configuration itself. The mailbox envelope is unchanged and every response is
nonce-scoped as usual.

Task commands use exact task names, accepted only for `BattCtl`,
`BattCtlHistory` and `BattCtlResume`:

```
task:enable:<name>            e.g. task:enable:BattCtlHistory
task:disable:<name>
```

Service commands encode the exact service name (never a display name, path or
wildcard) as unpadded Base64URL of its UTF-8 bytes:

```
service:auto:<base64url-service-name>      e.g. service:auto:QUNDSHZj
service:manual:<base64url-service-name>    e.g. service:manual:YnJhdmU
```

A malformed Base64URL field is exit 4. The worker re-encodes the policy
independently of the UI: unknown, deny-listed, launch-protected, Microsoft,
unknown-publisher, per-user, driver, and non-Automatic/Manual services are
refused with exit 7 and no write. Disabling `BattCtl` is refused unless the
hidden `BattCtlRecovery` task exists and is enabled; re-enabling a disabled
`BattCtl` is sent to `BattCtlRecovery` (a disabled task cannot run to process
its own enable command), whose `-Action recovery` mode consumes the mailbox,
accepts only the exact command `task:enable:BattCtl`, and emits the normal
nonce-tagged response.

Payload lines. A successful task mutation emits exactly one line:

```
TASK|<task-name>|<enabled>|<scheduler-state>
```

`<enabled>` is `1` or `0`; `<scheduler-state>` is `Unknown`, `Disabled`,
`Queued`, `Ready` or `Running`.

A successful service mutation emits exactly one line:

```
SERVICE|<base64url-service-name>|<start-type>|<service-state>
```

`<start-type>` is `Automatic` or `Manual`; `<service-state>` is `Running`,
`Stopped`, `StartPending`, `StopPending`, `ContinuePending`, `PausePending`,
`Paused` or `Unknown`. Only the StartType changes: `DelayedAutoStart`,
`ImagePath`, the running state, and everything else are left untouched, and a
failed write or read-back mismatch rolls the original StartType back.

A refusal emits exactly one line:

```
REFUSED|<kind>|<base64url-id>|<reason-code>|<human-message>
```

`<kind>` is `task` or `service`; `<base64url-id>` is the task name or service
name encoded as Base64URL UTF-8; `<reason-code>` is one of `unknown`,
`denied`, `protected`, `unsupported`, `recovery-missing` or `self-disable`.

A failure emits one line beginning with `ERROR|`:

```
ERROR|<phase>|<human-message>
```

`<phase>` is `read`, `write`, `verify` or `rollback`. No PowerShell stack
trace ever reaches the mailbox payload.

### `snapshot` payload

For `snapshot` the payload is exactly one line containing a single JSON object.
The UI parses line 2 and ignores the rest. Shape:

```json
{
  "schema": 6,
  "limitOn": true,
  "desired": true,
  "supported": true,
  "calibration": { "supported": true, "on": false, "startedAt": null },
  "battery": {
    "present": true,
    "percent": 80,
    "state": "NotCharging",
    "powerOnline": true,
    "designCapacityMWh": 57000,
    "fullChargeCapacityMWh": 48900,
    "wearPercent": 14.2,
    "cycleCount": 132,
    "voltageMv": 16800,
    "rateMw": 0,
    "remainingCapacityMWh": 39120,
    "estimatedMinutes": null
  },
  "gpu": {
    "present": true,
    "name": "NVIDIA GeForce RTX 3060 Laptop GPU",
    "enabled": true,
    "instanceId": "PCI\\VEN_10DE&DEV_2520&SUBSYS_153A1025&REV_A1\\4&27C18CFB&0&0008",
    "drivingDisplay": false,
    "problemCode": 0,
    "error": null
  },
  "gaming": {
    "present": true,
    "powerMode": "default",
    "batteryBoost": true,
    "cpuTempC": 57,
    "gpuTempC": 42,
    "systemTempC": 54,
    "cpuFanRpm": 2205,
    "gpuFanRpm": 2564,
    "cpuFanMode": "auto",
    "gpuFanMode": "auto",
    "cpuFanPercent": 50,
    "gpuFanPercent": 50,
    "coolBoost": null,
    "desiredAcMode": null,
    "desiredDcMode": null,
    "desiredAcFan": null,
    "desiredDcFan": null,
    "desiredAcFanCpu": null,
    "desiredAcFanGpu": null,
    "desiredDcFanCpu": null,
    "desiredDcFanGpu": null,
    "powerContext": "ac",
    "error": null
  },
  "restoreLog": [
    { "at": "2026-10-30T07:03:06", "message": "restored desired state: ON  (charge limited to 80%)" }
  ],
  "installedAt": "2026-10-16T08:40:00"
}
```

The `gpu` object is always present with all seven keys; `null` means unknown.
It is populated independently of `BatteryControl`, so it carries real data even
in the degraded (`supported: false`, exit 2) snapshot: GPU state comes from PnP
and `Win32_VideoController`, not from the Acer provider.

`gpu:status` / `gpu:on` / `gpu:off` enable or disable the dedicated GPU
(`PCI\VEN_10DE&DEV_*`, Display class) with `Enable-PnpDevice` /
`Disable-PnpDevice`. Windows persists the PnP state across reboots, so there is
**no GPU restore at boot and no desired-state file for the GPU**: a blind
boot-time disable is the one scenario that can leave the user with no screen,
and the charge-limit restore must never gain that failure mode. `gpu:off` is
refused (exit 5) when the NVIDIA adapter is driving a display or when no other
adapter is; `gpu:on` never refuses.

### Gaming (`AcerGamingFunction`, schema 5; power contexts since schema 6)

The `gaming` object is additive since schema 5; old apps ignore it and new
apps tolerate its absence. All 14 firmware keys are always present, plus the
nine schema-6 keys listed under "Gaming power contexts" below; `null` means
unknown and is never coerced to `false` or `0`:

- `present` is `false` only when the `root\WMI:AcerGamingFunction` instance
  itself is absent or unreachable. A failed individual read leaves its own
  field `null` and the rest populated; `error` carries the failure text when
  the gaming read as a whole could not be built. The UI distinguishes
  `present: false` from an `error` string.
- `powerMode` comes from `GetGamingMiscSetting(0x0B)`, byte 1 mapped
  `0`→`quiet`, `1`→`default`, `4`→`extreme`; any other byte (including the
  firmware enum's 2 Render / 3 Edit / 5 Turbo, which this model does not
  expose) is `null`.
- `batteryBoost` is bit 40 of the raw `GetGamingSysInfo(2)` word (`1` = on);
  `null` when the read fails or its status byte is nonzero. There is no
  `GetGamingBatteryBoost` method.
- Temperatures and fan RPMs come from `GetGamingSysInfo` selectors
  `0x0101` (CPU temp °C), `0x0201` (CPU fan RPM), `0x0301` (system temp °C),
  `0x0601` (GPU fan RPM) and `0x0A01` (GPU temp °C), decoded as
  `(word >> 8) & 0xFFFF` with status `word & 0xFF` (0 = ok).
- `cpuFanMode` / `gpuFanMode` come from `GetGamingFanBehavior(9)` (CPU bits
  `>>8 & 0x3`, GPU bits `>>14 & 0x3`): `1`→`auto`, `2`→`turbo`, `3`→`custom`.
- `cpuFanPercent` / `gpuFanPercent` come from `GetGamingFanSpeed(1)` /
  `GetGamingFanSpeed(4)`, same packed-word decoding.
- `coolBoost` comes from `GetGamingMiscSetting(0x207)`, byte 1 only when it
  is 0 or 1; the probe read `0xFF` there, so it stays `null` (unknown) until
  a clean value appears. No CoolBoost write exists in this lane.
- `GetGamingProfile(0)` is undecided and never used for writes.

Gaming commands never touch `BatteryControl` and dispatch before its lookup,
so they work (exit 2 when the gaming instance is absent) even in the degraded
provider path; the snapshot likewise reads `gaming` independently, so a
degraded snapshot still carries a real `gaming` object. Every gaming read
and write holds the `Global\battctl-firmware` mutex
(`Invoke-FirmwareLocked`), so it can never interleave with a
`BatteryControl` read-modify-write.

Writes always re-read: the worker writes, waits, then reads the same value
back and verifies it. A mismatch is exit 1 with the actual firmware state in
the message — success is never claimed on an unverified write.

- `gaming:status` — one gaming snapshot, printed as a single line.
- `gaming:mode:quiet|default|extreme` — `SetGamingMiscSetting((mode << 8) |
  0x0B)`, then read-back of `GetGamingMiscSetting(0x0B)` must match.
- `gaming:fan:auto` / `gaming:fan:max` — `SetGamingFanBehavior(9 |
  (cpuMode << 16) | (gpuMode << 22))` for both fans (Auto = 1, Max/Turbo
  = 2), then read-back of `GetGamingFanBehavior(9)` must show both modes.
- `gaming:fan:custom:<cpuPercent>:<gpuPercent>` — each percent an integer in
  20..100 (outside that range is exit 4, before any write). Order:
  `SetGamingFanBehavior` (custom/custom), then `SetGamingFanSpeed` for CPU
  (`(percent << 8) | 1`) and GPU (`(percent << 8) | 4`), then read-back of
  both behavior and speeds. On a partial failure the worker reports exactly
  what was verified and leaves the firmware as it stands — it does **not**
  silently roll back (only in the failure message it states that no rollback
  was attempted); the next explicit command is the recovery path.

Safety guard (manual gaming writes to the **active** power context only,
before any `Set*` call): AC must be connected and, when a percent is
readable, the battery must be at 40% or more — otherwise exit 5 with a `REFUSED: ...` message naming the missing
condition. The guard reads `Get-BatteryTelemetry` (the same source as the
snapshot); an unknown `powerOnline` refuses, an unknown percent does not.
Gaming exit codes: 0 ok | 1 provider/WMI failure or read-back mismatch |
2 `AcerGamingFunction` absent | 4 bad request (unknown mode, percent
outside 20..100) | 5 refused by the power guard (manual writes to the
active context only; saving an inactive-context preference and the
automatic `gamingapply` path are never refused by it).

#### Gaming power contexts (AC/DC, schema 6)

Mode and fan each have a saved preference **per power context** (charger
`ac` vs battery `dc`), applied automatically when the power source
changes. Preferences live in `C:\ProgramData\battctl`, one UTF-8-no-BOM
value per file, written by the worker only (same shape as `desired.txt`):

```
gaming-mode-ac.txt   gaming-mode-dc.txt   quiet | default | extreme
gaming-fan-ac.txt    gaming-fan-dc.txt    auto | max | custom:<cpu>:<gpu>
```

An absent, empty or invalid file reads as "no preference" (`null` in the
snapshot); it is never guessed. Custom percents are validated to 20..100
when a preference is written, and again when a file is read.

Addressing. A context-less command (`gaming:mode:quiet`, `gaming:fan:auto`,
`gaming:fan:custom:50:60`) targets the **active** context: it applies now
under the power guard above and, once the write verifies, saves the value
as that context's preference. An explicit-context command
(`gaming:mode:dc:quiet`, `gaming:fan:ac:custom:50:60`, ...) behaves the
same when its context is the active one; when it is **not**, it only saves
the file and exits `0` with a "saved for when on battery/charger; not
applied now" message. Save-only never consults the instance check or the
power guard — saving a DC preference while on AC (or below 40%) is the
normal case. Exit codes are unchanged: `0` ok (including saved-only) |
`1` provider failure or read-back mismatch (nothing is saved) |
`2` `AcerGamingFunction` absent (only when applying now) | `4` bad request
(unknown mode, or a custom percent outside 20..100 — before any write or
save) | `5` power-guard refusal (only a manual write to the active
context). `gaming:status`'s line additionally carries `powerContext=`
(`ac`/`dc`/empty) and the saved `desiredAcMode=` / `desiredDcMode=` /
`desiredFans=` values.

Snapshot (schema 6). The 14 firmware keys keep their schema-5 meaning —
current firmware values, never preferences. Nine keys are added, all
`null` when unknown or unset: `desiredAcMode` / `desiredDcMode`
(`quiet`|`default`|`extreme`), `desiredAcFan` / `desiredDcFan`
(`auto`|`max`|`custom`), `desiredAcFanCpu` / `desiredAcFanGpu` /
`desiredDcFanCpu` / `desiredDcFanGpu` (int, only when that context's fan
is `custom`), and `powerContext` (`ac`|`dc` from
`Get-BatteryTelemetry.powerOnline`, `null` when the power state is
unknown). Pre-policy snapshots simply lack the keys; old apps ignore them.

Automatic apply (`gamingapply`). Direct mode only
(`battctl-worker.ps1 -Action gamingapply`), never the mailbox. It reads
the active context from `powerOnline` (`null` context is an exit-0 no-op —
unknown never guesses), loads that context's saved mode+fan, and compares
it with a firmware read-back under the firmware lock, writing only what
differs (mode via `SetGamingMiscSetting`, fan via behavior and, for
custom, speeds) with the usual read-back verify. No saved preference or
no `AcerGamingFunction` instance is an exit-0 no-op, so the task never
errors a machine without the feature. The AC/40% guard does **not** apply
here — the DC preference exists to be applied unplugged, at any percent —
but verify still applies: a mismatch is exit `1` naming the actual
firmware state, with no silent rollback (same as a manual custom fan
write). The `BattCtlPower` SYSTEM task (registered by
`battctl-install.ps1`, removed by `installer/unprovision.ps1`; the
preference files survive a default uninstall with the rest of
`C:\ProgramData\battctl`) runs it every minute — `AllowStartIfOnBatteries`
+ `DontStopIfGoingOnBatteries`, 60 s cap, `IgnoreNew`, `StartWhenAvailable`.
Trade-off, stated plainly: an unverified event trigger was rejected in
favour of this 1-minute poll, so a plug/unplug takes effect within about
a minute; the poll is cheap because `gamingapply` writes only on a real
difference. The boot/resume `restore` path (below) also covers the
power-on case immediately.

Boot/resume. `-Action restore` first restores the charge limit exactly
as before (same exits), then applies the active context's gaming
preference with the same no-guard `gamingapply` semantics. A gaming
failure is logged to `restore.log` and appended to the restore message
but **never** changes the exit code — the resume task stays green on the
charge-limit restore alone. With no saved `desired.txt` there is nothing
to restore, and the gaming apply still runs and governs the exit code
(exit `0` when there is no preference or no gaming interface).

### Calibration

The `calibration` object is additive since schema 4; old apps ignore it and new
apps tolerate its absence.

- Supported payload, control read OK: `supported` is `uFunctionList` bit 2,
  `on` is `uFunctionStatus[1]`, `startedAt` is always `null` in v1 (the
  firmware reports no start time).
- Supported payload, control read failed: `supported: null`, `on: null`.
- Degraded payload (`BatteryControl` missing): `supported: false`, `on: null`,
  `startedAt: null`.
- Every guard must test `on == true`, never `on != false` — `null` means
  unknown and must not read as "off".
- Calibration writes use `uFunctionMask=2` only, so they never touch the
  charge-limit bit. All `BatteryControl` read-modify-write sequences across
  `BattCtl` and `BattCtlResume` are serialized with the
  `Global\battctl-firmware` mutex.
- While calibration is on, the boot/resume
  `restore` skips the health restore and reports success. A restore with an
  unknown control read exits `1`, not success.
- `calibration:off` is one worker operation: clear the bit, verify it is off,
  restore a valid `desired.txt`, verify both bits. It is idempotent so Retry
  recovers a partial health-restore failure; a partial limit restore exits `0`
  with a WARNING.
- When a snapshot shows the cycle ended outside the app (CLI stop, firmware
  timeout, or a resume), the app reconciles its session and may itself send
  the idempotent `calibration:off` so a limit left unrestored converges. The
  worker still owns the restore write; the app never writes the EC.

App lifecycle while calibration runs: the Health card asks for an inline
confirmation and then shows the inferred phase (charging / discharging /
recharging) with no ETA, completion, or capacity claims; the confirmation
also re-reads the active power plan's AC critical-battery action (read-only,
`PowerPolicy` + `PowerGetActiveScheme`/`PowerReadACValueIndex`) and shows a
warning when it is not "Do nothing" — Windows would otherwise hibernate or
shut down at the critical battery level even on AC, interrupting the
discharge before the recharge; the Dashboard shows
the paused limit; the tray gains Open/Stop entries; live sampling runs at 1 Hz
even while the window is hidden; a `SystemRequired` power request prevents idle
sleep while calibration is active on AC; calibration auto-stops after two
consecutive off-AC readings, but only once a fresh worker snapshot also
confirms `powerOnline == false` before the stop is sent; when the cycle ends
outside the app while it was observed discharging but never reached a claimable
full cycle, the card shows the neutral note "Calibration ended before the
recharge; the saved limit was restored." (a Windows hibernate at the critical
battery level is the typical cause); quit shows a
calibration-aware dialog; and the
in-app updater refuses hard while calibration is active.

### Verified telemetry sources (2026-10-30, Acer Nitro AN515-57, AP18E8M)

Probed live on this machine. These facts override any assumption:

| source | available | values observed |
|--------|-----------|-----------------|
| `root\WMI : BatteryStaticData` | yes | `DesignedCapacity` 57488 mWh, `DeviceName` `AP18E8M`, `SerialNumber` 8737 |
| `root\WMI : BatteryFullChargedCapacity` | yes | `FullChargedCapacity` 47463 mWh |
| `root\WMI : BatteryStatus` | yes | `RemainingCapacity` 37745, `Voltage` 16337 mV, `PowerOnline` True, `Charging` False, `Discharging` False, `Rate` **empty/null** |
| `root\WMI : BatteryCycleCount` | yes | `CycleCount` 44 |
| `root\WMI : BatteryTemperature` | **no instance** | — |
| `root\WMI : BatteryRuntime` | yes but useless | `EstimatedRuntime` 4294967295 (0xFFFFFFFF = unknown sentinel) |
| `root\cimv2 : Win32_Battery` | yes | `EstimatedChargeRemaining` 79, `BatteryStatus` 2, `DesignCapacity`/`FullChargeCapacity` **null** |

Consequences the worker MUST implement:

- **`CycleCount` lives in `root\WMI : BatteryCycleCount`, not in `BatteryStaticData`.** `BatteryStaticData` has no such property; reading it there silently yields null.
- **`Win32_Battery.BatteryStatus` 2 does NOT mean charging.** The enum is:
  `1` discharging, `2` AC connected but not necessarily charging, `3` fully charged,
  `4` low, `5` critical, `6` charging, `7` charging+high, `8` charging+low,
  `9` charging+critical, `10` undefined, `11` partially charged.
  With the 80% limit on and the pack at 79%, the correct state is `2` → `NotCharging`,
  which is exactly what this machine reports. Mapping `2` to `Charging` is a bug.
- **Prefer the root\WMI `Charging` / `Discharging` booleans** for `state`; fall back to the
  `Win32_Battery` enum only when those classes are unavailable.
- **`Rate` is empty while on AC**, so `rateMw` and `estimatedMinutes` are `null` in the
  common case. That is correct, not a failure. Never substitute the `4294967295` sentinel
  from `BatteryRuntime.EstimatedRuntime` — treat any value ≥ 4294967295 as unknown.
- **`percent` — the OS value wins.** `Win32_Battery.EstimatedChargeRemaining` is the
  primary source; compute from `RemainingCapacity / FullChargedCapacity` only when that
  is null or outside 0..100.
  *Why:* on 2026-10-30 the raw ratio was `37745 / 47463 = 79.5251%`, which rounds to
  **80**, while Windows itself reported **79** in the taskbar and Settings. Showing 80
  next to a taskbar that says 79 destroys trust in every other number in the app.
  Consistency with the OS beats arithmetic elegance. Never show a percent that
  disagrees with the Windows taskbar.
- **Do not add a temperature field.** `BatteryTemperature` has no instance on this machine;
  the UI must not depend on it.

Expected snapshot on this machine right now: `limitOn: true`, `desired: true`,
`supported: true`, `calibration.supported: true`, `calibration.on: false`,
`calibration.startedAt: null`, `battery.percent: 79`, `battery.state: "NotCharging"`,
`battery.powerOnline: true`, `designCapacityMWh: 57488`, `fullChargeCapacityMWh: 47463`,
`wearPercent: 17.4`, `cycleCount: 44`, `voltageMv: 16337`, `rateMw: null`,
`estimatedMinutes: null`, `gpu.present: true`, `gpu.enabled: true`,
`gpu.drivingDisplay: false`, `gpu.problemCode: 0`.

### Protocol rules

Rules the worker must honour:

- Every field is always present. Use `null` for genuinely unknown values, never
  omit a key — the UI binds without null checks per field.
- `state` is one of `Charging`, `Discharging`, `NotCharging`, `Unknown`,
  derived from `BatteryStatus.BatteryStatus`.
- `wearPercent` is `(1 - fullCharge / design) * 100`, one decimal, `null` when
  either capacity is 0 or absent.
- `estimatedMinutes` is `null` unless the battery is discharging at a known
  rate.
- `restoreLog` is the last 20 entries, newest last, oldest first.
- If the provider is unreachable, still emit valid JSON with
  `"supported": false`, `"limitOn": null`, `"battery": { "present": false, ... }`
  and exit `2` — the UI shows a "not supported" state rather than a crash.
- Writes (`on`, `off`, `toggle`) additionally refresh `desired.txt` and, for
  `snapshot`, must be side-effect free: `snapshot` never writes the EC.
- GPU writes (`gpu:on`, `gpu:off`) never touch `desired.txt` or the EC. Windows
  persists the PnP device state itself, so there is no GPU desired-state file and
  no boot/resume GPU restore.

### Concurrency

The worker runs under `-MultipleInstances IgnoreNew`. A second `schtasks /run`
while a snapshot is in flight is a no-op, so the front end must tolerate
`result.txt` never appearing and retry after its timeout.

### Three data tiers

Battery telemetry has three tiers with different latencies, and the UI keeps them
apart instead of polling one snapshot for everything.

**Live tier (in-process, `Services/BatteryMonitor.cs`).** Percent, charge state,
AC line, charge rate, remaining/full/design capacity, wear, and time remaining
are read directly by the app through `Windows.System.Power.PowerManager`,
`Windows.Devices.Power.Battery.GetReport()`, and `GetSystemPowerStatus`. No
capability, no package identity, no worker, no scheduled task.

- WinRT events (`RemainingChargePercentChanged`, `BatteryStatusChanged`,
  `PowerSupplyStatusChanged`, `RemainingDischargeTimeChanged`,
  `Battery.ReportUpdated`) give the push edge.
- A 1 Hz sample bounds worst-case staleness; it is sub-microsecond and only
  re-raises when a *displayed* value changed, so a tick that changes nothing
  touches no binding.
- Sampling runs only while the window is visible, not minimized, and a battery
  page (Dashboard or Health) is showing. Settings does not sample. This is the
  live tier only; the History page uses the persisted history tier below.
- A wall-clock vs stopwatch gap on the tick detects resume and forces a
  re-read; no window subclassing or `WM_POWERBROADCAST` is needed.

**Worker tier (SYSTEM, mailbox).** Only what genuinely needs SYSTEM remains:
charge limit state, GPU state, voltage, cycle count, and the restore log.

- No periodic poll. One snapshot on launch, one on resume, one on window
  activation (debounced to 60 s), one on the first Health navigation per
  session when the cache is older than 60 s, and one after every limit/GPU
  command as the reconcile read-back.
- The volatile battery fields the worker still reports are **ignored** once the
  live tier has produced a reading. Field ownership is per-field, not
  last-writer-wins, so a ~1 s stale worker value can never make the percent
  stutter backwards.

Measured on this machine: `BatteryReport` returned `Status=Idle`,
`ChargeRateInMilliwatts=0`, `remaining=45507`, `full=45507`,
`design=57488`; `PowerManager.RemainingDischargeTime` reported
`TimeSpan.MaxValue` while not discharging. `ChargeRateInMilliwatts == 0` while
`Idle` on AC is a real zero, not a missing value; `TimeSpan.MaxValue` is the
unknown sentinel for discharge time; `BatteryFlag` cannot express "not
charging", so the state comes from `BatteryReport.Status`.

**History tier (SYSTEM task, JSONL).** The separate `BattCtlHistory` task runs
`battctl-worker.ps1 -Action sample` every five minutes as `SYSTEM`. It appends one
record per sample to `C:\ProgramData\battctl\history\battery-yyyyMMdd.jsonl`,
keeps 90 days, and never touches the mailbox or `BatteryControl`. The app reads
the files read-only through `Services/HistoryStore.cs`.

- Record schema v1 is separate from snapshot schema 6: `v`, `t` (UTC), `pct`,
  `state`, `ac`, `rateMw`, `remMWh`, `fullMWh`, `designMWh`, `cycleCount`,
  `limitSet`.
- `limitSet` comes from `desired.txt`; it means "the 80% limit was set", not a
  firmware read-back.
- Gaps are real: sleep, shutdown, or a stopped task produce no rows. The chart
  breaks the line instead of interpolating.
- The History page does not use the live tier or `UpdateSampling`; it loads the
  selected range, builds sessions and the summary in `Services/HistoryAnalysis.cs`,
  and draws a custom chart in `Views/HistoryChart.xaml`.
- Full format, retention, and install rules: `docs/BATTERY-HISTORY-SPEC.md`.

### Measured cost (2026-10-30, this machine)

A full mailbox round trip via `battctl.ps1 status` takes **~930 ms** (5 runs:
1145, 912, 932, 926, 931 ms), almost all of it Windows PowerShell 5.1 startup
plus the scheduled-task launch. A `snapshot` will be somewhat slower.

Design consequences — the UI must not treat ~1 s as instant:

- Show the last known worker state immediately on open (persist it to
  `%LOCALAPPDATA%\BattCtl.App\last-snapshot.json`), then reconcile in the
  background. The live tier paints the battery card on the first frame, so
  there is no skeleton to wait through.
- A toggle must be optimistic: flip the switch, show a pending state on the
  control, and reconcile with the authoritative read-back. Never leave the user
  staring at a frozen switch for a second.
- A pending ring belongs on the control that is mid-action, never on the page
  header. Routine reconciliation shows no spinner at all, and no page carries
  an "Updated HH:mm:ss" caption — the values themselves are the freshness
  signal.

## Disk health (schema 7)

Per CrystalDiskInfo reference (~/Koding/CrystalDiskInfo9_9_5Src) — only generic SMART / SPTI / NVMe concepts reused, no C++ code copied.

### Snapshot schema 7
Top-level `disks` array, may be 0-length. Each entry:

```
{
  model: string|null,
  firmware: string|null,
  serial: string|null (masked ****+last4, privacy),
  sizeGb: double|null,
  status: "good"|"warning"|"bad"|"unknown",
  health: "good"|"warning"|"bad"|"unknown" (alias),
  healthPercent: int|null,   // good=100, warning=70, bad=20, unknown=null
  totalBytes: int64|null,    // sum Size of logical partitions on this disk
  freeBytes: int64|null,     // sum FreeSpace of those partitions
  usagePercent: int|null,    // Round((total-free)/total*100), null when raw/unmapped
  temperatureC: int|null,
  powerOnHours: int|null,
  interfaceType: string|null,  // e.g. IDE, SCSI, USB
  mediaType: string|null,      // e.g. Fixed hard disk media / SSD
  healthReason: string|null    // PredictFailure reason or error count
}
```

Unknown = null, never 0/"".
- **healthPercent** mapping: `good=100`, `warning=70`, `bad=20`, `unknown=null`. Integer, used by the UI health bar.
- **usagePercent** derived from logical partitions: for each physical disk (`Win32_DiskDrive.Index == N`), enumerate `Win32_DiskPartition WHERE DiskIndex=N`, then `Win32_LogicalDiskToPartition` associators to `LogicalDisk`; sum `Size` and `FreeSpace` across all mapped logical disks → `totalBytes`, `freeBytes`, `usagePercent = Round((total-free)/total*100)`. Raw/unpartitioned or unmapped disks → `null` for all three.
- Schema 7 already carries the fields — added as compatible extension inside `disks[]` (no schema bump needed).

### Sources (Windows, SYSTEM worker)
Order of fallback for health:

1. `root/wmi:MSStorageDriver_FailurePredictStatus` — `PredictFailure` bool + `Reason` int.
   Mapping: `PredictFailure==false` → `good`, `true && Reason==0` → `warning`, `true && Reason!=0` → `bad`. Reason preserved in `healthReason`. See `Get-DiskHealthState`.

2. Temperature / Power-On Hours:
   - Preferred: `Get-PhysicalDisk | Get-StorageReliabilityCounter` (`Temperature`, `PowerOnHours`, `ReadErrorsTotal`).
     Presence of read errors upgrades `unknown` → `warning` with reason.
   - Fallback: `root/wmi:MSStorageDriver_FailurePredictData.VendorSpecific` byte parse — SMART attr 194 (0xC2) raw0 = temp C, attr 9 (0x09) 3-byte LE = power-on hours. Inspired by CDI's ATA SMART attribute table but implemented as lightweight scan, no USB/RAID pass-through in v1.
   - Filters: temp outside -40..120 → null, POH >500k → null.

3. Identity: `Win32_DiskDrive` (Model, FirmwareRevision, SerialNumber, Size, InterfaceType, MediaType) sorted by `Index`. Serial masked to ****LAST4 for privacy in snapshot; UI lane may mask further.

### Matching heuristic
Index heuristic: `PhysicalDriveN` ↔ `Win32_DiskDrive.Index==N` ↔ `FailurePredict*` array order ↔ `StorageReliabilityCounter` order. Not perfect for USB/RAID; those are out-of-scope for v1 and will surface as `unknown` or missing. Documented as best-effort.

### Commands
- `disks:status` — SYSTEM worker only (mailbox+direct), human line per disk: `Model [****1234] GOOD 42C 82% used`. Shows health + optional temp + usage percent (when mapped) + masked serial. Never throws — empty list → "No physical disks found."

### Error handling
`Get-DisksSnapshot` never throws outward; per-drive try/catch → unknown entry. Empty physical drives → `disks=[]`. `Get-DisksStatusLine` never throws. Snapshot stays valid if SMART query fails.

## Project layout


```
src/BattCtl.App/
  BattCtl.App.csproj          net9.0-windows10.0.26100.0, WinUI 3, unpackaged
  Program.cs                  STAThread entry, ComWrappers, DispatcherQueue
  App.xaml(.cs)               resources, Mica, single-instance activation
  MainWindow.xaml(.cs)        shell: NavigationView + Mica backdrop
  Views/                      DashboardPage, HealthPage, HistoryPage,
                              HistoryChart, SettingsPage
  Styles/                     Fluent token overrides, control styles
  Services/
    BattCtlClient.cs          mailbox IPC, nonce, retry, error mapping
    SnapshotModel.cs          JSON DTOs matching the contract above
    HistoryStore.cs           read-only JSONL history reader
    HistoryModels.cs          history DTOs, sessions, summary
    HistoryAnalysis.cs        sessions, summary, coverage, formatting
    StartupService.cs         HKCU Run key registration
    TrayService.cs            tray icon + quick toggle
  ViewModels/
    MainViewModel.cs          live battery + worker state
    HistoryViewModel.cs       cached history range, load/refresh state
  Assets/
build.ps1                     dotnet build -c Release -p:Platform=x64
```

Constraints:

- Unpackaged (`WindowsPackageType=None`), self-contained Windows App SDK so no
  runtime install is required.
- Windows PowerShell 5.1 must keep working; the UI must never require PS7.
- The app must degrade to a read-only "unsupported firmware" state instead of
  throwing when the worker exits `2`.
- No UI thread blocking: every mailbox round trip is `async`.
