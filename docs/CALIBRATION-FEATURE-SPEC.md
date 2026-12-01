# Battery calibration — implementation spec

Status: released as v1.5.0 after one supervised full cycle (2026-11-30).
Target machine: Acer Nitro AN515-57, Windows 11, Acer Battery 1.4.0.
Reference behavior: Acer Care Center Battery Calibration.

## Goal

Let the user run the firmware's real battery calibration from the app, see what
phase it is in, and stop it safely. Calibration temporarily charges to 100%,
discharges to the firmware's low point while AC stays connected, then recharges
to 100%. It can take 12 hours or more.

The app must never claim that calibration completed, improved capacity, or was
verified. Firmware state is the only source of truth.

## Verified firmware facts

`root\wmi:BatteryControl`, Windows PowerShell 5.1 (`Get-WmiObject`):

```
GetBatteryHealthControlStatus(uBatteryNo=1, uFunctionQuery=1, uReserved[2])
  -> uFunctionList      Byte bitmask: bit 1 (1) = charge limit, bit 2 (2) = calibration
  -> uFunctionStatus    Byte[5]: [0] = charge limit on, [1] = calibration on
  -> uReturn            Byte[2]: [0] = 0 on success

SetBatteryHealthControl(uBatteryNo=1, uFunctionMask=2, uFunctionStatus=0|1, uReservedIn[5])
  -> uReturn            UInt16: 0 on success
```

- `HEALTH_MODE = 1` (80% limit), `CALIBRATION_MODE = 2`.
- On the target machine `uFunctionList = 3`, health on, calibration off:
  calibration is supported.
- `BatteryControl` is not readable at medium integrity. Only the SYSTEM worker
  may touch it; the app reads the mailbox snapshot.
- The firmware discharge runs with the charger connected. Never tell the user
  to unplug AC for calibration.
- No verified completion event exists. Use polling only.
- Firmware may clear the health bit while calibration is on. Never write health
  mode during calibration.

## Safety invariants

1. Firmware state is authoritative. Every decision uses a fresh two-bit read.
   Never infer calibration state from percent, health mode, cache, or session
   state.
2. Only the SYSTEM worker calls `BatteryControl`. The app only sends mailbox
   commands and reads snapshots.
3. Start only when the control read succeeded, calibration is supported,
   calibration is off, battery is present, and AC is online. Null/malformed
   values refuse. An already-active request is a no-op.
4. Calibration writes use mask 2 only. `calibration:on` and `calibration:off`
   never modify `C:\ProgramData\battctl\desired.txt`.
5. Every health-mode write is locked out while calibration is active:
   `on`, `off`, `toggle`, reapply, and boot/resume `restore`.
6. `restore` fails closed. Read both bits first. Calibration active: skip and
   report success. Control unknown: do not write and exit 1.
7. `calibration:off` is one worker operation: clear calibration, verify it is
   off, restore a valid `desired.txt`, verify both bits. It must be idempotent
   so Retry recovers a partial health-restore failure. Never restore health
   while calibration might still be on.
8. Serialize all firmware read-modify-write sequences across `BattCtl` and
   `BattCtlResume` with the named mutex `Global\battctl-firmware`.
9. A timeout is an unknown outcome, not proof of failure. Refresh the snapshot
   before retrying; never repeat a write blindly.
10. Hold `SystemRequired` sleep prevention only while calibration is active on
    AC. Release on stop, AC loss, battery loss, quit, and dispose. Never change
    Windows power-policy settings, never block display sleep.
11. Never auto-start calibration on launch, boot, resume, or reboot. An
    externally started cycle is monitored only.
12. Installer, update, manual setup, and uninstall must block a confirmed
    active calibration.
13. No completion claims, no ETA, no synthetic percent, no before/after
    capacity, no "Last checked" date.

## Global constraints

