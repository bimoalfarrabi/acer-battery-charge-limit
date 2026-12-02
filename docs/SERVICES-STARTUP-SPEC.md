# Services & Startup management

Status: approved implementation specification.

## Scope and invariants

Add a `Services & Startup` page to the WinUI app. It manages three existing BattCtl scheduled tasks, Windows startup entries, and Windows service startup types.

The app remains a medium-integrity, unpackaged process. It must not request elevation and must not call WMI, `sc.exe`, `Set-Service`, `Enable-ScheduledTask`, or `Disable-ScheduledTask` for writes. The app may read public operating-system state directly. Every task or service write goes through the existing nonce mailbox and a SYSTEM task running `battctl-worker.ps1`.

Startup-app enable and disable is the exception required by Windows: write only the per-user `StartupApproved` overlay under HKCU. This is the same mechanism Task Manager uses, works for HKLM Run entries at medium integrity, and must not edit HKLM Run, delete Run values, delete shortcuts, or launch the target executable.

All management operations are reversible. A failed write or read-back mismatch rolls back the original value where possible, then refreshes the page from the operating system. The UI never treats a requested state as authoritative until a read-back confirms it.

## UX

### Navigation and page layout

Add a fifth `NavigationViewItem` after Settings:

```xml
<NavigationViewItem Content="Services & Startup" Tag="ServicesStartup">
    <NavigationViewItem.Icon>
        <FontIcon Glyph="&#xE713;" />
    </NavigationViewItem.Icon>
</NavigationViewItem>
```

Use the existing Settings page visual language:

- page root `ScrollViewer`, `StackPanel Padding="24" Spacing="16"`;
- page title `Services & Startup` with `TitleTextBlockStyle`;
- sections in `CardBorderStyle` cards;
- row names in `BodyStrongTextBlockStyle`;
- metadata and explanations in `CaptionSecondaryTextBlockStyle`;
- `ToggleSwitch` for state changes;
- a small per-row `ProgressRing` while a mailbox write is pending;
- `InfoBar` for errors, warnings, confirmations, and successful outcomes;
- `ValueFade.SetText` for state and metadata changes;
- no modal `ContentDialog` for these operations.

The page has one top-level refresh button. A refresh reads all three groups concurrently where the operating-system APIs permit it, but it never writes anything. Mailbox calls remain serialized by `BattCtlClient`.

### Page header and global states

The header contains:

- title `Services & Startup`;
- caption `Manage background tasks, startup apps, and service startup without opening Task Manager or Services.`;
- `RefreshButton` with content `Refresh`;
- `RefreshProgressRing`, visible only while the initial or explicit refresh is reading;
- `ManagementInfoBar`, closable, for read errors and operation outcomes.

Loading state:

- keep the page title and refresh button visible;
- show `Loading background tasks and Windows settings...` in `ManagementLoadingText`;
- hide the three lists until their first read has completed;
- do not show fake rows or zero counts.

Error state:

- preserve any group that loaded successfully;
- show the failed group as `Could not read this section.` with a `Try again` button or the global Refresh button;
- show the exception category, not a stack trace;
- leave all controls in the failed group disabled;
- never infer that a missing read means disabled.

Empty state:

- background tasks: `BattCtl background tasks were not found. Re-run the installer to restore them.`;
- startup apps: `No startup entries were found.`;
- services after filtering: `No services match this view.`;
- a missing entry is not an error if the group itself was read successfully.

### BattCtl background tasks card

Card title: `BattCtl background tasks`.

Caption: `These tasks run the battery worker and history sampler as SYSTEM. The BattCtl task is the app's privileged path.`

Show exactly these rows, in this order:

1. `BattCtl`, description `Runs the privileged battery worker when the app sends a request.`
2. `BattCtlHistory`, description `Records one battery history sample every five minutes.`
3. `BattCtlResume`, description `Re-applies the saved limit at startup and after resume.`

Each row contains:

- task display name;
- description;
- `Enabled` or `Disabled` state and the Scheduler state (`Ready`, `Running`, or `Unknown`);
- a `ToggleSwitch` named by the task row, with `OnContent="On"` and `OffContent="Off"`;
- a row `ProgressRing` while the change is pending;
- a read-only reason when the task does not exist or cannot be changed.

`BattCtl` disable is a high-risk operation. When the user toggles it off, immediately restore the switch to On and open an inline Warning `InfoBar` containing:

> BattCtl is the privileged path used by this app. Turning it off stops charge-limit, GPU, calibration, and service changes until it is enabled again. Disable it anyway?

Buttons are `Disable BattCtl` and `Keep BattCtl enabled`. The first button is enabled only when the hidden recovery task `BattCtlRecovery` exists and is enabled. This guard makes recovery possible without UAC. `BattCtlHistory` and `BattCtlResume` use the same inline confirmation only for disabling `BattCtlResume`; disabling the history sampler is low risk but still shows the pending state and an outcome.

The UI must never show a successful disabled state until the task read-back reports `Enabled == false`. Re-enabling `BattCtl` uses the recovery task path described below, because a disabled `BattCtl` task cannot be triggered to process its own enable command.

