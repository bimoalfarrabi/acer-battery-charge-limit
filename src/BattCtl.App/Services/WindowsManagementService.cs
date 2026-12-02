using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace BattCtl.App.Services;

// Operating-system reads for the Services & Startup page, plus the single
// write the page performs itself: the per-user StartupApproved overlay (the
// same mechanism Task Manager uses). Task enables/disables and service start
// types go through the nonce mailbox and the SYSTEM worker instead
// (BattCtlClient + battctl-worker.ps1).
//
// This class never writes HKLM, service configuration, scheduled-task
// configuration, Run values, or files in Startup folders, and never executes
// a path it reads.
public sealed class WindowsManagementService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovalRunKeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ApprovalRun32KeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";

    private static readonly string UserStartupFolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"Microsoft\Windows\Start Menu\Programs\Startup");
    private static readonly string CommonStartupFolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        @"Microsoft\Windows\Start Menu\Programs\Startup");

    // Fixed descriptions; the worker's allow-list mirrors these three names.
    private static readonly (string Name, string Description)[] ManagedTasks =
    {
        ("BattCtl", "Runs the privileged battery worker when the app sends a request."),
        ("BattCtlHistory", "Records one battery history sample every five minutes."),
        ("BattCtlResume", "Re-applies the saved limit at startup and after resume."),
    };
    private const string RecoveryTaskName = "BattCtlRecovery";
    private const string RecoveryTaskDescription =
        "Hidden recovery task that re-enables the BattCtl task so the app can restore its privileged path.";

    // Same list the worker enforces (battctl-worker.ps1). The UI's CanToggle
    // flag is not a security boundary, but the rows must still show read-only
    // instead of offering a switch the worker would refuse.
    private static readonly HashSet<string> DeniedServiceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "WinDefend", "MsMpSvc", "MDCoreSvc", "WdNisSvc", "Sense",
        "SecurityHealthService", "wscsvc", "mpssvc", "MpsSvc", "BFE",
        "RpcSs", "RpcEptMapper", "RpcLocator", "DcomLaunch", "PlugPlay",
        "Power", "EventLog", "SamSs", "Schedule", "ProfSvc",
        "Winmgmt", "Appinfo", "LanmanWorkstation", "LanmanServer", "Dhcp",
        "Dnscache", "NlaSvc", "NSI", "WaaSMedicSvc", "TrustedInstaller",
        "wuauserv", "WSLService", "BattCtlRecovery",
    };

    // Per-user service instances get a "_L<hex LUID>" suffix; they belong to
    // one logon session and are not startup-management material.
    private static readonly Regex PerUserServiceSuffix =
        new(@"_L[0-9A-Fa-f]+$", RegexOptions.CultureInvariant);

    private static readonly string WindowsDirectory =
        Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public IReadOnlyList<BattCtlTaskInfo> ReadBattCtlTasks()
    {
        // Read only the four fixed task names at the root folder. A missing
        // task is a row with Exists = false, never "disabled"; any other COM
        // failure is a group-specific exception.
        Type? schedulerType = Type.GetTypeFromProgID("Schedule.Service");
        if (schedulerType is null)
        {
            throw new TaskReadException("The Windows Task Scheduler automation interface is unavailable.");
        }

        object? scheduler = null;
        object? rootFolder = null;
        var results = new List<BattCtlTaskInfo>();
        try
        {
            scheduler = Activator.CreateInstance(schedulerType)
                ?? throw new TaskReadException("The Windows Task Scheduler automation interface could not be started.");
            dynamic schedulerDynamic = scheduler;
            schedulerDynamic.Connect();
            rootFolder = schedulerDynamic.GetFolder(@"\");
            dynamic rootFolderDynamic = rootFolder;

            foreach (var (name, description) in ManagedTasks)
            {
                results.Add(ReadSingleTask(rootFolderDynamic, name, description, isRecovery: false));
            }
            results.Add(ReadSingleTask(rootFolderDynamic, RecoveryTaskName, RecoveryTaskDescription, isRecovery: true));
        }
        catch (TaskReadException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new TaskReadException("The scheduled tasks could not be read.", exception);
        }
        finally
        {
            if (rootFolder is not null)
            {
                Marshal.FinalReleaseComObject(rootFolder);
            }
            if (scheduler is not null)
            {
                Marshal.FinalReleaseComObject(scheduler);
            }
        }

        return results;
    }

    private static BattCtlTaskInfo ReadSingleTask(dynamic rootFolder, string name, string description, bool isRecovery)
    {
        object? task = null;
        try
        {
            try
            {
                task = rootFolder.GetTask(name);
            }
            catch (Exception exception) when (
                exception.HResult is unchecked((int)0x80070002) or unchecked((int)0x80070490))
            {
                // The task does not exist: a read-only row, never "disabled".
                // The dynamic COM binder surfaces a missing task as
                // FileNotFoundException (HRESULT 0x80070002), not COMException.
                return new BattCtlTaskInfo(name, description, Exists: false, Enabled: false,
                    SchedulerState: "Unknown", LastTaskResult: null, IsRecoveryTask: isRecovery,
                    CanToggle: false, ReadOnlyReason: $"The {name} scheduled task is not installed. Re-run the BattCtl installer to restore it.");
            }

            dynamic taskDynamic = task;
            var state = ((int)taskDynamic.State) switch
            {
                1 => "Disabled",
                2 => "Queued",
                3 => "Ready",
                4 => "Running",
                _ => "Unknown",
            };
            var lastResult = (int)taskDynamic.LastTaskResult;
            return new BattCtlTaskInfo(name, description, Exists: true, Enabled: (bool)taskDynamic.Enabled,
                SchedulerState: state, LastTaskResult: lastResult == 0 ? null : lastResult,
                IsRecoveryTask: isRecovery, CanToggle: !isRecovery,
                ReadOnlyReason: isRecovery ? "This recovery task belongs to BattCtl. It stays enabled so BattCtl can re-enable the worker without an administrator prompt." : null);
        }
        finally
        {
            if (task is not null)
            {
                Marshal.FinalReleaseComObject(task);
            }
        }
    }

    public IReadOnlyList<StartupAppInfo> ReadStartupApps()
    {
        // Enumerate exactly the five sources, then read the approval overlays
        // from the current user's hive only. An absent approval value means
        // enabled; a disabled Run entry whose Run value is still present must
        // still be listed.
        var entries = new List<(StartupAppInfo Info, string? FileName)>();
        entries.AddRange(ReadRunSource(StartupSource.CurrentUserRun, "Current user",
            Registry.CurrentUser, ApprovalRunKeyPath));
        using (var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        {
            entries.AddRange(ReadRunSource(StartupSource.LocalMachineRun64, "All users (64-bit)",
                hklm64, ApprovalRunKeyPath));
        }
        using (var hklm32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32))
        {
            // The 32-bit view resolves Software\Microsoft\... onto WOW6432Node
            // on 64-bit Windows; the approval overlay is the Run32 key.
            entries.AddRange(ReadRunSource(StartupSource.LocalMachineRun32, "All users (32-bit)",
                hklm32, ApprovalRun32KeyPath));
        }
        entries.AddRange(ReadFolderSource(StartupSource.CurrentUserStartupFolder,
            "Current user Startup folder", UserStartupFolderPath));
        entries.AddRange(ReadFolderSource(StartupSource.CommonStartupFolder,
            "All users Startup folder", CommonStartupFolderPath));

        // One StartupFolder approval value cannot safely identify which of the
        // two folders a duplicate file name belongs to, so both copies become
        // read-only.
        var ambiguous = entries
            .Where(e => e.Info.Source is StartupSource.CurrentUserStartupFolder or StartupSource.CommonStartupFolder)
            .GroupBy(e => e.FileName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1 && g.Key.Length > 0)
            .SelectMany(g => g)
            .Select(e => e.Info.Id)
            .ToHashSet(StringComparer.Ordinal);

        var results = new List<StartupAppInfo>(entries.Count);
        foreach (var (info, _) in entries)
        {
            if (info.ApprovalState == StartupApprovalState.PolicyDisabled)
            {
                results.Add(info with
                {
                    CanToggle = false,
                    ReadOnlyReason = "A Windows policy blocks changes to this startup entry, so BattCtl leaves it exactly as it is.",
                });
            }
            else if (info.ApprovalState == StartupApprovalState.Unknown)
            {
                results.Add(info with
                {
                    CanToggle = false,
                    ReadOnlyReason = "BattCtl could not read the saved approval state for this entry, so it will not change it. Use Task Manager to toggle it.",
                });
            }
            else if (ambiguous.Contains(info.Id))
            {
                results.Add(info with
                {
                    CanToggle = false,
                    ReadOnlyReason = "The same file name exists in both Startup folders, so BattCtl cannot tell which copy this approval belongs to. Use Task Manager instead.",
                });
            }
            else
            {
                results.Add(info);
            }
        }

        return results
            .OrderBy(r => r.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.SourceDisplay, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IEnumerable<(StartupAppInfo Info, string? FileName)> ReadRunSource(
        StartupSource source, string sourceDisplay, RegistryKey hive, string approvalKeyPath)
    {
        RegistryKey? key = null;
        try
        {
            try
            {
                key = hive.OpenSubKey(RunKeyPath, writable: false);
            }
            catch (Exception exception) when (exception is System.Security.SecurityException or IOException)
            {
                throw new StartupReadException($"The {sourceDisplay} Run key could not be opened.", exception);
            }

            if (key is null)
            {
                yield break;
            }

            foreach (var valueName in key.GetValueNames())
            {
                if (valueName.Length == 0)
                {
                    continue;
                }

                string commandLine;
                try
                {
                    // Only string values are executable entries; anything else
                    // is malformed for this purpose and is skipped, not shown.
                    if (key.GetValueKind(valueName) is not (RegistryValueKind.String or RegistryValueKind.ExpandString))
                    {
                        continue;
                    }

                    commandLine = (key.GetValue(valueName, null,
                        RegistryValueOptions.DoNotExpandEnvironmentNames) as string)?.Trim() ?? string.Empty;
                }
                catch (Exception exception) when (exception is System.Security.SecurityException or IOException or ArgumentException)
                {
                    continue;
                }

                if (commandLine.Length == 0)
                {
                    continue;
                }

                var approval = StartupService.ReadApprovalValue(approvalKeyPath, valueName);
                var state = StartupService.InterpretApproval(approval);
                var executablePath = ExtractExecutablePath(commandLine);
                var friendlyName = GetFriendlyName(executablePath, fallback: valueName);
                yield return (new StartupAppInfo(
                    Id: $"{SourceToken(source)}|{valueName}",
                    FriendlyName: friendlyName,
                    ExecutablePath: executablePath,
                    CommandLine: commandLine,
                    SourceDisplay: sourceDisplay,
                    Source: source,
                    RegistryOrFileName: valueName,
                    ApprovalState: state,
                    IsEnabled: state == StartupApprovalState.Enabled,
                    CanToggle: state is StartupApprovalState.Enabled or StartupApprovalState.Disabled,
                    ReadOnlyReason: null), null);
            }
        }
        finally
        {
            key?.Dispose();
        }
    }

    private static IEnumerable<(StartupAppInfo Info, string? FileName)> ReadFolderSource(
        StartupSource source, string sourceDisplay, string folderPath)
    {
        string[] files;
        try
        {
            files = Directory.EnumerateFiles(folderPath).ToArray();
        }
        catch (Exception exception) when (exception is DirectoryNotFoundException or UnauthorizedAccessException)
        {
            // A missing or unreadable Startup folder simply contributes no
            // entries; it is not a group failure.
            yield break;
        }

        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file);
            var (target, arguments) = file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                ? ResolveShellLink(file)
                : (file, string.Empty);
            var commandLine = arguments.Length == 0 ? target : $"{target} {arguments}".Trim();
            var friendlyName = GetFriendlyName(target, fallback: Path.GetFileNameWithoutExtension(file));
            var approval = StartupService.ReadApprovalValue(StartupService.ApprovalStartupFolderKeyPath, fileName);
            var state = StartupService.InterpretApproval(approval);
            yield return (new StartupAppInfo(
                Id: $"{SourceToken(source)}|{fileName}",
                FriendlyName: friendlyName,
                ExecutablePath: target,
                CommandLine: commandLine,
                SourceDisplay: sourceDisplay,
                Source: source,
                RegistryOrFileName: fileName,
                ApprovalState: state,
                IsEnabled: state == StartupApprovalState.Enabled,
                CanToggle: state is StartupApprovalState.Enabled or StartupApprovalState.Disabled,
                ReadOnlyReason: null), fileName);
        }
    }

    private static string SourceToken(StartupSource source) => source switch
    {
        StartupSource.CurrentUserRun => "hkcu-run",
        StartupSource.LocalMachineRun64 => "hklm-run64",
        StartupSource.LocalMachineRun32 => "hklm-run32",
        StartupSource.CurrentUserStartupFolder => "user-startup",
        StartupSource.CommonStartupFolder => "common-startup",
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, "Unknown startup source."),
    };

    public void SetStartupApproval(StartupAppInfo item, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(item);

        // The write goes only to the mapped HKCU approval key; the originating
        // Run value or startup-folder file is never touched.
        if (item.Source is not (StartupSource.CurrentUserRun or StartupSource.LocalMachineRun64
            or StartupSource.LocalMachineRun32 or StartupSource.CurrentUserStartupFolder
            or StartupSource.CommonStartupFolder))
        {
            throw new InvalidOperationException("This startup entry has no current-user approval key.");
        }
        if (!item.CanToggle || item.ReadOnlyReason is not null)
        {
            throw new InvalidOperationException(item.ReadOnlyReason ?? "This startup entry cannot be changed.");
        }

        StartupService.WriteApprovalFirstByte(item.Source, item.RegistryOrFileName, enabled);
    }

    public IReadOnlyList<WindowsServiceInfo> ReadServices()
    {
        // Native SCM reads with no new NuGet package. An enumeration failure is
        // a group failure; a single service whose config query fails becomes a
        // read-only row instead of hiding the rest.
        IntPtr database = OpenSCManagerW(null, null, ScManagerConnect | ScManagerEnumerateService);
        if (database == IntPtr.Zero)
        {
            throw new ServiceReadException("The Service Control Manager could not be opened.", new Win32Exception());
        }

        try
        {
            var statuses = EnumerateServiceStatuses(database);
            var results = new List<WindowsServiceInfo>(statuses.Count);
            foreach (var (serviceName, displayName, status) in statuses)
            {
                if ((status.dwServiceType & 0x0F) != 0 || (status.dwServiceType & 0x30) == 0)
                {
                    // Kernel/file-system driver or recognizer, not a Win32 service.
                    continue;
                }
                if (PerUserServiceSuffix.IsMatch(serviceName))
                {
                    continue;
                }

                results.Add(ReadSingleService(database, serviceName, displayName, status));
            }

            return results;
        }
        finally
        {
            CloseServiceHandle(database);
        }
    }

    private static WindowsServiceInfo ReadSingleService(IntPtr database, string serviceName, string displayName, ServiceStatusProcess enumStatus)
    {
        IntPtr service = OpenServiceW(database, serviceName, ServiceQueryConfig | ServiceQueryStatus);
        if (service == IntPtr.Zero)
        {
            return new WindowsServiceInfo(
                Name: serviceName,
                DisplayName: displayName,
                Description: string.Empty,
                Publisher: string.Empty,
                OwnerName: string.Empty,
                ExecutablePath: string.Empty,
                StartType: ServiceStartType.Unknown,
                IsDelayedAutoStart: false,
                ServiceState: "Unknown",
                IsMicrosoft: false,
                IsProtected: false,
                CanToggle: false,
                ReadOnlyReason: "Windows denied access to this service's configuration, which usually means it is protected or per-user. Open Services (services.msc) to inspect it.");
        }

        try
        {
            var config = QueryServiceConfig(service);
            if (config is null)
            {
                return new WindowsServiceInfo(
                    Name: serviceName,
                    DisplayName: displayName,
                    Description: string.Empty,
                    Publisher: string.Empty,
                    OwnerName: string.Empty,
                    ExecutablePath: string.Empty,
                    StartType: ServiceStartType.Unknown,
                    IsDelayedAutoStart: false,
                    ServiceState: "Unknown",
                    IsMicrosoft: false,
                    IsProtected: false,
                    CanToggle: false,
                    ReadOnlyReason: "Windows would not return this service's configuration, so BattCtl cannot show or change its start type safely.");
            }

            var configured = config.Value;
            var description = QueryServiceDescription(service);
            var delayed = QueryServiceDelayedAutoStart(service);

            // The fresh status query wins over the enumeration-time snapshot.
            var currentState = QueryServiceStatus(service) ?? enumStatus.dwCurrentState;
            var state = currentState switch
            {
                1 => "Stopped",
                2 => "StartPending",
                3 => "StopPending",
                4 => "Running",
                5 => "ContinuePending",
                6 => "PausePending",
                7 => "Paused",
                _ => "Unknown",
            };

            var image = configured.lpBinaryPathName != IntPtr.Zero
                ? Environment.ExpandEnvironmentVariables(Marshal.PtrToStringUni(configured.lpBinaryPathName) ?? string.Empty).Trim()
                : string.Empty;
            var executablePath = ExtractExecutablePath(image);
            var (publisher, ownerName) = GetFileIdentity(executablePath);
            var startType = configured.dwStartType switch
            {
                0 => ServiceStartType.Boot,
                1 => ServiceStartType.System,
                2 => ServiceStartType.Automatic,
                3 => ServiceStartType.Manual,
                4 => ServiceStartType.Disabled,
                _ => ServiceStartType.Unknown,
            };
            var isMicrosoft = publisher.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase)
                || (executablePath.Length > 0 && executablePath.StartsWith(WindowsDirectory, StringComparison.OrdinalIgnoreCase));
            var isProtected = ReadLaunchProtected(serviceName);

            var reason =
                DeniedServiceNames.Contains(serviceName)
                    ? "BattCtl blocks this service on purpose because changing it can break Windows or the battery controller. Open Services (services.msc) if you really need to change it."
                : isProtected
                    ? "Windows protects this service, so only a signed system component can change it. BattCtl leaves it untouched."
                : isMicrosoft
                    ? "This is a Windows service. Windows and Windows Update manage it, so BattCtl only changes third-party services."
                : publisher.Length == 0
                    ? "BattCtl could not read a publisher from this service's executable, so it cannot tell whether the service belongs to Windows or to an app. Open Services (services.msc) to change it manually."
                : startType is ServiceStartType.Automatic or ServiceStartType.Manual
                    ? null
                    : $"This service starts as {startType}. BattCtl only switches between Automatic and Manual, and never disables a service or touches boot and system drivers.";

            return new WindowsServiceInfo(
                Name: serviceName,
                DisplayName: displayName,
                Description: description,
                Publisher: publisher,
                OwnerName: ownerName,
                ExecutablePath: executablePath,
                StartType: startType,
                IsDelayedAutoStart: delayed,
                ServiceState: state,
                IsMicrosoft: isMicrosoft,
                IsProtected: isProtected,
                CanToggle: reason is null,
                ReadOnlyReason: reason);
        }
        finally
        {
            CloseServiceHandle(service);
        }
    }

    public ServicesStartupSnapshot ReadSnapshot()
    {
        // The three groups read concurrently and fail independently: one bad
        // read must never hide the other groups or render anything "disabled".
        var tasks = Task.Run(ReadBattCtlTasks);
        var startupApps = Task.Run(ReadStartupApps);
        var services = Task.Run(ReadServices);

        IReadOnlyList<BattCtlTaskInfo> taskList;
        try
        {
            taskList = tasks.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            throw new TaskReadException("The scheduled tasks could not be read.", exception);
        }

        IReadOnlyList<StartupAppInfo> startupList;
        try
        {
            startupList = startupApps.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            throw new StartupReadException("The startup entries could not be read.", exception);
        }

        IReadOnlyList<WindowsServiceInfo> serviceList;
        try
        {
            serviceList = services.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            throw new ServiceReadException("The Windows services could not be read.", exception);
        }

        return new ServicesStartupSnapshot(taskList, startupList, serviceList, DateTimeOffset.Now);
    }

    // ---------------- service interop ------------------------------------------

    private const uint ScManagerConnect = 0x0001;
    private const uint ScManagerEnumerateService = 0x0004;
    private const uint ServiceQueryConfig = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceWin32 = 0x00000030;
    private const uint ServiceStateAll = 0x00000003;
    private const uint ScEnumProcessInfo = 0;
    private const uint ScStatusProcessInfo = 0;
    private const uint ServiceConfigDescription = 1;
    private const uint ServiceConfigDelayedAutoStartInfo = 3;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorMoreData = 234;

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumServicesStatusExW(
        IntPtr scmHandle,
        uint infoLevel,
        uint serviceType,
        uint serviceState,
        IntPtr lpBuffer,
        uint bufferSize,
        out uint bytesNeeded,
        out uint servicesReturned,
        ref uint resumeHandle,
        string? groupName);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenServiceW(IntPtr scmHandle, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceConfigW(
        IntPtr serviceHandle, IntPtr buffer, uint bufferSize, out uint bytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceConfig2W(
        IntPtr serviceHandle, uint infoLevel, IntPtr buffer, uint bufferSize, out uint bytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(
        IntPtr serviceHandle, uint infoLevel, IntPtr buffer, uint bufferSize, out uint bytesNeeded);

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ENUM_SERVICE_STATUS_PROCESSW
    {
        public IntPtr lpServiceName;
        public IntPtr lpDisplayName;
        public ServiceStatusProcess ServiceStatusProcess;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QUERY_SERVICE_CONFIGW
    {
        public uint dwServiceType;
        public uint dwStartType;
        public uint dwErrorControl;
        public IntPtr lpBinaryPathName;
        public IntPtr lpLoadOrderGroup;
        public uint dwTagId;
        public IntPtr lpDependencies;
        public IntPtr lpServiceStartName;
        public IntPtr lpDisplayName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_DESCRIPTIONW
    {
        public IntPtr lpDescription;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_DELAYED_AUTO_START_INFOW
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fDelayedAutostart;
    }

    private static List<(string ServiceName, string DisplayName, ServiceStatusProcess Status)> EnumerateServiceStatuses(IntPtr database)
    {
        var bufferSize = 64u * 1024u;
        IntPtr buffer = Marshal.AllocHGlobal((IntPtr)bufferSize);
        try
        {
            uint resumeHandle = 0;
            while (true)
            {
                var ok = EnumServicesStatusExW(database, ScEnumProcessInfo, ServiceWin32, ServiceStateAll,
                    buffer, bufferSize, out uint bytesNeeded, out uint returned, ref resumeHandle, null);
                if (ok)
                {
                    return ReadStatusEntries(buffer, returned);
                }

                var error = Marshal.GetLastWin32Error();
                if (error is not (ErrorInsufficientBuffer or ErrorMoreData) || bytesNeeded <= bufferSize)
                {
                    throw new ServiceReadException("The service list could not be enumerated.", new Win32Exception(error));
                }

                Marshal.FreeHGlobal(buffer);
                bufferSize = bytesNeeded;
                buffer = Marshal.AllocHGlobal((IntPtr)bufferSize);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static List<(string ServiceName, string DisplayName, ServiceStatusProcess Status)> ReadStatusEntries(IntPtr buffer, uint count)
    {
        var results = new List<(string ServiceName, string DisplayName, ServiceStatusProcess Status)>((int)count);
        var entrySize = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESSW>();
        for (var i = 0; i < count; i++)
        {
            var entry = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESSW>(buffer + i * entrySize);
            var name = Marshal.PtrToStringUni(entry.lpServiceName) ?? string.Empty;
            if (name.Length == 0)
            {
                continue;
            }
            var display = Marshal.PtrToStringUni(entry.lpDisplayName) ?? name;
            results.Add((name, display, entry.ServiceStatusProcess));
        }

        return results;
    }

    private static QUERY_SERVICE_CONFIGW? QueryServiceConfig(IntPtr service)
    {
        // The first call reports the size the second one needs. A protected
        // service can fail here with an error other than
        // ERROR_INSUFFICIENT_BUFFER while still reporting a size; that service
        // becomes a read-only row instead of failing the whole group.
        if (!QueryServiceConfigW(service, IntPtr.Zero, 0, out uint bytesNeeded))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != ErrorInsufficientBuffer)
            {
                return null;
            }
        }

        if (bytesNeeded == 0)
        {
            return null;
        }

        IntPtr buffer = Marshal.AllocHGlobal((IntPtr)bytesNeeded);
        try
        {
            if (!QueryServiceConfigW(service, buffer, bytesNeeded, out _))
            {
                return null;
            }

            return Marshal.PtrToStructure<QUERY_SERVICE_CONFIGW>(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string QueryServiceDescription(IntPtr service)
    {
        QueryServiceConfig2W(service, ServiceConfigDescription, IntPtr.Zero, 0, out uint bytesNeeded);
        if (bytesNeeded == 0)
        {
            return string.Empty;
        }

        IntPtr buffer = Marshal.AllocHGlobal((IntPtr)bytesNeeded);
        try
        {
            if (!QueryServiceConfig2W(service, ServiceConfigDescription, buffer, bytesNeeded, out _))
            {
                return string.Empty;
            }

            var description = Marshal.PtrToStructure<SERVICE_DESCRIPTIONW>(buffer);
            return description.lpDescription == IntPtr.Zero
                ? string.Empty
                : Marshal.PtrToStringUni(description.lpDescription) ?? string.Empty;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool QueryServiceDelayedAutoStart(IntPtr service)
    {
        var size = (uint)Marshal.SizeOf<SERVICE_DELAYED_AUTO_START_INFOW>();
        IntPtr buffer = Marshal.AllocHGlobal((IntPtr)size);
        try
        {
            if (!QueryServiceConfig2W(service, ServiceConfigDelayedAutoStartInfo, buffer, size, out _))
            {
                return false;
            }

            return Marshal.PtrToStructure<SERVICE_DELAYED_AUTO_START_INFOW>(buffer).fDelayedAutostart;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static uint? QueryServiceStatus(IntPtr service)
    {
        var size = (uint)Marshal.SizeOf<ServiceStatusProcess>();
        IntPtr buffer = Marshal.AllocHGlobal((IntPtr)size);
        try
        {
            if (!QueryServiceStatusEx(service, ScStatusProcessInfo, buffer, size, out _))
            {
                return null;
            }

            return Marshal.PtrToStructure<ServiceStatusProcess>(buffer).dwCurrentState;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool ReadLaunchProtected(string serviceName)
    {
        // A nonzero LaunchProtected value marks a Protected Process Light
        // service. The worker re-checks the policy anyway; this only drives
        // the read-only presentation.
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Services\{serviceName}", writable: false);
            return key is not null && Convert.ToInt32(key.GetValue("LaunchProtected", 0)) != 0;
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or IOException or ArgumentException)
        {
            return false;
        }
    }

    // ---------------- shared path helpers --------------------------------------

    private static string ExtractExecutablePath(string commandLine)
    {
        // The first executable path after environment-variable expansion. The
        // path is only read (file version metadata), never executed.
        var expanded = Environment.ExpandEnvironmentVariables(commandLine.Trim());
        if (expanded.StartsWith('"'))
        {
            var end = expanded.IndexOf('"', 1);
            return end > 1 ? expanded[1..end].Trim() : expanded.Trim('"').Trim();
        }

        // Unquoted command line: grow token by token until the candidate
        // exists on disk, so "C:\Program Files\App\tool.exe -flag" resolves
        // instead of stopping at "C:\Program".
        var tokens = expanded.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var candidate = string.Empty;
        foreach (var token in tokens)
        {
            var next = candidate.Length == 0 ? token : $"{candidate} {token}";
            if (File.Exists(next))
            {
                candidate = next;
                break;
            }
        }

        if (candidate.Length == 0 && tokens.Length > 0)
        {
            candidate = tokens[0];
        }

        return candidate.Trim();
    }

    private static string GetFriendlyName(string executablePath, string fallback)
    {
        try
        {
            if (executablePath.Length > 0 && File.Exists(executablePath))
            {
                var version = FileVersionInfo.GetVersionInfo(executablePath);
                if (!string.IsNullOrWhiteSpace(version.FileDescription))
                {
                    return version.FileDescription;
                }
                if (!string.IsNullOrWhiteSpace(version.ProductName))
                {
                    return version.ProductName;
                }
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or IOException or ArgumentException)
        {
            // Metadata is best-effort; fall through to the caller's fallback.
        }

        return fallback;
    }

    private static (string Publisher, string Owner) GetFileIdentity(string executablePath)
    {
        try
        {
            if (executablePath.Length > 0 && File.Exists(executablePath))
            {
                var version = FileVersionInfo.GetVersionInfo(executablePath);
                var publisher = version.CompanyName?.Trim() ?? string.Empty;
                var owner = version.FileDescription?.Trim() ?? string.Empty;
                if (owner.Length == 0)
                {
                    owner = version.ProductName?.Trim() ?? string.Empty;
                }

                // svchost-hosted services report the generic host description,
                // which names nothing useful; let the publisher speak instead.
                if (owner.Contains("Host Process for Windows Services", StringComparison.OrdinalIgnoreCase)
                    || owner.Contains("Service Host Process", StringComparison.OrdinalIgnoreCase))
                {
                    owner = string.Empty;
                }

                return (publisher, owner);
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or IOException or ArgumentException)
        {
        }

        return (string.Empty, string.Empty);
    }

    private static (string Target, string Arguments) ResolveShellLink(string linkPath)
    {
        // Shell Link COM interface. The target is read, never launched.
        var shellLinkType = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"));
        object? link = null;
        try
        {
            link = Activator.CreateInstance(shellLinkType!);
            if (link is null)
            {
                return (linkPath, string.Empty);
            }

            ((IPersistFile)link).Load(linkPath, 0);
            var shellLink = (IShellLinkW)link;
            var pathBuilder = new StringBuilder(520);
            var argumentsBuilder = new StringBuilder(1024);
            shellLink.GetPath(pathBuilder, pathBuilder.Capacity, IntPtr.Zero, 0);
            shellLink.GetArguments(argumentsBuilder, argumentsBuilder.Capacity);
            return (pathBuilder.ToString().Trim(), argumentsBuilder.ToString().Trim());
        }
        catch (Exception exception) when (exception is COMException or IOException or ArgumentException)
        {
            // An unresolvable shortcut still shows as its own file name.
            return (linkPath, string.Empty);
        }
        finally
        {
            if (link is not null)
            {
                Marshal.FinalReleaseComObject(link);
            }
        }
    }

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [Guid("0000010B-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid classId);
        [PreserveSig]
        int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string fileName, uint mode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string fileName, bool remember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string fileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string fileName);
    }
}

// Group-specific read failures: the Services & Startup page keeps a group that
// loaded successfully and marks only the failed group as errored, so a failed
// read is never rendered as a disabled item.
public sealed class TaskReadException : Exception
{
    public TaskReadException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed class StartupReadException : Exception
{
    public StartupReadException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed class ServiceReadException : Exception
{
    public ServiceReadException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