- Windows PowerShell 5.1 compatibility. No PowerShell 7-only syntax.
- No new NuGet packages. Existing WinUI/WinAppSDK packages only.
- There is no test project. Do not create one. Verification is:
  `powershell.exe -NoProfile -ExecutionPolicy Bypass -File ./build.ps1`, a
  PowerShell parser check for changed `.ps1` files, and the read-only checks in
  the task. Never run a firmware write as part of implementation.
- UI copy is English. Comments follow the existing style: say why, not what.
- Do not regress the existing charge-limit, GPU, history, update, or installer
  behavior.
- WMI writes are only allowed through the worker's guarded command paths.

## Exit codes

`0` ok, `1` WMI/provider failure, `2` feature absent, `3` CLI timeout,
`4` bad request/mailbox, `5` GPU safety refusal, `6` calibration refusal.

## Snapshot schema 4

Additive field; old apps ignore it, new apps tolerate its absence.

```json
{
  "schema": 4,
  "limitOn": false,
  "desired": true,
  "supported": true,
  "calibration": { "supported": true, "on": false, "startedAt": null }
}
```

- Supported payload, control read OK: `calibration.supported` from
  `uFunctionList` bit 2, `calibration.on` from `uFunctionStatus[1]`,
  `startedAt` always `null` in v1.
- Supported payload, control read failed: `supported: null`, `on: null`.
- Degraded payload (`BatteryControl` missing): `supported: false`,
  `on: null`, `startedAt: null`.
- Guard on `on == true`, never `on != false`.

## Task 1 — Worker firmware layer

Files: `battctl-worker.ps1`.

### Read-Control

Add one helper that makes a single `GetBatteryHealthControlStatus(1, 1, [0,0])`
call and returns a single object (or `$null` on any failure):

- `Ok` (bool)
- `HealthOn` (bool, `uFunctionStatus[0] -eq 1`)
- `CalibrationOn` (bool, `uFunctionStatus[1] -eq 1`)
- `CalibrationSupported` (bool, `([int]$uFunctionList -band 2) -ne 0`)
- `FunctionList` (int), `FunctionStatus` (byte[5])

Return `$null` when the call throws, when `uReturn[0] -ne 0`, or when either
used status byte is outside `0`/`1`. A malformed status byte is unknown, never
"off": every caller must fail closed. Do not reuse the existing `Read-Limit`:
it stays as the non-calibration single-bit helper.

### Firmware mutex

Add `Invoke-FirmwareLocked([scriptblock]$Body)`:

- Mutex name `Global\battctl-firmware`.
- Bounded wait (10 seconds). `AbandonedMutexException` counts as acquired.
- Release and dispose in `finally`.
- Timeout throws a normal exception; callers turn it into exit 1.

Wrap every firmware read-modify-write in it: health `on/off/toggle`, restore,
calibration on/off, and the snapshot/status control read. Keep the 700 ms
read-back sleep inside the lock; the worker's 60-second task cap still fits.

### Commands

Mailbox whitelist (request.txt) adds:

```
calibration:on
calibration:off
calibration:status
```

Do not add them to the worker's `-Action` `ValidateSet`; direct mode remains
`status/on/off/toggle/restore/snapshot/sample/gpu:*`. The CLI and app use the
mailbox. `calibration:on` is app-only at the `battctl.ps1` level, but the worker
still guards it.

### calibration:on

Inside the firmware lock:

1. Provider present (existing `$bc` resolution).
2. `Read-Control` must be non-null.
3. `CalibrationSupported` true, else exit 6.
4. `CalibrationOn` false. If already true: exit 0 with
   `Calibration is already on.` and do not write or reset metadata.
5. `Get-BatteryTelemetry` must report `present -eq $true` and
   `powerOnline -eq $true`. Null or false: exit 6 with the reason.
6. `Write-Calibration $true` (mask 2). Failure: exit 1.
7. Sleep 700 ms, `Read-Control` again. `CalibrationOn` must be true; else
   exit 1 (`wrote calibration on but read-back is ...`).
8. Message: `Battery calibration: ON (firmware cycle running).`