### Windows startup apps card

Card title: `Windows startup apps`.

Caption: `These entries run when you sign in. Changes use Windows' per-user StartupApproved setting and do not remove the original entry.`

Use a `ListView` named `StartupAppsList`. Sort by friendly name, then source, case-insensitively. Each row contains:

- friendly name;
- executable or resolved shortcut target, wrapped and ellipsized only after the full path is accessible through the AutomationProperties name;
- source text: `Current user`, `All users (64-bit)`, `All users (32-bit)`, `Current user Startup folder`, or `All users Startup folder`;
- enabled state (`Enabled`, `Disabled`, `Blocked by policy`, or `Unknown`);
- a `ToggleSwitch` when `CanToggle` is true;
- `Read-only` and the reason when it cannot be changed.

Do not display or expose raw registry paths as the primary label. Put the exact registry value name or shortcut filename in the accessible name and in a secondary caption when it differs from the friendly name.

The list must include entries from all five sources even when their current approval value is absent. An absent `StartupApproved` value means enabled for this view. The page must not hide a disabled entry merely because its Run value is still present.

No confirmation is required for ordinary startup-app changes because they write only the current user's reversible approval overlay. The row moves optimistically only after the registry write has verified successfully. On failure, restore the previous byte array and put the switch back.

### Windows services card

Card title: `Windows services`.

Caption: `Only Automatic and Manual startup types can be changed. The service is not started or stopped by this page.`

Controls:

- `ShowMicrosoftServicesCheckBox`, unchecked by default;
- `ServicesList`;
- a caption explaining that protected, unknown, disabled, driver, and Microsoft services are read-only;
- an inline empty-state text named `ServicesEmptyText`.

Default list behavior:

- show non-Microsoft Win32 services whose StartType is Automatic or Manual;
- sort Automatic services first, then Manual services, then display name;
- show automatic services first because they are the primary startup-management use case;
- include a disabled/read-only row for a non-Microsoft service with an unsupported start type only when the user checks `ShowMicrosoftServicesCheckBox` or when the row was explicitly selected by a refresh result;
- Microsoft services are enumerated, but hidden by default to keep the page focused and safe.

Each service row contains:

- display name and service name in a caption;
- publisher, executable path, current service state (`Running`, `Stopped`, or `Unknown`), and `Automatic`, `Automatic (delayed)`, or `Manual`;
- a `ToggleSwitch` whose On state means Automatic and Off means Manual;
- a row `ProgressRing` while the SYSTEM command is pending;
- `Read-only` and a concrete reason for denied, protected, unknown, disabled, or unsupported services.

Every service change requires an inline Warning confirmation before the command is sent:

> Changing the startup type for <display name> can stop a device, network feature, or application from working after sign-in. Set it to <Automatic or Manual>?

Buttons are `Change startup type` and `Cancel`. The switch remains at the confirmed value until the user confirms. There is no stop/start button and no `Disabled` option.

### Read-only rules visible in the UI

The following are always read-only:

- missing tasks or services;
- a task when the worker cannot confirm its existence;
- a startup approval value with an unknown first byte;
- a startup item marked policy-disabled (`0x07`);
- duplicate startup-folder names where the per-user approval key cannot identify which folder entry Windows will apply;
- service start types other than Automatic or Manual;
- Microsoft services, protected services, services with unknown publisher, and services in the deny-list;
- any row after a failed refresh until the next successful read.

The UI must never offer `Disabled` as a service target, edit a service binary path, start or stop a service, delete a startup registry value, delete a startup shortcut, write an HKLM key, or offer an elevation button.

## Data model and read paths

Put shared records and enums in `src/BattCtl.App/Services/ServicesStartupModels.cs`. Put operating-system reads and startup approval writes in `src/BattCtl.App/Services/WindowsManagementService.cs`. Keep the existing `StartupService` as the compatibility facade used by the Settings page, but extend it to use the same approval rules.

### Records and enums

Use these exact public types in the `BattCtl.App.Services` namespace:

```csharp
public enum StartupSource
{
    CurrentUserRun,
    LocalMachineRun64,
    LocalMachineRun32,
    CurrentUserStartupFolder,
    CommonStartupFolder,
}

public enum StartupApprovalState
{
    Enabled,
    Disabled,
    PolicyDisabled,
    Unknown,
}

public sealed record StartupAppInfo(
    string Id,
    string FriendlyName,
    string ExecutablePath,
    string CommandLine,
    string SourceDisplay,
    StartupSource Source,
    string RegistryOrFileName,
    StartupApprovalState ApprovalState,
    bool IsEnabled,
    bool CanToggle,
    string? ReadOnlyReason);

public sealed record BattCtlTaskInfo(
    string Name,
    string Description,
    bool Exists,
    bool Enabled,
    string SchedulerState,
    int? LastTaskResult,
    bool IsRecoveryTask,
    bool CanToggle,
    string? ReadOnlyReason);

public enum ServiceStartType
{
    Unknown,
    Boot,
    System,
    Automatic,
    Manual,
    Disabled,
}

public sealed record WindowsServiceInfo(
    string Name,
    string DisplayName,
    string Description,
    string Publisher,
    string ExecutablePath,
    ServiceStartType StartType,
    bool IsDelayedAutoStart,
    string ServiceState,
    bool IsMicrosoft,
    bool IsProtected,
    bool CanToggle,
    string? ReadOnlyReason);

public sealed record ServicesStartupSnapshot(
    IReadOnlyList<BattCtlTaskInfo> Tasks,
    IReadOnlyList<StartupAppInfo> StartupApps,
    IReadOnlyList<WindowsServiceInfo> Services,
    DateTimeOffset ReadAt);
```

