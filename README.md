# acer-battery-charge-limit

Control Acer firmware features without the buggy Care Center UI: **battery charge limit** (80% health mode), **battery calibration**, **dedicated GPU** on/off, **gaming performance** (power mode Quiet / Default / Extreme per AC/DC context), **fan control** (Auto / Max / Custom per AC/DC, Custom 20-100% per fan), and **storage health** (model, firmware, masked serial, temperature, power-on hours, health percent, usage percent).

Acer Care Center sometimes hangs at *"still initializing"* (notably after hibernate/resume),
which makes the battery-limit toggle unusable. The limit itself is a firmware/EC flag exposed
over WMI, so we can drive it directly and skip the UI entirely. Gaming and disk health use
the same worker and the same mailbox protocol.

Two front ends ship here:

| | |
|---|---|
| `battctl` | CLI: `status` / `on` / `off` / `toggle` / `gpu:status` / `gpu:on` / `gpu:off` / `calibration:status` / `calibration:off` / `gaming:status` / `gaming:mode:...` / `gaming:fan:...` / `disks:status` — gaming is per-context AC/DC; `disks:status` is read-only |
| **Acer Battery** (`src/BattCtl.App`) | Fluent WinUI 3 desktop app with tray icon, Dashboard, Performance, Health, History, Settings, Services & Startup |

Both talk to the same SYSTEM-scheduled-task worker, so neither can be broken by a hung
Care Center.

```
> battctl status
Battery Charge Limit: ON  (charge limited to 80%)

> battctl off
Battery Charge Limit: set -> OFF (charges to 100%)
```

## Desktop app

A native WinUI 3 app in the Windows 11 Fluent style (Mica backdrop, Segoe UI Variable,
Fluent card and spacing tokens), built as the replacement for Care Center's battery panel.

- **Dashboard** -- live battery reading (percentage, charge state, charge rate and time
  remaining) that updates on its own, plus the 80% limit switch. **Dedicated GPU** card
  shows the NVIDIA dGPU state with the same optimistic toggle; turning it off asks for
  an inline confirmation, and the card hides itself when the machine has no dedicated GPU.
  **Performance summary** card shows the active gaming context (AC charger / DC battery),
  current power mode, fan mode, BatteryBoost / CoolBoost and a link to Performance.
  **Storage summary** card shows worst status, hottest temperature, highest usage
  percentage and a link to Health -> Storage health.

- **Performance** -- new page. Two cards **On charger** and **On battery**, each:
  power mode Quiet / Default / Extreme + fan mode Auto / Max / Custom. Custom exposes
  two sliders CPU 20-100% / GPU 20-100% per context. Apply per context. Guard applies
  only to the active context (AC and >=40% battery for firmware writes); inactive
  context is saved-only and applied automatically within about a minute when the power
  source changes (BattCtlPower task) and at boot/resume. Live monitoring rows:
  CPU/GPU/system temperature, CPU/GPU fan RPM and percent, BatteryBoost, CoolBoost,
  active context marker.

- **Health** -- design vs full-charge capacity, wear, cycle count, voltage, charge rate,
  detailed rows. **Gaming sensors** rows (CPU/GPU temp, fan RPM / percent) when present.
  **Storage health** card: list of drives from worker schema 7 `disks` array, each with
  model, firmware, masked serial (privacy), sizeGb, status Good/Warning/Bad/Unknown,
  healthPercent with progress bar, usagePercent with progress bar (from
  Win32_DiskPartition -> LogicalDisk totalBytes/freeBytes), temperatureC, powerOnHours,
  InfoBar severity for warnings. Link from Dashboard storage summary jumps here.

- **History** -- state-of-charge over 24 h, 7 d, 30 d, or 90 d, with charging,
  discharging, and AC-idle sessions. A SYSTEM scheduled task samples every five
  minutes, so history keeps recording while the app is closed. Data stays local and
  is kept for 90 days.
- **Settings** -- launch at login, re-apply the saved limit, restore log, JSON export,
  and the GitHub update check.