Never write health mode. Never write `desired.txt`.

### calibration:off

Inside the firmware lock, idempotently:

1. Provider present, `Read-Control` non-null. Null: exit 1, no writes.
2. If `CalibrationOn` true: `Write-Calibration $false`, sleep 700 ms,
   `Read-Control` again. If still true or unreadable: exit 1, and do **not**
   restore health mode.
3. With calibration confirmed off, read `desired.txt`. Only `0` or `1` counts;
   anything else means "no saved limit" and health mode is left untouched.
4. If saved state differs from `HealthOn`, `Write-Limit $saved`, sleep 700 ms,
   `Read-Control` again. If restore fails or read-back disagrees: exit 0 with a
   `WARNING:` line saying calibration is off but the saved limit was not
   restored. The app will show this and Retry can call `calibration:off` again.
5. Final message includes both facts: calibration off and either
   `Saved limit restored: ON (80%)` / `OFF (100%)` or `No saved limit to restore.`

### calibration:status

Read-only. Print support, both bits, and saved desired state. Exit 0.
Control unreadable: exit 1. Provider missing: exit 2.

### Health lockout

For `on`, `off`, and `toggle`:

- Read control before the existing `$before` read, inside the firmware lock.
- Control null: keep the existing provider-failure exit path (1). Do not write.
- `CalibrationOn` true: exit 6 with
  `Battery calibration is on. Stop it before changing the charge limit.`
- Wrap the existing write + verify + `Save-DesiredState` sequence in the
  firmware lock.
- Do not change the messages or behavior when calibration is off.

`restore` (direct mode, boot/resume):

- Inside the lock, `Read-Control` first.
- Null: exit 1 `could not read control state for restore`; no write.
- `CalibrationOn` true: exit 0 `skipped: battery calibration is on`; no write.
- Otherwise run the existing desired-state comparison/write/verify.

`snapshot` / `status` are read-only: they report both bits and never refuse.

### Snapshot schema 4

- `schema = 4`.
- Add `calibration = [ordered]@{ supported = ...; on = ...; startedAt = $null }`.
- Supported path: use one `Read-Control` under the firmware lock. Set
  `limitOn` from `HealthOn` when the read succeeded; otherwise `limitOn = null`.
  Keep the existing degraded behavior on provider failure.
- Degraded provider path: `supported = $false`, `on = $null`.
- JSON must stay single-line and Windows PowerShell 5.1 `ConvertTo-Json`
  compatible.

### Header and messages

Update the worker header comment: commands, exit code 6, mutex, snapshot 4.
No user-visible claim of completion.

### Verification

- `powershell.exe` parser check on `battctl-worker.ps1`.
- `powershell.exe -NoProfile -ExecutionPolicy Bypass -File ./build.ps1`
  (app build must still pass; the worker is copied, not compiled).
- Review the diff for: no health write on the calibration paths, no
  `desired.txt` write on calibration paths, every write guarded and
  read-back-verified.

## Task 2 — CLI and installer guards

Files: `battctl.ps1`, new `installer/calibration-guard.ps1`,
`installer/BattCtl.iss`, `battctl-install.ps1`, `uninstall.ps1`,
`installer/unprovision.ps1`, `install-ui.ps1`.

### CLI

`battctl.ps1` accepts `calibration:status` and `calibration:off` only. Do not
accept `calibration:on`. Update the usage string. These go through the existing
mailbox path; no new transport.

### installer/calibration-guard.ps1

Read-only. No writes, no task registration, no mailbox.

- Query `root\wmi` `BatteryControl`.
- If the class is missing: print a warning, exit 0.
- Call `GetBatteryHealthControlStatus(1, 1, [0,0])`. If the call throws or
  `uReturn[0] -ne 0`: print a warning that state is unknown, exit 0.
- If `uFunctionStatus[1] -eq 1`: print a blocking message with recovery text,
  exit 10.