`StartupAppInfo.Id` is a stable string formed as `<source-token>|<registry-or-file-name>`, where source tokens are `hkcu-run`, `hklm-run64`, `hklm-run32`, `user-startup`, and `common-startup`. It is an identity only, not a command line.

`WindowsServiceInfo.IsMicrosoft` is true when the executable publisher is Microsoft or the executable is a Windows service host under `%WINDIR%`. Unknown publisher is not treated as non-Microsoft and is read-only.

### `WindowsManagementService` API

Implement these methods. All are read-only except `SetStartupApproval`, which writes only HKCU.

```csharp
public sealed class WindowsManagementService
{
    public IReadOnlyList<BattCtlTaskInfo> ReadBattCtlTasks();
    public IReadOnlyList<StartupAppInfo> ReadStartupApps();
    public IReadOnlyList<WindowsServiceInfo> ReadServices();
    public ServicesStartupSnapshot ReadSnapshot();
    public void SetStartupApproval(StartupAppInfo item, bool enabled);
}
```

`ReadSnapshot` may call the three readers in parallel, but each reader must return a complete list or a group-specific exception. Do not make one failed service query hide startup apps or task state.

#### Scheduled task read path

Read only the four fixed task names through the `Schedule.Service` COM API at the root folder:

- `BattCtl`;
- `BattCtlHistory`;
- `BattCtlResume`;
- `BattCtlRecovery`.

For each task, read `Enabled`, `State`, and `LastTaskResult`. Map Scheduler states 0 through 4 to `Unknown`, `Disabled`, `Queued`, `Ready`, and `Running`. `BattCtlRecovery` is returned with `IsRecoveryTask = true` but is not rendered as a user-facing row.

A missing task returns `Exists = false`, `CanToggle = false`, and a read-only reason. COM read failure throws a group-specific exception; it must not be converted to `Enabled = false`.

#### Startup registry and folder read path

Enumerate exactly these sources:

