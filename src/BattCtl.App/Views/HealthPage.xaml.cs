using BattCtl.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace BattCtl.App.Views;

public sealed partial class HealthPage : Page
{
    private bool _wasEngaged;
    private bool _pendingFocusStop;

    public HealthPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += OnActualThemeChanged;
    }

    public MainViewModel ViewModel => App.ViewModel;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Seed from the current engaged state on load so opening Health while a
        // cycle is already running does not look like a fresh idle -> engaged
        // transition and steal keyboard focus.
        _wasEngaged = ViewModel.CalibrationEngaged;
        ViewModel.ValuesUpdated += UpdateValues;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        SyncStorage();
        UpdateValues();
        SyncInfoBar();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.ValuesUpdated -= UpdateValues;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        if (ViewModel.CalibrationEngaged)
        {
            ApplyStepperBrushes(ViewModel.CalibrationPhaseStep);
        }
    }

    private void SyncStorage() => NoDrivesText.Visibility = ViewModel.HasDisks ? Visibility.Collapsed : Visibility.Visible;

    private void DiskStatus_Loaded(object sender, RoutedEventArgs e) => DiskStatus_ThemeChanged((FrameworkElement)sender, e);

    private void DiskStatus_ThemeChanged(FrameworkElement sender, object args)
    {
        if (sender.DataContext is DiskRow disk)
        {
            var key = disk.Severity switch
            {
                InfoBarSeverity.Success => "SystemFillColorSuccessBrush",
                InfoBarSeverity.Warning => "SystemFillColorCautionBrush",
                InfoBarSeverity.Error => "SystemFillColorCriticalBrush",
                _ => "TextFillColorSecondaryBrush"
            };
            if (Application.Current.Resources.TryGetValue(key, out var resource) && resource is Brush brush)
            {
                if (sender is TextBlock label)
                {
                    label.Foreground = brush;
                }
                else if (sender is ProgressBar bar)
                {
                    bar.Foreground = brush;
                }
            }
        }
    }

    private void UpdateValues()
    {
        ValueFade.SetText(DesignValue, ViewModel.DesignCapacityText);
        ValueFade.SetText(FullValue, ViewModel.FullChargeCapacityText);
        ValueFade.SetText(WearValue, ViewModel.WearText);
        ValueFade.SetText(HealthSummary, ViewModel.HealthSummaryText);
        ValueFade.SetText(StateValue, ViewModel.StateText);
        ValueFade.SetText(PowerValue, ViewModel.PowerText);
        ValueFade.SetText(CycleValue, ViewModel.CycleCountText);
        ValueFade.SetText(VoltageValue, ViewModel.VoltageText);
        ValueFade.SetText(RateValue, ViewModel.RateText);
        ValueFade.SetText(RemainingValue, ViewModel.RemainingCapacityText);
        ValueFade.SetText(EstimatedValue, ViewModel.EstimatedTimeText);
        if (ViewModel.GamingPresent)
        {
            ValueFade.SetText(CpuTempValue, ViewModel.CpuTempText);
            ValueFade.SetText(GpuTempValue, ViewModel.GpuTempText);
            ValueFade.SetText(CpuFanValue, ViewModel.CpuFanRpmText);
            ValueFade.SetText(GpuFanValue, ViewModel.GpuFanRpmText);
        }

        UpdateCalibrationCard();
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        var name = e.PropertyName;
        if (string.IsNullOrEmpty(name) || name == nameof(MainViewModel.HasDisks))
        {
            SyncStorage();
        }

        if (string.IsNullOrEmpty(name) || name == nameof(MainViewModel.HasError))
        {
            SyncInfoBar();
        }

        // ValuesUpdated already runs on every telemetry/snapshot tick; filter
        // PropertyChanged down to the discrete state/message/visibility flips.
        if (string.IsNullOrEmpty(name)
            || name is nameof(MainViewModel.CalibrationEngaged)
                or nameof(MainViewModel.ShowCalibrationCard)
                or nameof(MainViewModel.ShowContent)
                or nameof(MainViewModel.CanStartCalibration)
                or nameof(MainViewModel.IsCalibrationPending)
                or nameof(MainViewModel.HasCalibrationWarning)
                or nameof(MainViewModel.CalibrationWarningText)
                or nameof(MainViewModel.CalibrationWarningIsError))
        {
            UpdateCalibrationCard();
        }
    }

    private void SyncInfoBar()
    {
        RefreshInfoBar.Message = ViewModel.ErrorText ?? string.Empty;
        RefreshInfoBar.IsOpen = ViewModel.HasError && ViewModel.HasSnapshot;
    }

    private void RefreshInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        ViewModel.DismissError();
    }

    // ---- Calibration card --------------------------------------------------

    // Runs on every values update and on calibration property changes. All
    // elements are declared in XAML; this only sets text, visibility, brushes
    // and button state.
    private void UpdateCalibrationCard()
    {
        var engaged = ViewModel.CalibrationEngaged;
        var hasWarning = ViewModel.HasCalibrationWarning;
        var cardSupported = ViewModel.ShowCalibrationCard && ViewModel.ShowContent;
        var transitionedToEngaged = engaged && !_wasEngaged;
        _wasEngaged = engaged;

        // Keep the card visible whenever engaged (Stop stays reachable on a
        // degraded snapshot), whenever a warning is waiting to be read or
        // dismissed, or whenever calibration is supported on a healthy page.
        var visible = engaged || hasWarning || cardSupported;
        CalibrationCard.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

        // In the warning-only degraded state (!engaged && !cardSupported),
        // collapse both inner panels so only CalibrationWarningBar renders
        // rather than a disabled idle card.
        var showIdle = !engaged && cardSupported;
        CalibrationIdlePanel.Visibility = showIdle ? Visibility.Visible : Visibility.Collapsed;
        CalibrationEngagedPanel.Visibility = engaged ? Visibility.Visible : Visibility.Collapsed;

        // Card-level warning bar: updated in every state so start refusals,
        // AC-stop reasons, and unrestored-limit errors remain visible when idle.
        CalibrationWarningBar.Severity = ViewModel.CalibrationWarningIsError
            ? InfoBarSeverity.Error
            : InfoBarSeverity.Warning;
        CalibrationWarningBar.Message = ViewModel.CalibrationWarningText ?? string.Empty;
        CalibrationWarningBar.IsOpen = hasWarning;

        // Warning-only card: with both panels collapsed the InfoBar is the
        // only content and would render without a title.
        CalibrationWarningBar.Title = !engaged && !cardSupported
            ? "Battery calibration"
            : string.Empty;

        // Clear any open confirmation when leaving the supported idle view.
        if (!showIdle && CalibrationConfirmPanel.Visibility == Visibility.Visible)
        {
            CalibrationConfirmPanel.Visibility = Visibility.Collapsed;
            CalibrationUnderstandCheck.IsChecked = false;
        }

        if (engaged)
        {
            // Active claims to be running; pending/unverified must not.
            CalibrationHeading.Text = ViewModel.IsCalibrationActive
                ? "Calibration is running"
                : ViewModel.IsCalibrationPending
                    ? "Calibration is starting"
                    : "Calibration is being verified";

            ValueFade.SetRunText(CalibrationPercentRun, CalibrationPercentBlock, ViewModel.CalibrationPercentText);
            // A Run is not a UIElement and has no Visibility, so the "%" glyph
            // is emptied instead; without a reading the whole line collapses
            // and no "—%" placeholder is ever rendered.
            CalibrationPercentSign.Text = ViewModel.HasPercent ? "%" : string.Empty;
            CalibrationPercentBlock.Visibility = ViewModel.HasPercent ? Visibility.Visible : Visibility.Collapsed;
            CalibrationStateText.Text = ViewModel.CalibrationStateText;

            var step = ViewModel.CalibrationPhaseStep;
            ApplyStepperBrushes(step);

            var phaseCopy =
                $"Phases are inferred from battery readings. Current phase: {ViewModel.CalibrationPhaseLabel}.";
            CalibrationPhaseText.Text = phaseCopy;

            var percentA11y = ViewModel.HasPercent
                ? $"Battery charge {ViewModel.CalibrationPercentText} percent, {ViewModel.CalibrationStateText}"
                : $"Battery charge unknown, {ViewModel.CalibrationStateText}";
            AutomationProperties.SetName(CalibrationPercentBlock, percentA11y);

            var stepA11y = step is >= 1 and <= 3
                ? $"Step {step} of 3: {ViewModel.CalibrationPhaseLabel}. Phases are inferred from battery readings."
                : phaseCopy;
            AutomationProperties.SetName(CalibrationPhaseText, stepA11y);

            var note = ViewModel.CalibrationNote;
            CalibrationNoteText.Text = note ?? string.Empty;
            CalibrationNoteText.Visibility = string.IsNullOrEmpty(note)
                ? Visibility.Collapsed
                : Visibility.Visible;

            CalibrationFullBar.IsOpen = ViewModel.CalibrationFullAfterDischarge;

            CalibrationProgress.Visibility = ViewModel.IsCalibrationPending
                ? Visibility.Visible
                : Visibility.Collapsed;
            StopCalibrationButton.Content = ViewModel.CalibrationStopLabel;
            StopCalibrationButton.IsEnabled = !ViewModel.IsCalibrationPending;
        }
        else if (showIdle)
        {
            CalibrationSavedLimit.Text = ViewModel.CalibrationSavedLimitNote;
            UpdateStartButton();
            // The prepare button and the confirm panel swap visibility; keep
            // them in sync whenever the card returns to idle.
            PrepareCalibrationButton.Visibility = CalibrationConfirmPanel.Visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        if (visible)
        {
            ReorderCalibrationCard(engaged);
        }

        // When transitioning from idle to engaged, move focus to Stop once it
        // becomes enabled. If a start request is still pending (Stop disabled),
        // defer the focus until the pending state clears.
        if (transitionedToEngaged)
        {
            _pendingFocusStop = true;
        }

        if (_pendingFocusStop && engaged && StopCalibrationButton.IsEnabled)
        {
            _pendingFocusStop = false;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (ViewModel.CalibrationEngaged && StopCalibrationButton.IsEnabled)
                {
                    StopCalibrationButton.Focus(FocusState.Programmatic);
                }
            });
        }
        else if (!engaged)
        {
            _pendingFocusStop = false;
        }
    }

    // Only step 1, 2 or 3 receives the accent bottom border. Phase 0 (none) and
    // phase 4 (100% after discharge, carried by CalibrationFullBar) leave all
    // three steps neutral.
    private void ApplyStepperBrushes(int step)
    {
        var accent = ResolveBrush("AccentFillColorDefaultBrush");
        var neutral = ResolveBrush("DividerStrokeColorDefaultBrush");

        SetStepActive(CalibrationStep1, step == 1, accent, neutral);
        SetStepActive(CalibrationStep2, step == 2, accent, neutral);
        SetStepActive(CalibrationStep3, step == 3, accent, neutral);
    }

    private static void SetStepActive(Border step, bool active, Brush? accent, Brush? neutral)
    {
        var brush = active ? accent : neutral;
        if (brush is not null)
        {
            step.BorderBrush = brush;
        }
    }

    private static Brush? ResolveBrush(string key)
    {
        return Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush
            : null;
    }

    // Reorders within HealthRoot: title is index 0; engaged sits at index 1
    // (directly under the title); idle sits immediately before RefreshInfoBar
    // (or at the end if RefreshInfoBar is absent).
    private void ReorderCalibrationCard(bool engaged)
    {
        if (CalibrationCard.Parent is not Panel container || container.Children.Count == 0)
        {
            return;
        }

        var currentIndex = container.Children.IndexOf(CalibrationCard);
        if (currentIndex < 0)
        {
            return;
        }

        int desiredExistingIndex;
        if (engaged)
        {
            desiredExistingIndex = Math.Min(1, container.Children.Count - 1);
        }
        else
        {
            var refreshIndex = container.Children.IndexOf(RefreshInfoBar);
            desiredExistingIndex = refreshIndex < 0
                ? container.Children.Count - 1
                : currentIndex < refreshIndex
                    ? refreshIndex - 1
                    : refreshIndex + 1;
        }

        if (currentIndex == desiredExistingIndex)
        {
            return;
        }

        container.Children.RemoveAt(currentIndex);

        int insertIndex;
        if (engaged)
        {
            insertIndex = Math.Min(1, container.Children.Count);
        }
        else
        {
            var refreshIndex = container.Children.IndexOf(RefreshInfoBar);
            insertIndex = refreshIndex >= 0 ? refreshIndex : container.Children.Count;
        }

        container.Children.Insert(insertIndex, CalibrationCard);
    }

    private void UpdateStartButton()
    {
        StartCalibrationButton.IsEnabled =
            CalibrationUnderstandCheck.IsChecked == true && ViewModel.CanStartCalibration;
    }

    // ---- Calibration card events -------------------------------------------

    private void PrepareCalibration_Click(object sender, RoutedEventArgs e)
    {
        // Re-read the critical-battery policy so the warning reflects the
        // plan's current setting at confirmation time. Read-only; the app
        // never changes power policy.
        ViewModel.RefreshCriticalBatteryPolicy();
        CalibrationConfirmPanel.Visibility = Visibility.Visible;
        PrepareCalibrationButton.Visibility = Visibility.Collapsed;
    }

    private void CancelConfirm_Click(object sender, RoutedEventArgs e)
    {
        CalibrationConfirmPanel.Visibility = Visibility.Collapsed;
        PrepareCalibrationButton.Visibility = Visibility.Visible;
        CalibrationUnderstandCheck.IsChecked = false;
        UpdateStartButton();
    }

    private void CalibrationUnderstandCheck_Changed(object sender, RoutedEventArgs e)
    {
        UpdateStartButton();
    }

    private void StartCalibration_Click(object sender, RoutedEventArgs e)
    {
        if (CalibrationUnderstandCheck.IsChecked != true)
        {
            return;
        }

        _ = ViewModel.RequestCalibrationStartAsync();
    }

    private void StopCalibration_Click(object sender, RoutedEventArgs e)
    {
        _ = ViewModel.StopCalibrationAsync();
    }

    private void CalibrationWarningBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        ViewModel.DismissCalibrationMessage();
    }
}