- Otherwise exit 0.
- Recovery text: `Stop calibration in Acer Battery, or run "battctl
  calibration:off" from an elevated prompt, then try again.`
- Must run elevated. It is called only from already-elevated install paths.

### Inno Setup

- Add `..\installer\calibration-guard.ps1` to `[Files]` with
  `Flags: dontcopy` (not installed).
- `PrepareToInstall`: keep the app-mutex message, then extract the guard with
  `ExtractTemporaryFile` and run it with `Exec`/`ShellExec` via
  `powershell.exe -NoProfile -ExecutionPolicy Bypass -File <temp path>`.
  Exit code 10 must return a blocking message and stop setup.
- `InitializeUninstall`: same guard check; `MsgBox` the blocking message and
  return `False` on 10.
- Do not add an auto-stop button in v1.
- Keep the existing silent-install behavior; the guard still runs.

### Source install and uninstall

- `battctl-install.ps1`: after elevation, run the guard next to it (repo path,
  or `installer/calibration-guard.ps1` beside the copied install files) and
  exit 10 before touching tasks/files.
- `uninstall.ps1`: after elevation and before unregistering tasks.
- `installer/unprovision.ps1`: before unregistering tasks (it is already
  elevated; do not self-elevate).
- `install-ui.ps1`: in the elevated branch, before publish/copy/provision.
- Every call site must propagate exit 10 with the guard's message, not swallow
  it.

### Verification

- Parser check all changed scripts.
- `installer/calibration-guard.ps1` run from a normal prompt (read-only path;
  it may print unknown and exit 0 because medium IL cannot read the provider).
- If Inno Setup is installed, compile the installer; otherwise report that
  compilation was skipped.
- `./build.ps1` still passes.

## Task 3 — App data and runtime services

Files: `src/BattCtl.App/Services/SnapshotModel.cs`,
`src/BattCtl.App/Services/BattCtlClient.cs`,
new `src/BattCtl.App/Services/PowerRequest.cs`,
new `src/BattCtl.App/Services/CalibrationSession.cs`,
`src/BattCtl.App/Services/BatteryMonitor.cs`.

### SnapshotModel

`CalibrationInfo` with `supported` (`bool?`), `on` (`bool?`), `startedAt`
(`string?`), plus `Snapshot.Calibration` (`[JsonPropertyName("calibration")]`).
Null means unknown; never treat null as false.

### BattCtlClient

- Command whitelist adds `calibration:on`, `calibration:off`,
  `calibration:status`.
- `BattCtlError` adds `CalibrationRefused`.
- Exit 6 maps to `CalibrationRefused`; the worker message stays intact.
- Existing unknown-code behavior stays safe.

### PowerRequest

Small `IDisposable` wrapper around `PowerCreateRequest`,
`PowerSetRequest(SystemRequired)`, `PowerClearRequest`, `CloseHandle`.

- `Acquire()` returns bool; false when the API fails.
- `Release()` is idempotent and never throws.
- `Dispose()` releases.
- `POWER_REQUEST_CONTEXT` with `Version = 0`, simple reason string. Correct
  x64 layout and `SetLastError` handling.
- No display request, no power-policy changes.

### CalibrationSession

In-memory only. No file. Observed phases:

```
Unknown, ChargingToFull, Discharging, Recharging, FullAfterDischarge
```

- `Begin(bool startedLocally)` starts observation; `startedLocally` false when
  the cycle was already active at app launch.
- `Observe(int? percent, BatteryState state, bool? powerOnline)` updates:
  - discharge observed: `SawDischarge = true`, phase `Discharging`
  - charging after a discharge: `SawRecharge = true`, phase `Recharging`
  - percent <= 10 while discharging: `SawLow = true`
  - percent == 100 and `NotCharging` after low + recharge:
    `FullAfterDischarge`
  - 100% before any discharge: `ChargingToFull`
  - unknown percent/state: keep the last phase but do not add evidence