1. `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.
2. `HKLM\Software\Microsoft\Windows\CurrentVersion\Run` using the 64-bit registry view.
3. `HKLM\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run`.
4. `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup`.
5. `%ProgramData%\Microsoft\Windows\Start Menu\Programs\Startup`.

For Run values, preserve the original command line and extract the first executable path after environment-variable expansion. For `.lnk` files, resolve the target and arguments with the Shell Link COM interface. For non-link files, display the file path and use its file name as the fallback friendly name. Use `FileVersionInfo.FileDescription`, then `ProductName`, then the registry value name or file stem for the friendly name.

Read approval overlays only from the current user's hive:

- Run and HKLM Run64 map to `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run`;
- HKLM Run32 maps to `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32`;
- both Startup folders map to `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder`.

Approval values are 12-byte arrays. Interpret the first byte as follows:

- `0x02`: enabled;
- `0x03`: disabled;
- `0x07`: blocked by policy, read-only;
- any other first byte or wrong length: unknown, read-only.

If no approval value exists, report enabled. When a startup folder item with the same filename exists in both user and common folders, mark both entries ambiguous and read-only because one StartupFolder approval value cannot safely identify the intended source.

`SetStartupApproval` must:

1. reject an item that is not from the current user's Run or Startup folder sources;
2. reject policy-disabled, ambiguous, or non-toggleable items;
3. open or create only the mapped HKCU StartupApproved key;
4. copy the old byte array, or create 12 zero bytes when absent;
5. set byte 0 to `0x02` for enable or `0x03` for disable, clear bytes 1 through 3, and preserve bytes 4 through 11;
6. verify the same first byte by reading the key again;
7. restore the original value or delete the newly created overlay if verification fails.

Never delete or rewrite the originating Run value or startup-folder file.

#### Service read path

Use the native Service Control Manager APIs, with no new NuGet package:

- `OpenSCManagerW` with `SC_MANAGER_ENUMERATE_SERVICE`;
- `EnumServicesStatusExW` with `SC_ENUM_PROCESS_INFO`, `SERVICE_WIN32`, and `SERVICE_STATE_ALL`;
- skip driver entries and per-user service instances; retain Win32 own-process and shared-process services;
- `OpenServiceW` with query-config and query-status access;
- `QueryServiceConfigW` for StartType and ImagePath;
- `QueryServiceConfig2W` level 1 for Description and level 3 for delayed-auto-start;
- `QueryServiceStatusEx` for current state.

Read publisher and product metadata with `FileVersionInfo` after expanding the service ImagePath and extracting its executable. Do not execute the path. A path with arguments must remain available in the record as the original command line if needed for diagnostics, but `ExecutablePath` is only the resolved executable.

Map service Start values 0, 1, 2, 3, and 4 to Boot, System, Automatic, Manual, and Disabled. Only 2 and 3 are legal mutation targets. Preserve `DelayedAutoStart` when changing Automatic to Manual or back to Automatic.

## Privileged protocol changes

The mailbox envelope remains unchanged:

```text
request.txt: <nonce>|<command>
result.txt: <nonce>|<exitcode>
<payload line 1>
<payload line 2>
```

Commands are UTF-8, no BOM, one line, and contain no `|`. Existing commands and exit codes 0 through 6 keep their current meanings. The CLI `battctl.ps1` does not expose the new management commands.

### New command strings

Task commands use exact task names and are accepted only for these names:

```text
task:enable:BattCtl
task:disable:BattCtl
task:enable:BattCtlHistory
task:disable:BattCtlHistory
task:enable:BattCtlResume
task:disable:BattCtlResume
```

Service commands use a Base64URL-encoded UTF-8 service name. Padding is omitted. The grammar is:

```text
service:auto:<base64url-service-name>
service:manual:<base64url-service-name>
```

Examples:

```text
service:auto:QUNDSHZj
service:manual:YnJhdmU
```

The worker decodes the name, looks up the exact service name, and never accepts a display name, executable path, wildcard, or PowerShell expression. A malformed Base64URL field is exit 4.

The recovery task is a trigger-only helper. The app still writes the normal nonce-tagged request, but it triggers `BattCtlRecovery` instead of `BattCtl`. Its action is `battctl-worker.ps1 -Action recovery`, which reads the mailbox request, accepts only this exact command, and emits the normal nonce-tagged response:

```text
task:enable:BattCtl
```

It exists only to recover a disabled `BattCtl` task. It does not accept service commands or arbitrary task names. It must not use the normal direct-action path, because direct mode has no mailbox nonce and cannot report a result to the app.

### New exit code

Add exit code **7**, `ManagementRefused`, to the existing fixed contract:

| Code | Meaning |
|---:|---|
| 7 | A management request names an unknown, denied, protected, unsupported, or self-disable-unsafe task or service. No write was attempted. |

Reuse exit code 4 for malformed command syntax or invalid Base64URL, exit code 1 for provider/API/write/read-back/rollback failures, and exit code 0 for an idempotent or successful change. Do not reuse exit code 5, which already specifically means a GPU safety refusal.

### Payload line formats

Successful task mutation emits exactly one payload line:

```text
TASK|<task-name>|<enabled>|<scheduler-state>
```

`<enabled>` is `1` or `0`. `<scheduler-state>` is `Unknown`, `Disabled`, `Queued`, `Ready`, or `Running`.

Successful service mutation emits exactly one payload line:

```text
SERVICE|<base64url-service-name>|<start-type>|<service-state>
```

`<start-type>` is `Automatic` or `Manual`. `<service-state>` is `Running`, `Stopped`, `StartPending`, `StopPending`, `ContinuePending`, `PausePending`, `Paused`, or `Unknown`.

A refusal emits exactly one payload line:

```text
REFUSED|<kind>|<base64url-id>|<reason-code>|<human-message>
```

`<kind>` is `task` or `service`. `<base64url-id>` is the task name or service name encoded as UTF-8. `<reason-code>` is one of `unknown`, `denied`, `protected`, `unsupported`, `recovery-missing`, or `self-disable`. The human message is plain English and must not contain `|` or newlines.

A failure emits one line beginning with `ERROR|`:

```text
ERROR|<phase>|<human-message>
```

`<phase>` is `read`, `write`, `verify`, or `rollback`. The worker must not include a PowerShell stack trace in the mailbox payload.

### Worker functions

Add these functions to `battctl-worker.ps1` before the BatteryControl provider is opened:

- `Get-ManagementTaskDefinition` returns the fixed allow-list and descriptions.
- `Get-ManagementTaskState` reads one fixed task using ScheduledTasks cmdlets and returns enabled/state/result.
- `Set-ManagementTaskEnabled([string]$name, [bool]$enabled)` validates the allow-list, checks the recovery task before disabling `BattCtl`, changes only Enabled, verifies it, and rolls back the original state on failure.
- `Get-ManagementServiceMetadata([string]$name)` decodes and validates the name, reads the service config, applies the deny policy, and returns the original StartType, delayed flag, publisher, and protection state.
- `Set-ManagementServiceStartType([string]$name, [string]$target)` validates target `auto` or `manual`, applies the deny policy again inside SYSTEM, changes only StartType, verifies it, and restores the original StartType if verification or the write fails.
- `Decode-Base64UrlUtf8([string]$value)` performs strict Base64URL decoding with no command execution.
- `Invoke-ManagementCommand([string]$command)` dispatches the six fixed task commands and the two service command forms, then always terminates with `Emit` or `Direct-Exit`.
- `Invoke-RecoveryCommand` reads the mailbox request in `-Action recovery` mode, validates the nonce and exact command `task:enable:BattCtl`, verifies `BattCtlRecovery` is enabled, enables `BattCtl`, verifies it, and emits the result.

Add `task:*` and `service:*` to the mailbox parser allow grammar. Do not use a broad `StartsWith` check without validating the fixed task name or decoded service policy. Dispatch management commands before the `$bc` lookup, just as GPU commands are dispatched before BatteryControl. A management command must never fall through to charge-limit code.

For the recovery mode, add `recovery` to the direct-action `ValidateSet`, but branch it before the normal mailbox parser and make it a mailbox-consuming mode as described above. The recovery action must not run the normal restore path or the normal BatteryControl command dispatch.

### Recovery task installation

Add a hidden, on-demand SYSTEM task named `BattCtlRecovery` in `battctl-install.ps1`:

- action: `powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\battctl\battctl-worker.ps1" -Action recovery`;
- principal: SYSTEM, ServiceAccount, highest run level;
- execution time limit: 60 seconds;
- MultipleInstances IgnoreNew;
- grant Interactive Users run permission using the same SDDL helper already used for the three existing tasks;
- leave it enabled;
- never show it as a user-facing background task.

