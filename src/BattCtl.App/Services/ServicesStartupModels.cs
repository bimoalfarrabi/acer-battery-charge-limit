namespace BattCtl.App.Services;

// Shared types for the Services & Startup page (docs/SERVICES-STARTUP-SPEC.md).
// Everything here is plain data: registry, COM, and other operating-system
// types stay inside WindowsManagementService so the page and view model bind
// records only.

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

// Id is the stable identity "<source-token>|<registry-or-file-name>" (tokens:
// hkcu-run, hklm-run64, hklm-run32, user-startup, common-startup). It is an
// identity only, never a command line.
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

// IsMicrosoft is true when the executable publisher is Microsoft or the
// executable is a Windows service host under %WINDIR%. An unknown publisher is
// not treated as non-Microsoft and is read-only.
public sealed record WindowsServiceInfo(
    string Name,
    string DisplayName,
    string Description,
    string Publisher,
    string OwnerName,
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
