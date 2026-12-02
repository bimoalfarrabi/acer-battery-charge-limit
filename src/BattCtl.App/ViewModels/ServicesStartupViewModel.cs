using System.Collections.ObjectModel;
using BattCtl.App.Services;
using Microsoft.UI.Dispatching;

namespace BattCtl.App.ViewModels;

// One row per list item. The rows carry the pending flag so a ListView
// template can bind {Binding IsPending} without the page reaching into the
// view model's dictionaries per item.
public sealed class TaskRow : ObservableObject
{
    public TaskRow(BattCtlTaskInfo info) => Info = info;

    public BattCtlTaskInfo Info { get; private set; }
    public string Id => Info.Name;

    private bool _isPending;
    public bool IsPending
    {
        get => _isPending;
        set => SetProperty(ref _isPending, value);
    }

    public bool IsOn => Info.Enabled;
    public string StateText => $"{(Info.Enabled ? "Enabled" : "Disabled")} · {Info.SchedulerState}";
    public bool HasReadOnlyReason => !string.IsNullOrEmpty(Info.ReadOnlyReason);
    public bool CanToggleRow => Info.CanToggle && !HasReadOnlyReason;

    public void Update(BattCtlTaskInfo info)
    {
        Info = info;
        RaisePropertyChanged(string.Empty);
    }
}

public sealed class StartupAppRow : ObservableObject
{
    public StartupAppRow(StartupAppInfo info) => Info = info;

    public StartupAppInfo Info { get; private set; }
    public string Id => Info.Id;

    private bool _isPending;
    public bool IsPending
    {
        get => _isPending;
        set => SetProperty(ref _isPending, value);
    }

    public bool IsOn => Info.IsEnabled;
    public string StateText => Info.ApprovalState switch
    {
        StartupApprovalState.Enabled => "Enabled",
        StartupApprovalState.Disabled => "Disabled",
        StartupApprovalState.PolicyDisabled => "Blocked by policy",
        _ => "Unknown",
    };

    public string SourceAndStateText => $"{Info.SourceDisplay} · {StateText}";
    public bool ShowRegistryOrFileName =>
        !string.Equals(Info.RegistryOrFileName, Info.FriendlyName, StringComparison.Ordinal);
    public string RegistryOrFileNameText => Info.RegistryOrFileName;
    public string ReadOnlyText =>
        Info.ReadOnlyReason is null ? string.Empty : $"Read-only: {Info.ReadOnlyReason}";
    public bool HasReadOnlyReason => !string.IsNullOrEmpty(Info.ReadOnlyReason);
    public bool CanToggleRow => Info.CanToggle && !HasReadOnlyReason;

    public string AccessibleName =>
        $"{Info.FriendlyName} ({Info.RegistryOrFileName}, {Info.SourceDisplay}, {StateText})";

    public void Update(StartupAppInfo info)
    {
        Info = info;
        RaisePropertyChanged(string.Empty);
    }
}

public sealed class ServiceRow : ObservableObject
{
    public ServiceRow(WindowsServiceInfo info) => Info = info;

    public WindowsServiceInfo Info { get; private set; }
    public string Id => Info.Name;

    private bool _isPending;
    public bool IsPending
    {
        get => _isPending;
        set => SetProperty(ref _isPending, value);
    }

    // On means Automatic, off means Manual. Only these two start types can
    // ever carry a switch.
    public bool IsOn => Info.StartType == ServiceStartType.Automatic;
    public string StartTypeText => Info.StartType == ServiceStartType.Automatic && Info.IsDelayedAutoStart
        ? "Automatic (delayed)"
        : Info.StartType.ToString();

    // The owner is the app that ships the service, which is what a user
    // recognizes ("Steam"), falling back to the publisher ("Valve Corporation").
    private string OwnerText => Info.OwnerName.Length > 0 ? Info.OwnerName : Info.Publisher;

    public string DetailText =>
        OwnerText.Length > 0
            ? $"{OwnerText} · {Info.ServiceState} · {StartTypeText}"
            : $"{Info.ServiceState} · {StartTypeText}";