Remove `BattCtlRecovery` in both `uninstall.ps1` and `installer/unprovision.ps1`. Re-running the installer must recreate and enable it.

## `BattCtlClient` additions

Keep `SendCommandAsync` unchanged for the existing command set. Add these methods:

```csharp
public Task<BattCtlResult> SetBattCtlTaskEnabledAsync(
    string taskName,
    bool enabled,
    CancellationToken cancellationToken);

public Task<BattCtlResult> SetServiceStartTypeAsync(
    string serviceName,
    ServiceStartType target,
    CancellationToken cancellationToken);
```

`SetBattCtlTaskEnabledAsync` validates the fixed task names. For `BattCtl` enable, it writes `task:enable:BattCtl` and triggers `BattCtlRecovery`; for every other operation it triggers `BattCtl`. For disabling `BattCtl`, it triggers `BattCtl` and relies on the current worker run to finish and publish the result before future requests are affected. The client must not trigger a disabled `BattCtl` task for an enable request.

`SetServiceStartTypeAsync` accepts only `Automatic` and `Manual`, encodes the exact service name as Base64URL UTF-8, and sends `service:auto:<id>` or `service:manual:<id>` through `BattCtl`.

Refactor the private request path to accept a trigger task name instead of hard-coding `BattCtl`. Keep the mailbox mutex, nonce validation, result stability check, timeout, and retry behavior unchanged.

Map exit 7 to a new `BattCtlError.ManagementRefused`. Keep the worker payload message in `BattCtlException.Message`. Existing old workers return exit 4 for these commands, and the existing outdated-worker message must be shown rather than treating that as a successful state.

## File-by-file change list

### Add `src/BattCtl.App/Services/ServicesStartupModels.cs`

Add the records and enums listed in the data-model section. Keep all JSON, registry, and operating-system types out of the page code-behind.

### Add `src/BattCtl.App/Services/WindowsManagementService.cs`

Implement task reads through Schedule.Service, SCM service enumeration and config reads, startup-source enumeration, Shell Link resolution, approval-byte interpretation, and transactional HKCU StartupApproved writes. This class must never write HKLM, service config, scheduled-task config, startup Run values, or files in Startup folders.

### Modify `src/BattCtl.App/Services/StartupService.cs`

Keep `IsEnabled()` and `SetEnabled(bool)` for the existing Settings card. Change them to use the effective `BattCtl.App` approval state:

- enabling ensures the existing HKCU Run value points to the current executable and writes HKCU StartupApproved Run byte 0 to `0x02`;
- disabling preserves the HKCU Run value and writes byte 0 to `0x03`;
- both operations verify the result and throw on failure;
- no method deletes the Run value.

Expose an internal helper so `WindowsManagementService` uses the same approval-byte implementation and source mapping.

### Add `src/BattCtl.App/ViewModels/ServicesStartupViewModel.cs`

Own page state, loading and error flags, the current snapshot, the Microsoft-service filter, pending IDs, inline confirmation state, and outcome messages. It must expose:

- `Tasks`, `StartupApps`, and `Services` filtered for display;
- `IsLoading`, `HasError`, `ErrorMessage`, `HasOutcomeMessage`, `OutcomeMessage`, and `OutcomeIsError`;
- `ShowMicrosoftServices`;
- `RefreshAsync()`;
- `RequestTaskChangeAsync(BattCtlTaskInfo, bool)`;
- `RequestStartupChange(StartupAppInfo, bool)`;
- `RequestServiceChange(WindowsServiceInfo, ServiceStartType)`;
- `ConfirmPendingChange()` and `CancelPendingChange()`;
- per-row `IsPending(id)` and `CanChange(...)` helpers.

Use optimistic UI only for the visual pending state. On every completion, refresh the affected group and use the verified operating-system value. Do not keep a desired state cache for tasks or services.

### Add `src/BattCtl.App/Views/ServicesStartupPage.xaml`

Create the page and named elements:

