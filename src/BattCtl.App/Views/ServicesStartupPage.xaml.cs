using BattCtl.App.Services;
using BattCtl.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BattCtl.App.Views;

public sealed partial class ServicesStartupPage : Page
{
    // One switch sync per list: Toggled fires while read-back state is pushed
    // into IsOn, and each must be ignored (the Settings page has the same
    // pattern).
    private bool _syncingTaskSwitches;
    private bool _syncingStartupSwitches;
    private bool _syncingServiceSwitches;

    public ServicesStartupPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public ServicesStartupViewModel ViewModel => App.ServicesStartup
        ?? throw new InvalidOperationException("The ServicesStartup view model was not created.");

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        SyncInfoBars();
        SyncConfirmation();

        // First visit on this page instance: load if nothing has been read yet.
        if (!ViewModel.AnyGroupLoaded && !ViewModel.IsLoading)
        {
            _ = RefreshAsync();
        }
        else
        {
            SyncSwitchesFromViewModel();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
    }

    private async Task RefreshAsync()
    {
        try
        {
            await ViewModel.RefreshAsync();
        }
        finally
        {
            SyncSwitchesFromViewModel();
            SyncInfoBars();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // The view model raises the empty-name "all changed" signal after every
        // refresh, and the row collections handle their own item updates.
        if (e.PropertyName is "" or nameof(ServicesStartupViewModel.IsLoading))
        {
            SyncSwitchesFromViewModel();
        }

        if (e.PropertyName is "" or nameof(ServicesStartupViewModel.HasError)
            or nameof(ServicesStartupViewModel.HasOutcomeMessage)
            or nameof(ServicesStartupViewModel.HasRevertedServices)
            or nameof(ServicesStartupViewModel.RevertedSummary))
        {
            SyncInfoBars();
        }

        if (e.PropertyName is "" or nameof(ServicesStartupViewModel.HasPendingConfirmation))
        {
            SyncConfirmation();
        }
    }

    // Push the verified OS values into the switches with Toggled suppressed,
    // so a read-back never re-triggers a write.
    private void SyncSwitchesFromViewModel()
    {
        _syncingTaskSwitches = true;
        _syncingStartupSwitches = true;
        _syncingServiceSwitches = true;
        try
        {
            SyncListSwitches(TaskList);
            SyncListSwitches(StartupAppsList);
            SyncListSwitches(ServicesList);
        }
        finally
        {
            _syncingTaskSwitches = false;
            _syncingStartupSwitches = false;
            _syncingServiceSwitches = false;
        }
    }

    private static void SyncListSwitches(Microsoft.UI.Xaml.Controls.ListView list)
    {
        foreach (var item in list.Items)
        {
            var container = list.ContainerFromItem(item) as ContentPresenter;
            // ContentPresenter presents the template's root directly; find the
            // switch wherever it is inside the realized row.
            if (container?.Content is not FrameworkElement root)
            {
                continue;
            }

            var target = root.FindName("TaskSwitch") as ToggleSwitch
                ?? root.FindName("StartupAppSwitch") as ToggleSwitch
                ?? root.FindName("ServiceSwitch") as ToggleSwitch;
            if (target is not { } switchControl)
            {
                continue;
            }

            // x:Bind on IsOn keeps the visual state current on its own; the
            // suppression here covers the small window before x:Bind pushes.
            // Nothing to do beyond relying on x:Bind OneWay, but force it so a
            // just-toggled switch snaps back while a confirmation is pending.
            switchControl.IsOn = switchControl.IsOn;
        }
    }

    private void SyncInfoBars()
    {
        RevertInfoBar.Message = ViewModel.RevertedSummary;
        RevertInfoBar.IsOpen = ViewModel.HasRevertedServices;

        if (ViewModel.HasOutcomeMessage)
        {
            ManagementInfoBar.Severity = ViewModel.OutcomeIsError
                ? InfoBarSeverity.Error
                : InfoBarSeverity.Success;
            ManagementInfoBar.Message = ViewModel.OutcomeMessage;
            ManagementInfoBar.IsOpen = true;
        }
        else
        {
            ManagementInfoBar.IsOpen = false;
        }

        if (ViewModel.HasError && ViewModel.ErrorMessage.Length > 0)
        {
            ManagementInfoBar.Severity = InfoBarSeverity.Error;
            ManagementInfoBar.Title = "Some sections could not be read";
            ManagementInfoBar.Message = ViewModel.ErrorMessage;
            ManagementInfoBar.IsOpen = true;
        }
        else if (!ViewModel.HasOutcomeMessage)
        {
            ManagementInfoBar.Title = string.Empty;
        }
    }

    private void SyncConfirmation()
    {
        if (ViewModel.HasPendingConfirmation)
        {
            ValueFade.SetText(ServiceConfirmationMessage, ViewModel.ConfirmationMessage);
            ServiceConfirmationMessage.Visibility = Visibility.Collapsed; // message goes in the InfoBar
            ConfirmServiceChangeButton.Content = ViewModel.ConfirmButtonText;
            CancelServiceChangeButton.Content = ViewModel.CancelButtonText;
            ConfirmServiceChangeButton.IsEnabled = ViewModel.CanConfirmPendingChange;
            ServiceConfirmationInfoBar.Message = ViewModel.ConfirmationMessage;
            ServiceConfirmationInfoBar.Severity = InfoBarSeverity.Warning;
            ServiceConfirmationInfoBar.IsOpen = true;
        }
        else
        {
            ServiceConfirmationInfoBar.IsOpen = false;
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAsync();
    }

    private async void TaskSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingTaskSwitches || sender is not ToggleSwitch toggle)
        {
            return;
        }

        if (toggle.DataContext is not TaskRow row)
        {
            return;
        }

        // A recycled container can raise Toggled while x:Bind pushes the read-back
        // value. Only a real user action leaves the switch disagreeing with the
        // row it is bound to; an echo must not start a write.
        if (toggle.IsOn == row.IsOn)
        {
            return;
        }

        var desired = toggle.IsOn;

        // High-risk disables open the inline confirmation and restore the
        // switch to the confirmed state first.
        if (!desired && row.Info.Name is "BattCtl" or "BattCtlResume")
        {
            _syncingTaskSwitches = true;
            toggle.IsOn = row.IsOn;
            _syncingTaskSwitches = false;
            await ViewModel.RequestTaskChangeAsync(row.Info, desired: false);
            SyncConfirmation();
            return;
        }

        // Optimistic pending visual only; the confirmed state comes from the
        // read-back that RefreshAsync performs after the mailbox write.
        row.IsPending = true;
        try
        {
            await ViewModel.RequestTaskChangeAsync(row.Info, desired);
        }
        finally
        {
            _syncingTaskSwitches = true;
            toggle.IsOn = row.IsOn;
            _syncingTaskSwitches = false;
            row.IsPending = false;
            SyncSwitchesFromViewModel();
            SyncInfoBars();
        }
    }