    public string ReadOnlyText =>
        Info.ReadOnlyReason is null ? string.Empty : $"Read-only: {Info.ReadOnlyReason}";
    public bool HasReadOnlyReason => !string.IsNullOrEmpty(Info.ReadOnlyReason);
    public bool CanToggleRow => Info.CanToggle && !HasReadOnlyReason;

    public string AccessibleName =>
        $"{Info.DisplayName} ({Info.Name}, {Info.ServiceState}, {StartTypeText})";

    public void Update(WindowsServiceInfo info)
    {
        Info = info;
        RaisePropertyChanged(string.Empty);
    }
}

public enum PendingChangeKind
{
    None,
    TaskDisable,
    ServiceChange,
}

public sealed class ServicesStartupViewModel : ObservableObject, IDisposable
{
    private readonly BattCtlClient _client;
    private readonly WindowsManagementService _management;
    private readonly DispatcherQueue _dispatcher;
    private readonly CancellationTokenSource _disposal = new();
    private readonly ServiceIntentStore _intents = new();

    public ObservableCollection<TaskRow> Tasks { get; } = new();
    public ObservableCollection<StartupAppRow> StartupApps { get; } = new();
    public ObservableCollection<ServiceRow> Services { get; } = new();

    public bool AnyGroupLoaded => TasksLoaded || StartupAppsLoaded || ServicesLoaded;

    // The loading caption shows only until the first group read completes. It
    // keys off IsLoading rather than "some group succeeded" so it disappears
    // even when every group failed; otherwise a failed refresh would leave the
    // caption on screen forever.
    public bool IsInitialLoading => IsLoading && !AnyGroupLoaded;

    public bool TasksEmpty => TasksLoaded && !TasksFailed && Tasks.Count == 0;
    public bool StartupAppsEmpty => StartupAppsLoaded && !StartupAppsFailed && StartupApps.Count == 0;
    public bool ServicesEmpty => ServicesLoaded && !ServicesFailed && Services.Count == 0;