- `RefreshButton`;
- `RefreshProgressRing`;
- `ManagementLoadingText`;
- `ManagementInfoBar`;
- `TaskList` and `TaskEmptyText`;
- `StartupAppsList` and `StartupAppsEmptyText`;
- `ShowMicrosoftServicesCheckBox`;
- `ServicesList` and `ServicesEmptyText`;
- `ServiceConfirmationInfoBar`;
- `ServiceConfirmationMessage`;
- `ConfirmServiceChangeButton`;
- `CancelServiceChangeButton`.

Use `ListView.ItemTemplate` rows with `ToggleSwitch`, `ProgressRing`, `ValueFade`-compatible text targets, and AutomationProperties names containing the item name, source, and current state. Bind only state and visibility properties; let code-behind synchronize InfoBars and confirmation content, matching SettingsPage.

### Add `src/BattCtl.App/Views/ServicesStartupPage.xaml.cs`

Subscribe and unsubscribe to the view model on Loaded and Unloaded. Implement these handlers:

- `RefreshButton_Click`;
- `StartupAppSwitch_Toggled`;
- `TaskSwitch_Toggled`;
- `ServiceSwitch_Toggled`;
- `ShowMicrosoftServicesCheckBox_Changed`;
- `ConfirmServiceChangeButton_Click`;
- `CancelServiceChangeButton_Click`;
- `ManagementInfoBar_Closed`;
- `ServiceConfirmationInfoBar_Closed`.

Suppress switch events while binding read-back state. A service toggle opens the inline confirmation and restores the switch to the confirmed value before confirmation. A task toggle for `BattCtl` does the same. All other errors use `ManagementInfoBar`, not a modal dialog.

### Modify `src/BattCtl.App/App.xaml.cs`

Add a static `ServicesStartupViewModel ServicesStartup` property. Construct it before `ShowMainWindow()` so x:Bind has a live object during navigation. Pass a new `BattCtlClient`, a new `WindowsManagementService`, and the UI DispatcherQueue. Dispose it in `Quit()`.

### Modify `src/BattCtl.App/MainWindow.xaml`

Add the `ServicesStartup` NavigationView item after Settings. Keep the existing navigation order and icons consistent with the current shell.

### Modify `src/BattCtl.App/MainWindow.xaml.cs`

Add `ServicesStartupPage` to:

- `GetInitialPage()` for `--page=services` and `--page=servicesstartup`;
- `PageTag` with `ServicesStartup`;
- `NavigationViewControl_SelectionChanged` mapping `ServicesStartup` to `ServicesStartupPage`.

Keep the existing activation refresh behavior. Do not add a worker refresh timer for this page.

### Modify `src/BattCtl.App/Services/BattCtlClient.cs`

Add management command validation, trigger-task selection, the two public mutation methods, Base64URL encoding, exit-code 7 mapping, and `BattCtlError.ManagementRefused`. Keep existing commands, nonce handling, timeout behavior, and GPU/calibration mappings unchanged.

### Modify `battctl-worker.ps1`

Add management command parsing, the safety policy, task and service functions, payload formats, exit code 7, recovery action, and dispatch before BatteryControl lookup. The existing `status`, `on`, `off`, `toggle`, `restore`, `snapshot`, `gpu:*`, `calibration:*`, and `sample` behavior must remain unchanged.

### Modify `battctl-install.ps1`

Register and ACL `BattCtlRecovery` as described above. Keep the existing three task names and actions unchanged.

### Modify `uninstall.ps1`

Unregister `BattCtlRecovery` along with `BattCtl`, `BattCtlResume`, and `BattCtlHistory`.

### Modify `installer/unprovision.ps1`

Unregister `BattCtlRecovery` in the installer uninstall path.

### Do not modify `battctl.ps1`

The command-line frontend remains a battery/GPU/calibration client. Management is an app-only surface in this feature. The worker still accepts the new mailbox commands for the app and recovery path.

## Safety policy

### Task policy

The worker may mutate only `BattCtl`, `BattCtlHistory`, and `BattCtlResume`, with the hidden `BattCtlRecovery` enable-only path. Unknown task names are exit 7 and no write is attempted.

`BattCtl` cannot be disabled unless `BattCtlRecovery` exists and is enabled. The app must also verify this precondition before showing the confirmation button. If the precondition becomes false between read and write, the worker refuses with `REFUSED|task|...|recovery-missing|...`.

Disabling `BattCtl` is never fire-and-forget. The current worker run must publish a verified result before it exits. If disable verification fails, it restores the original enabled state. If rollback itself fails, it attempts to enable `BattCtl` using the same SYSTEM context and returns exit 1 with a rollback error.

A disabled `BattCtl` task can be re-enabled only through `BattCtlRecovery`; the app must not pretend that triggering the disabled task will work.

### Startup policy

The app may write only these HKCU keys:

- `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run`;
- `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32`;
- `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder`.

It must never write HKLM, edit a Run command, replace a startup shortcut, delete a startup file, or execute the selected command. Unknown approval bytes, policy-disabled entries, duplicate folder names, malformed registry values, and missing source identity are read-only.

### Service allow and deny policy