- **Services & Startup** -- turn the BattCtl background tasks on or off, manage Windows
  startup apps, and switch service startup between Automatic and Manual. Changes go
  through the same SYSTEM worker, so the app never asks for UAC.
- **Tray** -- icon with a quick-toggle menu and a live tooltip that keeps updating while
  the window is hidden. The same battery mark is used for the window/taskbar icon, the
  title bar, the Start Menu shortcut, and the installer.

Battery telemetry is read in-process through `Windows.System.Power` and
`Windows.Devices.Power`, not through the SYSTEM worker, so percent, charge state, rate, and
capacity update the moment they change. There is no spinner and no "updated at" caption:
the values moving is the freshness signal. Only the charge limit, the GPU, voltage, and
cycle count need the worker, and those reconcile silently in the background.

The History page is the exception: it reads the JSONL files the separate
`BattCtlHistory` task writes every five minutes, so the chart keeps filling while the
app is closed. It never polls the worker or the mailbox.

It reads battery telemetry even when the firmware charge-limit interface is unreachable, and
it degrades honestly instead of guessing: an unknown limit state is shown as unknown, never
as "off", and a value the firmware does not report is shown as an em-dash, never as `0`.

Every worker round trip costs about a second, so the app paints the last known worker state
immediately, reconciles in the background, and moves the switch optimistically before the
firmware confirms it.

To install from a source checkout, install the CLI first, then the app:

```powershell
.\battctl-install.cmd     # CLI + worker + scheduled tasks
.\install-ui.ps1          # app; also refreshes the worker and CLI
```

`install-ui.ps1` deploys the app **and** the worker/CLI together on purpose -- they share the
mailbox protocol described below, and deploying only half reintroduces the concurrency bug
fixed in this version.

The app is self-contained: no Windows App SDK runtime needs to be installed separately.
Closing the window keeps it in the tray; use **Quit** in the tray menu to exit. On Windows 11
new tray icons start in the overflow flyout (`^`) -- drag it onto the taskbar to pin it.

### Building from source

Needs the .NET 9 SDK and the Windows 10/11 SDK.

A plain `dotnet build` **fails** when the sources live on a WSL UNC path, because the Windows
SDK manifest step (`mt.exe`) cannot parse UNC paths and returns `c1010070`. Use the wrapper,
which redirects build output to a local drive and keeps the sources in WSL:

```powershell
.\build.ps1        # build only
.\run.ps1          # build + launch (stops a running instance first)
```

Name conflicts: the app is unpackaged and uses `AppInstance` for single-instance redirect.

CI runs `dotnet build` on `windows-latest` for every change under `src/`, and fails if
`resources.pri` or the WinUI assemblies are missing from the output — a missing `resources.pri`
makes the app exit silently or open an unstyled window.

## Requirements

- Windows 10/11, an Acer laptop whose firmware exposes the WMI charge-limit interface
- Administrator rights for the one-time install, and for each app update (the installer is
  per-machine; the in-app updater triggers one UAC prompt)