- `ResetEvidence()` on sleep/resume, AC loss, app restart, or any calibration
  off->on transition. It clears all booleans and sets phase `Unknown`. Later
  observations may re-infer the current phase but must never produce
  `FullAfterDischarge` without a complete, gap-free observed sequence.
- `End()` clears the session.
- Do not claim capacity improvement or a verified completion.

### BatteryMonitor fixes

- Add `Present` to `BatteryReading`. Set it true only when a battery report or
  battery WMI data actually exists; `HasValue` keeps its current meaning (a
  read happened). A `HasValue = true` reading with no battery must not make
  the app claim a battery.
- Move the percent capacity fallback after the `PowerManager` try/catch so it
  also runs when `RemainingChargePercent` returns `null`, not only when it
  throws.
- Add an event `Resumed` (or equivalent) raised when the timer detects a sleep
  wall-clock gap. It must fire on the UI thread after the forced refresh.
- Do not change visible behavior outside these fixes.

### Verification

- `./build.ps1` passes with no new warnings.
- No UI changes in this task.

## Task 4 — App state, guards, and lifecycle

Files: `src/BattCtl.App/ViewModels/MainViewModel.cs`,
`src/BattCtl.App/Services/TrayService.cs`,
`src/BattCtl.App/Services/UpdateService.cs`,
`src/BattCtl.App/App.xaml.cs`,
`src/BattCtl.App/MainWindow.xaml.cs`.

### MainViewModel properties

Expose at least:

```
IsCalibrationSupported   bool
IsCalibrationActive      bool   // snapshot.Calibration.On == true
ShowCalibrationCard      bool   // supported == true
IsCalibrationPending     bool
CanStartCalibration      bool   // supported && !active && battery present && AC true
CalibrationPercentText   string
CalibrationStateText     string
CalibrationPhaseStep     int    // 0 none, 1 charge, 2 discharge, 3 recharge, 4 full
CalibrationPhaseLabel    string
CalibrationNote          string? // "Started outside this app session..."
CalibrationWarningText   string?
CalibrationWarningIsError bool
CalibrationStopLabel     string
CalibrationFullAfterDischarge bool
CalibrationSavedLimitNote string
```

`IsCalibrationActive` must be `On == true` only. All properties raise on
snapshot/telemetry changes.

### Start

`RequestCalibrationStartAsync()`:

1. Refuse unless `CanStartCalibration` and no pending operation.
2. Acquire the power request **before** sending `calibration:on`. If acquire
   fails, refuse start with an error and send nothing.
3. Send `calibration:on`, then refresh the snapshot.
4. If `Calibration.On == true`: `CalibrationSession.Begin(startedLocally:true)`
   and clear the message.
5. Otherwise release the power request and show the worker message / refusal.

### Stop

`StopCalibrationAsync(string? reason = null)`:

- Guard against reentry.
- Send `calibration:off`, then refresh the snapshot.
- If calibration is still on: keep the power request while AC is present, show
  `Calibration is still on. Stop it again or run battctl calibration:off.`, do
  not clear the session.
- If off: release the power request, end the session, and if `Desired` differs
  from the confirmed `LimitOn`, show the worker's restore warning as an error.
- On timeout/exception: refresh once before deciding; never assert failure.
  Keep the request held unless a fresh snapshot confirms calibration is off.

### Limit guards

- `LimitToggleEnabled` includes `!IsCalibrationActive`.
- `RequestLimitChangeAsync`, `ToggleLimitFromTrayAsync`, and
  `ReapplySavedLimitAsync` early-return with a clear message while calibration
  is active. The worker remains the enforcement point (exit 6).

### Monitoring and snapshots

- Subscribe to the battery monitor's sleep/resume event: reset session evidence,
  force telemetry refresh, refresh the snapshot, and reacquire the power request
  only if calibration is still on and AC is present.
- While calibration is active, run a 60-second `DispatcherQueueTimer` that calls
  `RefreshAsync()` and force one refresh on phase/AC/resume edges. Stop the
  timer when calibration ends or the view model is disposed.