The worker enforces this policy independently of the UI. The UI's `CanToggle` flag is not a security boundary.

A service is eligible only if all conditions hold:

- it is an existing Win32 own-process or shared-process service;
- its current StartType is Automatic or Manual;
- its name is not in the deny-list below;
- it is not a driver, per-user service instance, launch-protected service, or Microsoft service;
- its executable publisher is known and is not Microsoft;
- its service name decodes exactly from the command and contains no wildcard or path expression.

Explicit deny-list, regardless of publisher detection:

```text
WinDefend
MsMpSvc
MDCoreSvc
WdNisSvc
Sense
SecurityHealthService
wscsvc
mpssvc
MpsSvc
BFE
RpcSs
RpcEptMapper
RpcLocator
DcomLaunch
PlugPlay
Power
EventLog
SamSs
Schedule
ProfSvc
Winmgmt
Appinfo
LanmanWorkstation
LanmanServer
Dhcp
Dnscache
NlaSvc
NSI
WaaSMedicSvc
TrustedInstaller
wuauserv
WSLService
BattCtlRecovery
```

`WSLService` is denied unconditionally. Users who rely on WSL must not be offered a switch that can silently break it. `BattCtl`, `BattCtlHistory`, and `BattCtlResume` are task names, not service names, and remain governed by the task policy.

Unknown, denied, protected, Microsoft, disabled, or unsupported services return exit 7 with no write. The UI displays the row as read-only and explains the reason. A service that becomes denied after the page was read is refused by the worker; the UI refreshes and keeps the confirmed state.

The worker changes only the service StartType between Automatic and Manual. It never changes `DelayedAutoStart`, `ImagePath`, `ObjectName`, service description, dependencies, recovery actions, security descriptors, or running state.

### Confirmation and rollback

Inline confirmation is mandatory for:

- disabling `BattCtl`;
- disabling `BattCtlResume`;
- every service StartType change.

No confirmation is required for startup approval changes or enabling a task, but each operation still shows pending state and a result InfoBar.

On any write failure or read-back mismatch:

1. retain the pre-write value in memory;
2. attempt to restore it through the same privileged worker or HKCU registry path;
3. verify the restored value;
4. if rollback fails, show an Error InfoBar stating that the original state could not be confirmed and disable the affected control until the next refresh;
5. never issue a second blind write from the UI.

## Test plan

There is no test project. The implementation verification is the Windows build, PowerShell parser/static checks, and supervised manual testing. Do not test by disabling a security or networking service on a production machine.

### Build and static checks

1. From WSL, run `powershell.exe -File build.ps1` on Windows and confirm a clean Release x64 build.
2. Run the Windows PowerShell 5.1 parser check on `battctl-worker.ps1`, `battctl-install.ps1`, `uninstall.ps1`, and `installer/unprovision.ps1`.
3. Check that all new worker commands dispatch before `$bc` is opened and that no management command can reach charge-limit `on/off/toggle` code.
4. Confirm the CLI whitelist in `battctl.ps1` is unchanged and existing `status`, `on`, `off`, `toggle`, GPU, and calibration commands still work.
5. Run the app at medium integrity and confirm no UAC prompt is produced by page load, refresh, startup toggles, task toggles, or service toggles.

### Read-path tests

1. Open `Services & Startup` and confirm all three user-facing tasks are shown with the actual `Enabled` value from Task Scheduler.
2. Confirm `BattCtlRecovery` is present in the read result but is not shown as a fourth user-facing task.
3. Compare startup rows against the five specified Run/folder sources. Confirm HKLM entries appear even though the app is medium integrity.
4. Confirm friendly names, resolved `.lnk` targets, source labels, and current approval states match Task Manager's Startup apps tab.
5. Confirm an absent approval value is displayed as enabled, `0x03` as disabled, `0x07` as policy-disabled/read-only, and an unknown first byte as unknown/read-only.
6. Confirm the default service view shows non-Microsoft Automatic and Manual services, with Microsoft services hidden until the checkbox is selected.
7. Confirm service descriptions, publisher, executable path, delayed-auto metadata, current service state, and StartType are read without changing any service.
8. Disconnect or otherwise make one read source fail in a test environment and confirm only that group enters its error state. No failed read may render an item disabled.

### Startup mutation tests

1. Record the current `BattCtl.App` Run command and StartupApproved bytes.
2. Turn `BattCtl.App` off on the page. Verify the Run value still exists unchanged and the first approval byte is `03`.
3. Turn it back on. Verify the Run value is unchanged and the first approval byte is `02`.
4. Toggle one safe HKLM Run entry. Verify only the current user's matching StartupApproved key changes, with no HKLM modification.
5. Toggle a safe user Startup-folder shortcut. Verify the shortcut remains in place and only the StartupFolder approval byte changes.
6. Force a registry write/read-back failure in a disposable test profile. Confirm the original bytes are restored and the switch returns to the confirmed state.

### Task mutation and recovery tests