Verified on **Acer Nitro AN515-57** (BIOS V1.22). Likely works on many modern Acer
Aspire / Swift / Nitro / Predator models -- see [Supported models](#supported-models).

## Install

For a normal desktop install, download `BattCtl-Setup-<version>.exe` from
[Releases](https://github.com/bimoalfarrabi/acer-battery-charge-limit/releases) and run it
(one UAC prompt) -- see [Installer](#installer). The clone-and-run steps below are for a
source checkout, CLI-only use, or development.

Clone (or download) this repo, then run the installer once:

```powershell
git clone https://github.com/bimoalfarrabi/acer-battery-charge-limit
cd acer-battery-charge-limit
.\battctl-install.cmd        # one UAC prompt
```

The CLI setup script:

- copies the worker and front end to `C:\Program Files\battctl\` (the worker is admin-only, so `SYSTEM` can run it safely),
- creates the mailbox `C:\ProgramData\battctl\mailbox\` and grants *you* modify access,
- registers the on-demand scheduled task **`BattCtl`** (runs as `SYSTEM`, highest privileges, 60 s cap),
- registers the boot/resume task **`BattCtlResume`**, which re-applies the saved state,
- registers the 5-minute **`BattCtlHistory`** task, which records battery telemetry for
  the History page even while the app is closed,
- adds `C:\Program Files\battctl` to the system `PATH`.

After installation, `battctl` is available in any **new** terminal (already-open shells keep the old
`PATH`). To update a source checkout after `git pull`, re-run `.\battctl-install.cmd` (or
use the GUI installer / in-app updater). To run `battctl` from **WSL**, see
[WSL usage](#wsl-usage).

## Installer

A Windows installer built with Inno Setup ships on each
[GitHub Release](https://github.com/bimoalfarrabi/acer-battery-charge-limit/releases):
`BattCtl-Setup-<version>.exe` installs the desktop app, the worker/CLI, the scheduled
tasks, the machine `PATH` entry and the Start Menu shortcut in one step, per-machine
(one UAC prompt). Your settings, logs, and battery history (`C:\ProgramData\battctl`,
`%LOCALAPPDATA%\BattCtl.App`) survive upgrades and are kept on uninstall unless you
answer **Yes** to the "Also remove your settings, logs, and battery history?" prompt.

The desktop app can update itself: it downloads `BattCtl-Setup-<version>.exe` from the
release, verifies its SHA-256, and runs it silently after a UAC prompt -- the installer
then relaunches the app. See [Updates](#updates).

Silent install / upgrade (what the app's updater uses):

```text
BattCtl-Setup-<version>.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-
```

The installer refuses to run while the app is running -- quit it from the tray menu
first. Uninstall from Windows "Installed apps" ("Acer Battery").

The binaries are not code-signed yet, so SmartScreen may warn on first run. Verify the
download against `SHA256SUMS.txt` on the release page (`certutil -hashfile
BattCtl-Setup-<version>.exe SHA256`).

## Releases

Tagging `vX.Y.Z` (semver; a tag with a prerelease suffix like `v1.2.0-rc.1` publishes a
prerelease) triggers `.github/workflows/release.yml`, which publishes the app
self-contained, builds the installer with Inno Setup 6.7+, and attaches the setup
exe, a portable zip of the publish output, and `SHA256SUMS.txt` to the GitHub Release.
A release can also be triggered manually from the Actions tab (`workflow_dispatch`)
with a version input. To build the installer locally: `.\build-installer.ps1`
(needs Inno Setup 6.7+).

## Updates

Once at startup (and via a manual **Check for updates** button in Settings), the
desktop app asks GitHub Releases whether a newer version exists. If one does, it
downloads the `BattCtl-Setup-<version>.exe` asset to
`%LOCALAPPDATA%\BattCtl.App\updates`, verifies its SHA-256 against the release, and
runs it after a UAC prompt; the installer relaunches the app when done. Auto-check
can be turned off in Settings → Updates, and nothing is downloaded without your
click. No telemetry beyond the update check itself.

Each download uses its own temporary `.part` file, so a failed or cancelled attempt
cannot block the next one. If Windows still reports that a `.part` file is in use,
quit Acer Battery from the tray, delete the partial downloads, and retry:

```powershell
Remove-Item "$env:LOCALAPPDATA\BattCtl.App\updates\*.part" -Force
```

If the in-app updater cannot run (for example, an older build), install the new
`BattCtl-Setup-<version>.exe` manually after quitting the app.

## Usage

```powershell
battctl status            # show current limit (default)
battctl on                # enable the 80% charge limit
battctl off               # disable it (charge to 100%)
battctl toggle            # flip the current state
battctl gpu:status        # dedicated GPU state
battctl gpu:on            # enable the NVIDIA dGPU
battctl gpu:off           # disable the NVIDIA dGPU (refused if it drives a display)
battctl calibration:status # show calibration support and both firmware bits
battctl calibration:off    # stop a running calibration and restore the limit
battctl gaming:status      # gaming mode/fan state + saved AC/DC preferences
battctl gaming:mode:quiet  # mode now, saved for the current power context
battctl gaming:mode:ac:quiet  # save for AC only (applied on plug)
battctl gaming:mode:dc:quiet  # save for DC/battery only (applied on unplug)
battctl gaming:fan:custom:50:60 # custom fans now + saved for current context
battctl gaming:fan:ac:max  # save max fans for the charger only
battctl gaming:fan:dc:auto # save auto fans for battery
battctl gaming:fan:ac:custom:40:60
battctl disks:status       # storage health (read-only)
```

`battctl gpu:off` refuses with exit `5` when the NVIDIA GPU is driving a display or
no other adapter is active, so the screen can never go dark from the CLI.
`battctl calibration:on` exists only inside the worker; the CLI deliberately does
not expose it — start a calibration from the app. `battctl calibration:off` is
idempotent and exits `0` when calibration is not already active; it still
restores a valid saved limit. Only a guard refusal exits `6`. `calibration:status`
works whether calibration is running or not.

`battctl gaming:*` remembers the mode and fan **per power context**: name
one with `:ac:` / `:dc:` (`gaming:mode:dc:quiet`, `gaming:fan:ac:custom:50:60`)
or omit it to mean the context active right now. Naming the inactive context
only saves the preference; it is applied automatically within about a minute
of plugging or unplugging (the `BattCtlPower` task, every minute) and at boot/resume
(BattCtlResume also calls gamingapply). Changing the active context by hand still
needs the charger plugged in and the battery at 40% or more (exit `5`); a saved
preference for the inactive context applies on battery with no such guard.
Custom fan values are two integers `20..100` inclusive: `custom:<cpu>:<gpu>`.

`battctl disks:status` is read-only telemetry — never writes firmware. It returns the
worker snapshot's `disks` array (schema 7): model, firmware, masked serial, sizeGb,
status Good/Warning/Bad/Unknown, temperatureC, powerOnHours, healthPercent,
totalBytes/freeBytes/usagePercent.

`battctl on` and `battctl off` remember your choice in
`C:\ProgramData\battctl\desired.txt`. The saved state is re-applied automatically after
hibernate or sleep and at boot. For troubleshooting the re-assert, see
`C:\ProgramData\battctl\restore.log`.

Exit codes:

| Code | Meaning |
|------|---------|
| `0`  | success |
| `1`  | WMI/provider failure |
| `2`  | feature not present on this model (no `BatteryControl` instance), or no NVIDIA dGPU / no gaming interface / no disks telemetry path for that command |
| `3`  | timed out waiting for the task (WMI provider stuck -- `schtasks /end /tn BattCtl`), or another battctl request held the mailbox |
| `4`  | bad argument, or the tool is not installed |
| `5`  | refused by a safety guard: GPU would go dark, or gaming write needs AC + >=40% battery |
| `6`  | calibration command refused (not supported, or a precondition failed; a refusal while a cycle is confirmed active) |
| `10` | installer/update/uninstall blocked: a calibration cycle is confirmed active (guard and install scripts; not an Inno Setup exit code) |

## Dedicated GPU

On an Optimus laptop the NVIDIA GPU can be turned off to save battery. The worker
disables the display adapter through PnP (`Disable-PnpDevice`), so the Intel iGPU
keeps driving the built-in panel and the change survives a reboot.

```powershell
battctl gpu:status   # Dedicated GPU: enabled -> NVIDIA GeForce RTX 3060 Laptop GPU
battctl gpu:off      # disable the NVIDIA adapter
battctl gpu:on       # enable it again
```

Safety rules, enforced by the worker:

- `gpu:off` is refused (exit `5`) when the NVIDIA adapter is driving a display, or
  when no other adapter is driving one. The screen can never go dark.
- `gpu:on` is never refused; it is the way back.
- Already-off / already-on is a no-op (exit `0`).
- No GPU state is restored at boot. Windows persists the PnP state itself, and a
  blind boot-time disable is the one case that could leave a machine with no
  display.

The desktop app shows the same control as a **Dedicated GPU** card on the
Dashboard. Turning it off asks for an inline confirmation; the card hides itself
when the machine has no dedicated GPU. Apps using NVIDIA (games, CUDA, video
encode) lose the device while it is off, and monitors wired to the GPU stay dark.

## Performance / Gaming

Gaming performance (Acer `PredatorSense` / `Gaming` WMI) controls power mode and fan behavior.

Modes: `quiet` (battery saver, 0), `default` (balanced, 1), `extreme` (performance/turbo, 4).
Fan behaviors: `auto` (firmware-controlled), `max`/`turbo` (full speed), `custom:<cpu>:<gpu>`
with both percents `20..100`. BatteryBoost and CoolBoost surface as read-only flags.

Per-context:

- Saved per context: `C:\ProgramData\battctl\gaming-mode-ac.txt`, `gaming-mode-dc.txt`,
  `gaming-fan-ac.txt`, `gaming-fan-dc.txt`. Missing file means no preference.
- Active context is inferred from telemetry `powerOnline`: AC when plugged, DC on battery,
  unknown when power state is unknown (never guessed).
- `gamingapply` action (BattCtlPower task every minute + BattCtlResume at boot/resume +
  manual gaming commands) applies the active context's saved preferences. Inactive context
  write is saved-only; active context firmware write needs AC + >=40% battery (exit 5 otherwise).
- Snapshot schema 5 added `gaming` object (present / powerMode / batteryBoost / temps / fans).
  Schema 6 added `desiredAcMode` / `desiredDcMode` / `desiredAcFan` / `desiredDcFan`
  / `desiredAcFanCpu` / `desiredDcFanCpu` etc. / `powerContext`.

CLI examples:

```powershell
battctl gaming:status
battctl gaming:mode:ac:quiet
battctl gaming:mode:dc:quiet
battctl gaming:fan:ac:max
battctl gaming:fan:ac:custom:40:60
battctl gaming:fan:dc:auto
```

The app Performance page mirrors this with two cards On charger / On battery and live
monitoring (CPU/GPU temp, RPM, percent, active context marker).

## Disk Health

`battctl disks:status` and the Health page show storage health from read-only WMI
and Storage queries. No firmware write, never touches SMART write paths.

Worker schema 7 `disks` array fields per drive:

- Identity: `model`, `firmware` (firmware revision string), `serialMasked` — last 6 chars
  visible, rest masked for privacy, never raw serial. `sizeGb` (decimal GB).
- Status: `status` Good / Warning / Bad / Unknown, `healthPercent` (0-100, null if
  unavailable), `temperatureC`, `powerOnHours` (POH).
- Usage: `totalBytes`, `freeBytes`, `usagePercent` 0-100 from
  `Win32_DiskPartition` -> `Win32_LogicalDisk` mapping for fixed NTFS partitions.
  System/reserved partitions excluded for stability.

Telemetry fallback chain:

1. `MSStorageDriver_FailurePredictStatus` (MSStorageDriver) for overall predict-failure
   and overall health bins Good/Warning/Bad from status codes.
2. SMART attributes: 194 Temperature_C, 9 Power_On_Hours — via `MSStorageDriver_FailurePredictData`
   or `MSStorageDriver_ATAPISMartData` vendor-specific bytes.
3. `Get-StorageReliabilityCounter` / `Get-PhysicalDisk` for health percent, temperature,
   power-on hours, and model when WMI is sparse.
4. `Win32_DiskDrive` + partition mapping for size, model, firmware, serial (masked only).

The desktop app renders this as a Storage health card in Health page: list of drives,
status badge, health percent bar, usage percent bar, temp/POH/size, masked serial,
InfoBar severity when any drive is Warning/Bad. Dashboard's Storage summary shows worst
status, hottest temperature, highest usage percent with a navigation link.

Inspired by CrystalDiskInfo (MIT) display conventions (health percent, temperature,
GOOD/BAD labels) without copying code.

## Battery history

On an Optimus laptop the NVIDIA GPU can be turned off to save battery. The worker
disables the display adapter through PnP (`Disable-PnpDevice`), so the Intel iGPU
keeps driving the built-in panel and the change survives a reboot.

```powershell
battctl gpu:status   # Dedicated GPU: enabled -> NVIDIA GeForce RTX 3060 Laptop GPU
battctl gpu:off      # disable the NVIDIA adapter
battctl gpu:on       # enable it again
```

Safety rules, enforced by the worker:

- `gpu:off` is refused (exit `5`) when the NVIDIA adapter is driving a display, or
  when no other adapter is driving one. The screen can never go dark.
- `gpu:on` is never refused; it is the way back.
- Already-off / already-on is a no-op (exit `0`).
- No GPU state is restored at boot. Windows persists the PnP state itself, and a
  blind boot-time disable is the one case that could leave a machine with no
  display.

The desktop app shows the same control as a **Dedicated GPU** card on the
Dashboard. Turning it off asks for an inline confirmation; the card hides itself
when the machine has no dedicated GPU. Apps using NVIDIA (games, CUDA, video
encode) lose the device while it is off, and monitors wired to the GPU stay dark.

## How it works

The limit is a firmware flag reachable through WMI:

- namespace `root\WMI`, class **`BatteryControl`** (ACPI instance `ACPI\PNP0C14\APGe_0`)
- read : `GetBatteryHealthControlStatus(uBatteryNo=1, uFunctionQuery=1, ...)`
  -> `.uFunctionStatus[0]` = `1` (ON / 80%) or `0` (OFF / 100%)
- write: `SetBatteryHealthControl(uBatteryNo=1, uFunctionMask=1, uFunctionStatus=0|1, ...)`

Calibration uses the same WMI class. Writes use `uFunctionMask=2` only, so a
calibration command can never touch the charge-limit bit, and every
read-modify-write across the `BattCtl` and `BattCtlResume` tasks is serialized
with the `Global\battctl-firmware` mutex.

The WMI instance is **only visible to an elevated caller**, which is why the work runs inside a
`SYSTEM` scheduled task rather than prompting for UAC on every call. Each front end drops a
nonce-tagged request into a mailbox file, triggers the task, waits for the matching result and
prints it.

```
you -> battctl.ps1 / Acer Battery -> request.txt -> [BattCtl task / SYSTEM] -> WMI BatteryControl
                                            ^                                      |
                                            +------------ result.txt <-------------+
```

The mailbox is a **single request/result slot**, and the task is registered with
`-MultipleInstances IgnoreNew`, so two overlapping callers would make one wait out the full
timeout. A cross-process mutex (`Global\battctl-mailbox`) serialises it. Measured on the test
machine before the fix: 1-3 of every 10-15 back-to-back calls timed out at 20 s; after it,
0 of 20.

The worker is pinned to **Windows PowerShell 5.1** (`powershell.exe`), because
`Get-WmiObject` -- the call verified to work with this provider -- does not exist in PowerShell 7.

### The snapshot command

Besides `status`/`on`/`off`/`toggle` and the `gpu:*` commands, the worker accepts an
internal `snapshot` command that returns one line of JSON with the charge-limit state,
battery telemetry, and dedicated-GPU state:

```json
{"schema":4,"limitOn":true,"desired":true,"supported":true,
 "calibration":{"supported":true,"on":false,"startedAt":null},
 "battery":{"present":true,"percent":79,"state":"NotCharging","powerOnline":true,
            "designCapacityMWh":57488,"fullChargeCapacityMWh":47463,"wearPercent":17.4,
            "cycleCount":44,"voltageMv":16337,"rateMw":null,
            "remainingCapacityMWh":37745,"estimatedMinutes":null},
 "gpu":{"present":true,"name":"NVIDIA GeForce RTX 3060 Laptop GPU","enabled":true,
        "instanceId":"PCI\\VEN_10DE&DEV_2520&SUBSYS_153A1025&REV_A1\\4&27C18CFB&0&0008",
        "drivingDisplay":false,"problemCode":0,"error":null},
 "restoreLog":[...],"installedAt":"2026-10-15T08:24:20"}
```

Telemetry (percentage, health, cycles, voltage) comes from `root\WMI` battery classes and
`Win32_Battery`, which are readable **without elevation**. Only `BatteryControl` needs SYSTEM.
That split is deliberate: when the Acer provider is stuck, the app still shows battery health
and reports the limit state as unknown.

Two details worth knowing:

- `percent` prefers `Win32_Battery.EstimatedChargeRemaining`, so it always agrees with the
  Windows taskbar. Deriving it from capacity (37745/47463 = 79.5%) would round to 80 and
  disagree with an OS that says 79.
- `CycleCount` lives in `root\WMI:BatteryCycleCount`, not in `BatteryStaticData`.

### Battery history

The `BattCtlHistory` task runs `battctl-worker.ps1 -Action sample` as `SYSTEM` every
five minutes. It appends one JSON line per sample to
`C:\ProgramData\battctl\history\battery-YYYYMMDD.jsonl` while Windows is awake. The
History page reads those files directly; the app never writes them, and the sampler
never uses the mailbox or the Acer `BatteryControl` provider.

A sample records the OS percentage, charge state, AC state, rate (often `null` on
AC), remaining/full/design capacity, cycle count, and whether the 80% limit was set
(`desired.txt`, not a firmware read-back). Files older than 90 days are deleted
automatically. Sleep, shutdown, or a stopped task leave gaps, and the chart shows
them as gaps instead of drawing a straight line. History is local only; uninstalling
with the "also remove" option deletes it.

## Battery calibration

The app can run the firmware's real battery calibration (the one Acer Care
Center exposes). The firmware charges to 100%, discharges to its low point
while AC stays connected, then recharges to 100%. The whole cycle takes
**12 hours or more**.

```powershell
battctl calibration:status # show calibration support and both firmware bits
battctl calibration:off    # stop a running calibration and restore the limit
```

`calibration:on` exists only inside the SYSTEM worker. Start a calibration from
the app's Health card, which asks for an inline confirmation and then shows the
inferred phase (charging / discharging / recharging). The firmware has no
reliable completion event, so the app reports what it can observe and never
claims completion, a capacity improvement, or a finish time.

Rules and safety behavior:

- **Critical battery action must be "Do nothing" while plugged in.** Windows
  may hibernate or shut down at its critical battery level, even on AC, which
  stops calibration before it recharges. Set Power Options > Battery >
  Critical battery action > Plugged in to "Do nothing" before starting, and
  change it back afterward. The app reads this setting (read-only, via
  `PowerGetActiveScheme`/`PowerReadACValueIndex`) and warns in the start
  confirmation; it never changes power policy.
- **Keep AC connected for the whole cycle.** The discharge runs with the
  charger plugged in; do not unplug, hibernate, or shut down near 0%.
- **Sleep, shutdown, or closing the lid interrupts the cycle.** The app holds
  a `SystemRequired` power request while calibration is active on AC, but a
  manual sleep, shutdown, or lid close interrupts the firmware's work; the
  cycle may be cut short or left in an unknown state — check the calibration
  card after resume and restart it if it did not finish.
- **Stop it manually after the recharge.** When the battery is back at 100%,
  stop the calibration from the app (or `battctl calibration:off`). The
  firmware does not reliably stop on its own.
- Every health-mode write is locked out while calibration is on: `battctl
  on`/`off`/`toggle` and the boot/resume restore refuse until calibration is
  cleared.
- Installer, in-app update, source install, and uninstall all run a read-only
  guard (`installer/calibration-guard.ps1`) that refuses with exit `10` while
  a calibration cycle is confirmed active. Stop the calibration first, then
  retry.
- `battctl calibration:off` clears the calibration bit, verifies it is off,
  restores a valid saved limit from `desired.txt`, and verifies both bits. If
  the limit restore only partially verifies, the command still succeeds (exit
  `0`) with a WARNING so Retry can finish it.
- When a snapshot shows the cycle ended outside the app (a CLI stop, a
  firmware timeout, or a resume), the app may itself send the idempotent
  `calibration:off` so a limit left unrestored converges. The worker still
  owns the restore write.

## Supported models

If `battctl status` exits `2`, your firmware does not expose `BatteryControl`. Known-working
Acer families (from the Linux [`acer-wmi-battery`](https://github.com/frederik-h/acer-wmi-battery)
driver, which talks to the same interface) include Aspire 3/5/7, Swift 3, Nitro AN515-x and
some Predator models. Reports for other models are welcome.

## Caveats

- The flag lives in EC RAM and may be **lost on a full battery drain / EC reset** -- just run
  `battctl on` again.
- Repeated toggling is safe: it's an EC RAM write, not a flash write. The tool is idempotent.
- Safe to use while Care Center is stuck *"still initializing"*: the WMI provider is served by the
  service stack (`ACCSvc.exe`), not the hung UI process (`ACCStd.exe`).

## Known limitations

- The charge-limit flag **is lost after hibernate on the tested machine**. The installer registers
  the `BattCtlResume` task, which re-applies your last chosen state after resume and at boot.

## Uninstall

```powershell
.\uninstall.cmd        # one UAC prompt
```

Removes the scheduled tasks (`BattCtl`, `BattCtlResume`, `BattCtlPower`, `BattCtlHistory`),
`C:\Program Files\battctl`, `C:\Program Files\BattCtl.App`, the Start Menu shortcut,
and the launch-at-login entry for every user profile. `C:\ProgramData\battctl`,
including the battery history, is kept unless you pass `-RemoveData`.

## WSL usage

A wrapper is included at [`wsl/battctl`](wsl/battctl). It calls the fixed install path
`C:\Program Files\battctl\battctl.cmd`, so it needs no editing:

```bash
cp wsl/battctl ~/.local/bin/battctl && chmod +x ~/.local/bin/battctl
battctl status
```

UAC prompts are invisible from a WSL terminal, which is why the tool uses a `SYSTEM` task
instead of self-elevation -- see [How it works](#how-it-works). The desktop app itself is a
Windows program: build it with `build.ps1`/`run.ps1` from WSL, but launch it on the Windows side.

## Project layout

```
battctl.ps1            CLI front end (medium integrity, no UAC)
battctl-worker.ps1     worker, runs as SYSTEM via the BattCtl task
battctl-install.*      one-time CLI/worker/task setup
install-ui.ps1         desktop app install (+ refreshes worker and CLI)
build.ps1, run.ps1     source build wrappers (WSL UNC safe)
build-installer.ps1    publish + Inno Setup installer build
installer/             BattCtl.iss, provision/unprovision scripts
src/BattCtl.App/       WinUI 3 app: Views, ViewModels, Services, Styles, Assets
docs/                  UI architecture contract, design brief, WinUI 3 research,
                       battery history spec
.github/workflows/     lint.yml (PowerShell lint), build-app.yml (WinUI build),
                       release.yml (tag-driven release with installer + checksums)
```

## Design notes

`docs/UI-ARCHITECTURE.md` is the binding contract between the worker and the app (mailbox
protocol, snapshot schema, verified telemetry sources). `docs/DESIGN-BRIEF.md` records the UI
direction and constraints. `docs/winui3-research.md` collects verified WinUI 3 /
Windows App SDK 1.7 findings for unpackaged apps -- including why the app hand-rolls
`Shell_NotifyIcon` instead of using a tray library, which crashed with `0xc000027b` on this
stack.

## Credits

Reverse-engineered from these projects, which use the same WMI interface:

- [rafradek/Acer-Predator-Scripts](https://github.com/rafradek/Acer-Predator-Scripts)
- [supesonly/Acer-P-Helper](https://github.com/supesonly/Acer-P-Helper)
- [frederik-h/acer-wmi-battery](https://github.com/frederik-h/acer-wmi-battery) (Linux driver)

## License

[MIT](LICENSE)
