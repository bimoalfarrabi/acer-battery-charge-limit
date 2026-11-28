using BattCtl.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BattCtl.App.Views;

public sealed partial class HealthPage : Page
{
    public HealthPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public MainViewModel ViewModel => App.ViewModel;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.ValuesUpdated += UpdateValues;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        UpdateValues();
        SyncInfoBar();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.ValuesUpdated -= UpdateValues;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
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

        UpdateCalibrationCard();
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        var name = e.PropertyName;

        if (string.IsNullOrEmpty(name) || name == nameof(MainViewModel.HasError))
        {
            SyncInfoBar();
        }

        // Calibration surfaces are updated imperatively: every calibration
        // property change re-runs the card update, which sets text and
        // visibility in place and never rebuilds controls.
        if (string.IsNullOrEmpty(name)
            || name == nameof(MainViewModel.HasPercent)
            || name == nameof(MainViewModel.ShowCalibrationCard)
            || name == nameof(MainViewModel.CanStartCalibration)
            || name.StartsWith("IsCalibration", StringComparison.Ordinal)
            || name.StartsWith("HasCalibration", StringComparison.Ordinal)
            || name.StartsWith("Calibration", StringComparison.Ordinal))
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
    // elements are declared in XAML; this only sets text, visibility, opacity
    // and button state.
    private void UpdateCalibrationCard()
    {
        var engaged = ViewModel.CalibrationEngaged;

        CalibrationIdlePanel.Visibility = engaged ? Visibility.Collapsed : Visibility.Visible;
        CalibrationEngagedPanel.Visibility = engaged ? Visibility.Visible : Visibility.Collapsed;

        // An engaged cycle must not carry a half-ticked confirmation over.
        if (engaged && CalibrationConfirmPanel.Visibility == Visibility.Visible)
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

            // Phase 4 means 100% was reached after an observed discharge:
            // every observed phase is shown at full strength. 0 means nothing
            // is inferred yet; all steps stay dimmed.
            var step = ViewModel.CalibrationPhaseStep;
            SetStepActive(CalibrationStep1, step == 1 || step == 4);
            SetStepActive(CalibrationStep2, step == 2 || step == 4);
            SetStepActive(CalibrationStep3, step == 3 || step == 4);

            CalibrationPhaseText.Text =
                $"Phases are inferred from battery readings. Current phase: {ViewModel.CalibrationPhaseLabel}.";

            var note = ViewModel.CalibrationNote;
            CalibrationNoteText.Text = note ?? string.Empty;
            CalibrationNoteText.Visibility = string.IsNullOrEmpty(note)
                ? Visibility.Collapsed
                : Visibility.Visible;

            CalibrationWarningBar.Severity = ViewModel.CalibrationWarningIsError
                ? InfoBarSeverity.Error
                : InfoBarSeverity.Warning;
            CalibrationWarningBar.Message = ViewModel.CalibrationWarningText ?? string.Empty;
            CalibrationWarningBar.IsOpen = ViewModel.HasCalibrationWarning;

            CalibrationFullBar.IsOpen = ViewModel.CalibrationFullAfterDischarge;

            CalibrationProgress.Visibility = ViewModel.IsCalibrationPending
                ? Visibility.Visible
                : Visibility.Collapsed;
            StopCalibrationButton.Content = ViewModel.CalibrationStopLabel;
            StopCalibrationButton.IsEnabled = !ViewModel.IsCalibrationPending;
        }
        else
        {
            CalibrationSavedLimit.Text = ViewModel.CalibrationSavedLimitNote;
            UpdateStartButton();
            // The prepare button and the confirm panel swap visibility; keep
            // them in sync whenever the card returns to idle.
            PrepareCalibrationButton.Visibility = CalibrationConfirmPanel.Visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        ReorderCalibrationCard(engaged);
    }

    private static void SetStepActive(Border step, bool active)
    {
        step.Opacity = active ? 1.0 : 0.35;
    }

    // Engaged promotes the card directly under the page title; idle keeps it
    // after the readings. Only touches the tree when the index differs.
    private void ReorderCalibrationCard(bool engaged)
    {
        if (CalibrationCard.Parent is not Panel container)
        {
            return;
        }

        var currentIndex = container.Children.IndexOf(CalibrationCard);
        var targetIndex = engaged ? 0 : container.Children.Count - 1;
        if (currentIndex < 0 || currentIndex == targetIndex)
        {
            return;
        }

        container.Children.Remove(CalibrationCard);
        container.Children.Insert(targetIndex, CalibrationCard);
    }

    private void UpdateStartButton()
    {
        StartCalibrationButton.IsEnabled =
            CalibrationUnderstandCheck.IsChecked == true && ViewModel.CanStartCalibration;
    }

    // ---- Calibration card events -------------------------------------------

    private void PrepareCalibration_Click(object sender, RoutedEventArgs e)
    {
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