1. Record the enabled states of `BattCtl`, `BattCtlHistory`, and `BattCtlResume` and leave them restored at the end.
2. Disable `BattCtlHistory` from the page. Verify `schtasks /query /tn BattCtlHistory` reports disabled, the page reports Disabled, and no other task changes.
3. Re-enable `BattCtlHistory` and verify the page reads Enabled.
4. Attempt to disable `BattCtl`. Confirm the inline warning appears and Cancel does not send a command.
5. Confirm `BattCtlRecovery` is enabled, then confirm Disable. Verify the current worker returns a `TASK|BattCtl|0|...` payload and the task is disabled.
6. While `BattCtl` is disabled, use the page to enable it. Verify the client triggers `BattCtlRecovery`, the worker returns `TASK|BattCtl|1|...`, and no UAC prompt appears.
7. Run `battctl status` after recovery and confirm the original charge-limit state is unchanged. This proves that recovery restored the privileged path without changing firmware state.
8. Disable `BattCtlResume`, restart the app, and confirm the app can still read and change permitted state through `BattCtl`. Re-enable `BattCtlResume` afterward.
9. Simulate a missing `BattCtlRecovery` task in a disposable installation. Confirm `BattCtl` disable is refused with exit 7 and the UI never offers the final confirmation action.

### Service mutation tests

1. Select one visible, non-critical, non-Microsoft Manual service that is allowed by the page. Record its original StartType, delayed flag, and running state.
2. Request Automatic. Confirm the inline warning, then verify only StartType changes and the service is not started or stopped.
3. Request Manual and verify the original state is restored, including delayed-auto metadata.
4. Select `WinDefend`, `mpssvc`, `BFE`, `RpcSs`, `DcomLaunch`, and `WSLService`. Confirm each is read-only and no toggle is available.
5. Send a direct worker request for an unknown service name encoded as Base64URL. Confirm exit 7, a `REFUSED|service|...|unknown|...` payload, and no registry change.
6. Send a service request with a malformed Base64URL field. Confirm exit 4 and no write.
7. Use a protected or Microsoft service in a disposable environment and confirm the worker refuses it even if the UI is bypassed.
8. Cause a service verification mismatch in a test environment. Confirm the worker attempts rollback, emits `ERROR|rollback|...` only if rollback also fails, and the UI disables the row until refresh.

### Compatibility tests

1. Run the new app against the old worker. Existing page functions still work; management commands return the existing bad-request/outdated-worker message and no charge-limit write occurs.
2. Run the old app against the new worker. Existing commands and snapshot parsing remain compatible; unknown management support is irrelevant.
3. Re-run the installer over an existing installation. Confirm all four SYSTEM tasks exist, `BattCtlRecovery` is enabled, existing task triggers and ACLs remain correct, and the mailbox protocol still works.
4. Run both uninstall paths and confirm `BattCtlRecovery` is removed along with the existing tasks.

## Acceptance criteria

- [ ] `Services & Startup` is a real NavigationView destination with Tag `ServicesStartup` and a working `--page=services` launch alias.
- [ ] The page uses the existing Fluent card, typography, ToggleSwitch, ProgressRing, ValueFade, and InfoBar patterns.
- [ ] Loading, empty, partial, error, pending, success, denial, and read-only states are all represented without fabricated values.
- [ ] `BattCtl`, `BattCtlHistory`, and `BattCtlResume` are shown with actual Scheduler state and can be enabled or disabled under the task policy.
- [ ] `BattCtl` cannot be disabled unless the hidden enabled `BattCtlRecovery` task is present.
- [ ] A disabled `BattCtl` can be re-enabled from the app through `BattCtlRecovery` without UAC.
- [ ] Startup entries come from HKCU Run, HKLM Run64, HKLM Run32, the user Startup folder, and the common Startup folder.
- [ ] Startup entries show friendly name, executable or shortcut target, source, and effective approval state.
- [ ] Startup enable and disable writes only the HKCU StartupApproved overlay, preserves the source entry, verifies the byte, and rolls back on failure.
- [ ] Windows services are enumerated through SCM reads, with non-Microsoft Automatic and Manual services in the default view.
- [ ] Microsoft, protected, unknown, disabled, unsupported, deny-listed, and ambiguous items are read-only.
- [ ] Service writes accept only Automatic and Manual, never Disabled, never start or stop the service, preserve delayed-auto metadata, verify, and roll back on failure.
- [ ] `WinDefend`, `MsMpSvc`, `MDCoreSvc`, `WdNisSvc`, `Sense`, `mpssvc`, `BFE`, `RpcSs`, `DcomLaunch`, `WSLService`, and the other listed critical names are refused by the worker even when called directly.
- [ ] New mailbox commands and payload formats are exact, nonce-scoped, backward-compatible, and dispatched before BatteryControl lookup.
- [ ] Exit codes 0 through 6 retain their existing meanings and exit code 7 is used only for management refusal.
- [ ] The app never writes WMI, HKLM, service configuration, scheduled-task configuration, Run values, or startup files directly.
- [ ] No feature path introduces a UAC prompt.
- [ ] Existing charge-limit, GPU, calibration, history, update, tray, startup, and installer behavior passes its regression checks.
- [ ] The Windows build and PowerShell parser checks pass, and the manual test record shows the original task, startup, and service states restored.