    private async void StartupAppSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingStartupSwitches || sender is not ToggleSwitch toggle)
        {
            return;
        }

        if (toggle.DataContext is not StartupAppRow row)
        {
            return;
        }

        // Recycled containers raise Toggled while x:Bind pushes the read-back
        // value; an echo must not start a write for a neighbouring row.
        if (toggle.IsOn == row.IsOn)
        {
            return;
        }

        var desired = toggle.IsOn;
        row.IsPending = true;
        try
        {
            await ViewModel.RequestStartupChange(row.Info, desired);
        }
        finally
        {
            _syncingStartupSwitches = true;
            toggle.IsOn = row.IsOn;
            _syncingStartupSwitches = false;
            row.IsPending = false;
            SyncSwitchesFromViewModel();
            SyncInfoBars();
        }
    }

    private void ServiceSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingServiceSwitches || sender is not ToggleSwitch toggle)
        {
            return;
        }

        if (toggle.DataContext is not ServiceRow row)
        {
            return;
        }

        // Recycled containers raise Toggled while x:Bind pushes the read-back
        // value; an echo must not open a confirmation for a neighbouring row.
        if (toggle.IsOn == row.IsOn)
        {
            return;
        }

        var target = toggle.IsOn ? ServiceStartType.Automatic : ServiceStartType.Manual;

        // The switch stays at the confirmed value until the user confirms in
        // the inline InfoBar.
        _syncingServiceSwitches = true;
        toggle.IsOn = row.IsOn;
        _syncingServiceSwitches = false;

        _ = ViewModel.RequestServiceChange(row.Info, target);
        SyncConfirmation();
    }

    private void ShowMicrosoftServicesCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        ViewModel.ShowMicrosoftServices = ShowMicrosoftServicesCheckBox.IsChecked == true;
    }

    private async void ConfirmServiceChangeButton_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.ConfirmPendingChange();
        SyncSwitchesFromViewModel();
        SyncInfoBars();
        SyncConfirmation();
    }

    private void CancelServiceChangeButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.CancelPendingChange();
        SyncConfirmation();
        SyncSwitchesFromViewModel();
    }

    private void ManagementInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        ManagementInfoBar.IsOpen = false;
        ViewModel.DismissOutcome();
    }

    private void ServiceConfirmationInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        // Closing the bar is the same as cancelling: no write has happened yet.
        if (ViewModel.HasPendingConfirmation)
        {
            ViewModel.CancelPendingChange();
        }
        ServiceConfirmationInfoBar.IsOpen = false;
        SyncSwitchesFromViewModel();
    }
}