- AC handling from telemetry:
  - `PowerOnline == false`: release the power request immediately.
  - two consecutive confirmed `false` readings while calibration is active:
    call `StopCalibrationAsync("The power adapter was disconnected.")` once per
    cycle. Reset the streak on `true`.
  - `PowerOnline == null`: release the request, never auto-write.
- Do not auto-start anything.

### Limit text

While calibration is active, the charge-limit projections must say the limit is
paused, not that charging stops at 80%. Keep the last confirmed limit value.

### Tray

- `TrayTooltip` includes the calibration state, e.g.
  `78% · calibrating (discharging)`, never a completion claim.
- `TrayService` gains:
  - `SetCalibrationActive(bool)` and `SetLimitEnabled(bool)`
  - `CalibrationStopRequested` and `CalibrationOpenRequested` events
  - menu item `Open calibration` (always) and `Stop calibration` (enabled only
    while active)
  - limit toggle item disabled while calibration is active
- `App` wires:
  - stop -> show window, `await ViewModel.StopCalibrationAsync()`
  - open -> show window, navigate to Health
  - state changes -> update menu flags.

### Update guard

- `UpdateService` gets a `Func<bool>? CalibrationActiveProvider`.
- `App.OnLaunched` sets it to `() => ViewModel.IsCalibrationActive`.
- `InstallAsync` hard-refuses when true: `State = UpdateState.Ready`,
  `Message = "Stop battery calibration before installing an update."`,
  `MessageIsError = true`, return. Check and download may continue.

### Quit

Replace the immediate exit with an async, calibration-aware path:

- Calibration inactive: existing teardown.
- Calibration active: one `ContentDialog` on the main window's `XamlRoot`:
  - Primary: `Stop calibration and quit`
  - Secondary: `Leave calibration on and quit`
  - Close: `Keep BattCtl running`
- Primary awaits `StopCalibrationAsync`; if a fresh snapshot still shows
  calibration on, show an error dialog and keep the app running. If verified
  off, tear down.
- Secondary tears down; firmware keeps calibrating; idle-sleep prevention
  ends with the process.
- Guard against double invocation. Dispose releases the power request.

### MainWindow

`UpdateSampling` must keep the 1 Hz battery monitor running while calibration
is active even when the window is hidden or minimized. Keep the existing
behavior otherwise.

### Verification

- `./build.ps1` passes.
- No firmware writes in this task.
- Inspect the diff for every guard: start, stop, limit, update, quit, restore.

## Task 5 — Health and Dashboard UI

Files: `src/BattCtl.App/Views/HealthPage.xaml`,
`src/BattCtl.App/Views/HealthPage.xaml.cs`,
`src/BattCtl.App/Views/DashboardPage.xaml`,
`src/BattCtl.App/Views/DashboardPage.xaml.cs`,
`src/BattCtl.App/MainWindow.xaml.cs` if navigation wiring is needed.

Use the approved design. Do not add a fifth navigation item.

### Health card

- A `Battery calibration` card on the Health page, visible only when
  `ShowCalibrationCard`.
- Idle: short explanation, `Prepare calibration` button, saved-limit note.
- Inline confirmation (no modal): four short safety lines, one
  `I understand` checkbox, `Start calibration` and `Cancel` buttons. The start
  button is enabled only when the checkbox is checked and
  `CanStartCalibration` is true. The checklist must say AC must stay connected,
  the cycle takes 12+ hours, sleep/shutdown interrupts it, the cycle is stopped
  manually, and unplugging AC stops calibration automatically.
- Active:
  - Header `Calibration is running` (or equivalent, no completion claim).
  - Live percent and battery state.
  - Three-step stepper: `Charge to 100%`, `Discharge`,
    `Recharge to 100%`; only the current step uses the accent.
  - Caption `Phases are inferred from battery readings.`
  - `CalibrationNote` when the cycle started outside this session.
  - Warning `InfoBar` bound to `CalibrationWarningText` (AC lost, low battery,
    stop failure, restore failure).
  - Stop button bound to `CalibrationStopLabel`.
  - `CalibrationFullAfterDischarge`: `100% reached after an observed discharge.
    Firmware calibration is still on. Stop calibration to restore the saved
    charge limit.`