    // Services the user changed that no longer hold the requested start type,
    // with the app that ships them named so the cause is obvious.
    private IReadOnlyList<string> _revertedServices = Array.Empty<string>();
    public bool HasRevertedServices => _revertedServices.Count > 0;
    public string RevertedSummary => _revertedServices.Count == 0
        ? string.Empty
        : $"Other programs changed {_revertedServices.Count} of these services back: "
          + string.Join("; ", _revertedServices) + ".";

    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                RaisePropertyChanged(nameof(IsInitialLoading));
            }
        }
    }

    // Per-group read state. A failed group keeps its previous rows and shows
    // "Could not read this section." with controls disabled; it never renders
    // a fake row and never reports a failed read as "disabled".
    private bool _tasksFailed;
    public bool TasksFailed
    {
        get => _tasksFailed;
        private set => SetProperty(ref _tasksFailed, value);
    }

    private bool _startupAppsFailed;
    public bool StartupAppsFailed
    {
        get => _startupAppsFailed;
        private set => SetProperty(ref _startupAppsFailed, value);
    }

    private bool _servicesFailed;
    public bool ServicesFailed
    {
        get => _servicesFailed;
        private set => SetProperty(ref _servicesFailed, value);
    }

    public bool HasError => TasksFailed || StartupAppsFailed || ServicesFailed;

    public string ErrorMessage
    {
        get
        {
            var parts = new List<string>(3);
            if (TasksFailed) parts.Add("The scheduled tasks could not be read.");
            if (StartupAppsFailed) parts.Add("The startup entries could not be read.");
            if (ServicesFailed) parts.Add("The Windows services could not be read.");
            return string.Join(" ", parts);
        }
    }

    // Group-loaded flags drive list visibility; before the first successful
    // read the loading text shows instead of empty lists or zero counts.
    private bool _tasksLoaded;
    public bool TasksLoaded
    {
        get => _tasksLoaded;
        private set
        {
            if (SetProperty(ref _tasksLoaded, value))
            {
                RaisePropertyChanged(nameof(IsInitialLoading));
            }
        }
    }

    private bool _startupAppsLoaded;
    public bool StartupAppsLoaded
    {
        get => _startupAppsLoaded;
        private set
        {
            if (SetProperty(ref _startupAppsLoaded, value))
            {
                RaisePropertyChanged(nameof(IsInitialLoading));
            }
        }
    }

    private bool _servicesLoaded;
    public bool ServicesLoaded
    {
        get => _servicesLoaded;
        private set
        {
            if (SetProperty(ref _servicesLoaded, value))
            {
                RaisePropertyChanged(nameof(IsInitialLoading));
            }
        }
    }

    private bool _hasOutcomeMessage;
    public bool HasOutcomeMessage
    {
        get => _hasOutcomeMessage;
        private set => SetProperty(ref _hasOutcomeMessage, value);
    }

    private string _outcomeMessage = string.Empty;
    public string OutcomeMessage
    {
        get => _outcomeMessage;
        private set => SetProperty(ref _outcomeMessage, value);
    }

    private bool _outcomeIsError;
    public bool OutcomeIsError
    {
        get => _outcomeIsError;
        private set => SetProperty(ref _outcomeIsError, value);
    }

    private bool _showMicrosoftServices;
    public bool ShowMicrosoftServices
    {
        get => _showMicrosoftServices;
        set
        {
            if (SetProperty(ref _showMicrosoftServices, value))
            {
                ApplyServiceFilter();
            }
        }
    }

    // Recovery task guard for disabling BattCtl: read from the last successful
    // tasks read, never assumed.
    private BattCtlTaskInfo? _recoveryTask;

    // Inline confirmation state (no modal dialog). Service changes and the
    // high-risk task disables go through this.
    private PendingChangeKind _pendingKind = PendingChangeKind.None;
    private TaskRow? _pendingTask;
    private ServiceRow? _pendingService;
    private ServiceStartType _pendingServiceTarget;

    public PendingChangeKind PendingKind
    {
        get => _pendingKind;
        private set => SetProperty(ref _pendingKind, value);
    }

    public bool HasPendingConfirmation => PendingKind != PendingChangeKind.None;

    public string ConfirmationMessage
    {
        get
        {
            return PendingKind switch
            {
                PendingChangeKind.TaskDisable when _pendingTask is { } task =>
                    $"BattCtl is the privileged path used by this app. Turning it off stops charge-limit, GPU, calibration, and service changes until it is enabled again. Disable {task.Info.Name} anyway?",
                PendingChangeKind.ServiceChange when _pendingService is { } service =>
                    $"Changing the startup type for {service.Info.DisplayName} can stop a device, network feature, or application from working after sign-in. Set it to {TargetText(_pendingServiceTarget)}?",
                _ => string.Empty,
            };
        }
    }

    public string ConfirmButtonText
    {
        get
        {
            return PendingKind switch
            {
                PendingChangeKind.TaskDisable when _pendingTask is { } task =>
                    task.Info.Name == "BattCtl" ? "Disable BattCtl" : "Disable task",
                PendingChangeKind.ServiceChange => "Change startup type",
                _ => "Confirm",
            };
        }
    }

    public string CancelButtonText
    {
        get
        {
            return PendingKind switch
            {
                PendingChangeKind.TaskDisable when _pendingTask is { Info.Name: "BattCtl" } =>
                    "Keep BattCtl enabled",
                PendingChangeKind.TaskDisable => "Keep task enabled",
                PendingChangeKind.ServiceChange => "Cancel",
                _ => "Cancel",
            };
        }
    }

    // The confirm button is only enabled when the change is actually allowed
    // right now (the recovery guard for BattCtl, non-empty confirmation state
    // otherwise).
    public bool CanConfirmPendingChange
    {
        get
        {
            return PendingKind switch
            {
                PendingChangeKind.TaskDisable when _pendingTask is { Info.Name: "BattCtl" } =>
                    _recoveryTask is { Exists: true, Enabled: true },
                PendingChangeKind.TaskDisable => true,
                PendingChangeKind.ServiceChange => _pendingService is not null,
                _ => false,
            };
        }
    }

    private static string TargetText(ServiceStartType target) =>
        target == ServiceStartType.Automatic ? "Automatic" : "Manual";

    private readonly HashSet<string> _pendingIds = new(StringComparer.Ordinal);

    public bool IsPending(string id) => _pendingIds.Contains(id);

    public bool CanChange(TaskRow row) =>
        row.Info.CanToggle && row.Info.ReadOnlyReason is null && !IsPending(row.Id);

    public bool CanChange(StartupAppRow row) =>
        row.Info.CanToggle && row.Info.ReadOnlyReason is null && !IsPending(row.Id);

    public bool CanChange(ServiceRow row) =>
        row.Info.CanToggle && row.Info.ReadOnlyReason is null && !IsPending(row.Id);

    public ServicesStartupViewModel(
        BattCtlClient client,
        WindowsManagementService management,
        DispatcherQueue dispatcher)
    {
        _client = client;
        _management = management;
        _dispatcher = dispatcher;
    }

    public async Task RefreshAsync()
    {
        ThrowIfDisposed();
        IsLoading = true;
        try
        {
            var token = _disposal.Token;
            var tasks = Task.Run(_management.ReadBattCtlTasks, token);
            var startup = Task.Run(_management.ReadStartupApps, token);
            var services = Task.Run(_management.ReadServices, token);

            await ApplyGroupAsync(tasks, ok => ApplyTasks(ok), nameof(TasksFailed)).ConfigureAwait(true);
            await ApplyGroupAsync(startup, ok => ApplyStartupApps(ok), nameof(StartupAppsFailed)).ConfigureAwait(true);
            await ApplyGroupAsync(services, ok => ApplyServices(ok), nameof(ServicesFailed)).ConfigureAwait(true);

            RaisePropertyChanged(nameof(HasError));
            RaisePropertyChanged(nameof(ErrorMessage));
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task ApplyGroupAsync<T>(
        Task<T> read,
        Action<T> apply,
        string failureFlag)
    {
        Exception? failure = null;
        T result = default!;
        try
        {
            result = await read.ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        if (failure is not null)
        {
            // Keep the previous rows: a failed read must never be rendered as
            // an empty or "disabled" group.
            SetFailure(failureFlag, true);
            return;
        }

        SetFailure(failureFlag, false);
        apply(result);
    }

    private void SetFailure(string flag, bool value)
    {
        switch (flag)
        {
            case nameof(TasksFailed):
                TasksFailed = value;
                if (!value) TasksLoaded = true;
                break;
            case nameof(StartupAppsFailed):
                StartupAppsFailed = value;
                if (!value) StartupAppsLoaded = true;
                break;
            case nameof(ServicesFailed):
                ServicesFailed = value;
                if (!value) ServicesLoaded = true;
                break;
        }
    }

    private void ApplyTasks(IReadOnlyList<BattCtlTaskInfo> list)
    {
        Tasks.Clear();
        _recoveryTask = null;
        foreach (var info in list)
        {
            if (info.IsRecoveryTask)
            {
                _recoveryTask = info;
                continue;
            }
            Tasks.Add(new TaskRow(info) { IsPending = IsPending(info.Name) });
        }

        RaisePropertyChanged(nameof(CanConfirmPendingChange));
    }

    private void ApplyStartupApps(IReadOnlyList<StartupAppInfo> list)
    {
        StartupApps.Clear();
        foreach (var info in list.OrderBy(i => i.FriendlyName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(i => i.SourceDisplay, StringComparer.CurrentCultureIgnoreCase))
        {
            StartupApps.Add(new StartupAppRow(info) { IsPending = IsPending(info.Id) });
        }
    }

    private void ApplyServices(IReadOnlyList<WindowsServiceInfo> list) => ApplyServiceFilter(list);

    // The default view is non-Microsoft Automatic and Manual services. The
    // checkbox widens it to every enumerated service, including Microsoft,
    // protected, unknown, and disabled ones (all read-only rows).
    private void ApplyServiceFilter(IReadOnlyList<WindowsServiceInfo>? fresh = null)
    {
        var source = fresh;
        if (source is null)
        {
            // Re-filter the unfiltered cache.
            source = _unfilteredServices;
            if (source is null) return;
        }
        else
        {
            _unfilteredServices = source;
        }

        Services.Clear();
        // Order by name only. Sorting by start type would move a row the moment
        // the user toggles it, so the row that slides into its place looks like
        // the neighbour that changed.
        foreach (var info in source
            .Where(i => ShowMicrosoftServices
                || (!i.IsMicrosoft && i.StartType is ServiceStartType.Automatic or ServiceStartType.Manual))
            .OrderBy(i => i.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            Services.Add(new ServiceRow(info) { IsPending = IsPending(info.Name) });
        }

        UpdateRevertedServices(source);
        RaisePropertyChanged(nameof(HasRevertedServices));
        RaisePropertyChanged(nameof(RevertedSummary));
    }

    // Compares what the user last asked for with what the service reports now.
    // A mismatch means another program rewrote the start type after BattCtl
    // changed it; the owning app is named so the cause is not a mystery.
    private void UpdateRevertedServices(IReadOnlyList<WindowsServiceInfo> source)
    {
        var reverted = new List<string>();
        foreach (var info in source)
        {
            if (info.StartType is not (ServiceStartType.Automatic or ServiceStartType.Manual))
            {
                continue;
            }

            if (!_intents.Intents.TryGetValue(info.Name, out var intent))
            {
                continue;
            }

            var actual = info.StartType.ToString();
            if (string.Equals(intent.Target, actual, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var owner = info.OwnerName.Length > 0 ? info.OwnerName : info.Publisher;
            var ownerText = owner.Length > 0 ? $" by {owner}" : string.Empty;
            reverted.Add($"{info.DisplayName} is {actual} again{ownerText} (you set {intent.Target})");
        }

        _revertedServices = reverted;
    }

    private IReadOnlyList<WindowsServiceInfo>? _unfilteredServices;

    // ---------------- task changes --------------------------------------------

    public async Task RequestTaskChangeAsync(BattCtlTaskInfo task, bool desired)
    {
        ThrowIfDisposed();
        if (!task.CanToggle || task.ReadOnlyReason is not null)
        {
            SetOutcome(task.ReadOnlyReason ?? $"The {task.Name} task cannot be changed here.", error: true);
            return;
        }

        // High-risk disables go through the inline confirmation first; the
        // switch is restored to the confirmed state by the page.
        if (!desired && task.Name is "BattCtl" or "BattCtlResume")
        {
            _pendingTask = new TaskRow(task);
            _pendingService = null;
            PendingKind = PendingChangeKind.TaskDisable;
            RaisePropertyChanged(nameof(HasPendingConfirmation));
            RaisePropertyChanged(nameof(ConfirmationMessage));
            RaisePropertyChanged(nameof(ConfirmButtonText));
            RaisePropertyChanged(nameof(CancelButtonText));
            RaisePropertyChanged(nameof(CanConfirmPendingChange));
            return;
        }

        await ExecuteTaskChangeAsync(task, desired).ConfigureAwait(true);
    }

    private async Task ExecuteTaskChangeAsync(BattCtlTaskInfo task, bool desired)
    {
        ThrowIfDisposed();
        if (IsPending(task.Name))
        {
            return;
        }

        SetRowPending(task.Name, true);
        try
        {
            await _client.SetBattCtlTaskEnabledAsync(task.Name, desired, _disposal.Token).ConfigureAwait(true);
            await RefreshTasksGroupAsync().ConfigureAwait(true);

            // The verified OS value decides the message; the read-back could
            // still disagree with what the worker reported.
            var confirmed = Tasks.FirstOrDefault(t => t.Info.Name == task.Name)?.Info;
            if (confirmed is { Enabled: var enabled, Exists: true } && enabled == desired)
            {
                SetOutcome(
                    desired ? $"The {task.Name} task is enabled." : $"The {task.Name} task is disabled.",
                    error: false);
            }
            else
            {
                SetOutcome(
                    $"The {task.Name} task state could not be confirmed. Refresh and try again.",
                    error: true);
            }
        }
        catch (BattCtlException exception)
        {
            SetOutcome($"Could not change the {task.Name} task: {exception.Message}", error: true);
            await RefreshTasksGroupAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            SetOutcome($"Could not change the {task.Name} task: {exception.Message}", error: true);
            await RefreshTasksGroupAsync().ConfigureAwait(true);
        }
        finally
        {
            SetRowPending(task.Name, false);
        }
    }

    private async Task RefreshTasksGroupAsync()
    {
        try
        {
            var list = await Task.Run(_management.ReadBattCtlTasks, _disposal.Token).ConfigureAwait(true);
            SetFailure(nameof(TasksFailed), false);
            ApplyTasks(list);
        }
        catch (Exception)
        {
            SetFailure(nameof(TasksFailed), true);
        }
        RaisePropertyChanged(nameof(HasError));
        RaisePropertyChanged(nameof(ErrorMessage));
    }

    private void SetRowPending(string id, bool pending)
    {
        if (pending) _pendingIds.Add(id); else _pendingIds.Remove(id);

        foreach (var row in Tasks) if (row.Id == id) row.IsPending = pending;
        foreach (var row in StartupApps) if (row.Id == id) row.IsPending = pending;
        foreach (var row in Services) if (row.Id == id) row.IsPending = pending;
    }

    // ---------------- startup changes -----------------------------------------

    public async Task RequestStartupChange(StartupAppInfo item, bool desired)
    {
        ThrowIfDisposed();
        if (!item.CanToggle || item.ReadOnlyReason is not null)
        {
            SetOutcome(item.ReadOnlyReason ?? "This startup entry cannot be changed here.", error: true);
            return;
        }

        if (IsPending(item.Id))
        {
            return;
        }

        SetRowPending(item.Id, true);
        try
        {
            await Task.Run(() => _management.SetStartupApproval(item, desired), _disposal.Token)
                .ConfigureAwait(true);
            var list = await Task.Run(_management.ReadStartupApps, _disposal.Token).ConfigureAwait(true);
            SetFailure(nameof(StartupAppsFailed), false);
            ApplyStartupApps(list);

            var confirmed = StartupApps.FirstOrDefault(r => r.Id == item.Id)?.Info;
            if (confirmed is { IsEnabled: var enabled } && enabled == desired)
            {
                SetOutcome(
                    desired
                        ? $"{item.FriendlyName} will run at sign-in."
                        : $"{item.FriendlyName} will not run at sign-in. The original entry is kept.",
                    error: false);
            }
            else
            {
                SetOutcome($"The startup state for {item.FriendlyName} could not be confirmed.", error: true);
            }
        }
        catch (Exception exception)
        {
            SetOutcome($"Could not change {item.FriendlyName}: {exception.Message}", error: true);
        }
        finally
        {
            SetRowPending(item.Id, false);
        }
    }

    // ---------------- service changes -----------------------------------------

    public async Task RequestServiceChange(WindowsServiceInfo service, ServiceStartType target)
    {
        ThrowIfDisposed();
        if (!service.CanToggle || service.ReadOnlyReason is not null)
        {
            SetOutcome(service.ReadOnlyReason ?? "This service cannot be changed here.", error: true);
            return;
        }

        if (target is not (ServiceStartType.Automatic or ServiceStartType.Manual))
        {
            SetOutcome("Only Automatic and Manual start types can be set.", error: true);
            return;
        }

        if (service.StartType == target)
        {
            return;
        }

        // Inline warning confirmation before any SYSTEM command is sent.
        _pendingService = new ServiceRow(service);
        _pendingServiceTarget = target;
        _pendingTask = null;
        PendingKind = PendingChangeKind.ServiceChange;
        RaisePropertyChanged(nameof(HasPendingConfirmation));
        RaisePropertyChanged(nameof(ConfirmationMessage));
        RaisePropertyChanged(nameof(ConfirmButtonText));
        RaisePropertyChanged(nameof(CancelButtonText));
        RaisePropertyChanged(nameof(CanConfirmPendingChange));
        await Task.CompletedTask.ConfigureAwait(true);
    }

    public async Task ConfirmPendingChange()
    {
        ThrowIfDisposed();
        switch (PendingKind)
        {
            case PendingChangeKind.TaskDisable when _pendingTask is { } row:
                await ClearPendingConfirmationAsync().ConfigureAwait(true);
                await ExecuteTaskChangeAsync(row.Info, desired: false).ConfigureAwait(true);
                break;

            case PendingChangeKind.ServiceChange when _pendingService is { } row:
                var target = _pendingServiceTarget;
                await ClearPendingConfirmationAsync().ConfigureAwait(true);
                await ExecuteServiceChangeAsync(row.Info, target).ConfigureAwait(true);
                break;
        }
    }

    public void CancelPendingChange()
    {
        _pendingTask = null;
        _pendingService = null;
        PendingKind = PendingChangeKind.None;
        RaisePropertyChanged(nameof(HasPendingConfirmation));
        RaisePropertyChanged(nameof(ConfirmationMessage));
        RaisePropertyChanged(nameof(ConfirmButtonText));
        RaisePropertyChanged(nameof(CancelButtonText));
        RaisePropertyChanged(nameof(CanConfirmPendingChange));
    }

    private async Task ClearPendingConfirmationAsync()
    {
        _pendingTask = null;
        _pendingService = null;
        PendingKind = PendingChangeKind.None;
        await Task.CompletedTask.ConfigureAwait(true);
        RaisePropertyChanged(nameof(HasPendingConfirmation));
        RaisePropertyChanged(nameof(ConfirmationMessage));
        RaisePropertyChanged(nameof(ConfirmButtonText));
        RaisePropertyChanged(nameof(CancelButtonText));
        RaisePropertyChanged(nameof(CanConfirmPendingChange));
    }

    private async Task ExecuteServiceChangeAsync(WindowsServiceInfo service, ServiceStartType target)
    {
        ThrowIfDisposed();
        if (IsPending(service.Name))
        {
            return;
        }

        SetRowPending(service.Name, true);
        try
        {
            await _client.SetServiceStartTypeAsync(service.Name, target, _disposal.Token).ConfigureAwait(true);
            var list = await Task.Run(_management.ReadServices, _disposal.Token).ConfigureAwait(true);
            SetFailure(nameof(ServicesFailed), false);
            ApplyServiceFilter(list);

            var confirmed = Services.FirstOrDefault(r => r.Id == service.Name)?.Info;
            if (confirmed is { StartType: var actual } && actual == target)
            {
                // Remember the request so a later refresh can explain a value
                // that another program has already put back.
                _intents.Record(service.Name, actual);
                SetOutcome(
                    $"The {service.DisplayName} startup type is now {TargetText(target)}.",
                    error: false);
            }
            else
            {
                SetOutcome(
                    $"The {service.DisplayName} startup type could not be confirmed. Refresh and try again.",
                    error: true);
            }
        }
        catch (BattCtlException exception)
        {
            SetOutcome($"Could not change {service.DisplayName}: {exception.Message}", error: true);
            await RefreshServicesGroupAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            SetOutcome($"Could not change {service.DisplayName}: {exception.Message}", error: true);
            await RefreshServicesGroupAsync().ConfigureAwait(true);
        }
        finally
        {
            SetRowPending(service.Name, false);
        }
    }

    private async Task RefreshServicesGroupAsync()
    {
        try
        {
            var list = await Task.Run(_management.ReadServices, _disposal.Token).ConfigureAwait(true);
            SetFailure(nameof(ServicesFailed), false);
            ApplyServiceFilter(list);
        }
        catch (Exception)
        {
            SetFailure(nameof(ServicesFailed), true);
        }
        RaisePropertyChanged(nameof(HasError));
        RaisePropertyChanged(nameof(ErrorMessage));
    }

    public void DismissOutcome() => HasOutcomeMessage = false;

    private void SetOutcome(string message, bool error)
    {
        OutcomeMessage = message;
        OutcomeIsError = error;
        HasOutcomeMessage = true;
    }

    private void ThrowIfDisposed()
    {
        if (_disposal.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(ServicesStartupViewModel));
        }
    }

    public void Dispose()
    {
        _disposal.Cancel();
        _disposal.Dispose();
    }
}