- Unsupported (`ShowCalibrationCard == false`): no card.
- Accessibility: `AutomationProperties.Name` for the phase/percent group, clear
  tab order, no repeating animation.

### Dashboard

- While `IsCalibrationActive`, the limit card shows
  `Paused while battery calibration is running`, the toggle is disabled, and a
  `View calibration` button navigates to Health. No huge banner.

### Copy rules

- Never `complete`, `completed`, `success`, `optimized`, `restored capacity`,
  `last checked`, or a synthetic calibration percentage.
- Only describe observed battery readings and firmware state.

### Verification

- `./build.ps1` passes.
- Visual check via app launch if possible; otherwise report which states were
  not visually verified. Never run calibration to test the UI.

## Task 6 — Docs, README, version

Files: `README.md`, `docs/UI-ARCHITECTURE.md`,
`docs/UPDATE-INSTALLER-SPEC.md`, `Directory.Build.props`,
`docs/CALIBRATION-FEATURE-SPEC.md`.

- README: feature summary, 12+ hour warning, AC requirement, manual stop,
  `battctl calibration:status` / `calibration:off`, installer/update/uninstall
  blocking behavior, no completion claim.
- `UI-ARCHITECTURE.md`: schema 4 calibration field, new commands, exit 6,
  firmware mutex, worker-owned stop/restore.
- `UPDATE-INSTALLER-SPEC.md`: calibration guard in installer, update, source
  install, and uninstall.
- Bump `Directory.Build.props` to `1.5.0`.
- Keep the spec status line accurate.
- The release gate passed on 2026-11-30 with one supervised full cycle.

## Manual verification before release

Read-only:

- `battctl calibration:status` shows support and both bits.
- Snapshot JSON parses with `schema: 4` and the calibration object.
- Medium IL cannot read `BatteryControl`; the worker still returns a degraded
  snapshot.

One supervised real cycle (attended, AC connected, recovery commands ready):

- Record both bits, initial charge, discharge on AC, low point, recharge,
  whether health stays cleared, whether calibration auto-clears, total
  duration, explicit stop, and desired-limit restoration.
- Short high-charge sessions for crash, sleep/resume, reboot, AC loss,
  installer refusal, and power-request cleanup. Do not test these near 0%.
- Do not deliberately unplug, hibernate, or shut down near 0%.
- If the cycle reaches 0% and powers off, leaves calibration stuck, or restores
  health mode during calibration, stop the release and investigate.

## Acceptance result (2026-11-30)

One clean supervised cycle on AC:

- Charge to 100%, discharge 93% → 3% on AC, firmware turnaround at 3%, recharge
  to 100% `NotCharging`.
- The saved limit stayed ON (`limitSet: true`) throughout; no hibernate and no
  unintended calibration stop.
- `cycleCount` moved 46 → 47; the reported full-charge capacity moved
  45738 → 46369 mWh.
- The app showed the `FullAfterDischarge` message; the stop was confirmed; both
  firmware bits were verified; the saved 80% limit was restored.
- Windows critical-battery prerequisite: the AC critical-battery action was
  temporarily set to "Do nothing" for the cycle and restored to Hibernate
  afterward. The app never changes power policy.
- The earlier sleep incident is covered by the external-end convergence fix:
  the saved limit was restored and the stale warning cleared after resume.

## Non-goals (v1)

- Completion, capacity-improvement, or "Last checked" claims.
- Rich local session history, before/after reports, History integration.
- ETA, synthetic progress percentage, 18-state presentation model.
- `calibration:on` in the CLI.
- A dedicated navigation page.
- Guaranteed sleep prevention across logoff or fast user switching.
- Auto-stop during uninstall.
