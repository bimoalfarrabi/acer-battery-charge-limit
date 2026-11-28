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

    private bool _isCardEngaged;

    private void ReorderCard()
    {
        var container = (StackPanel)CalibrationCard.Parent;
        if (container is null) return;
        
        var currentIndex = container.Children.IndexOf(CalibrationCard);
        var targetIndex = ViewModel.CalibrationEngaged ? 0 : container.Children.Count - 1;
        
        if (currentIndex != targetIndex)
        {
            container.Children.Remove(CalibrationCard);
            container.Children.Insert(targetIndex, CalibrationCard);
        }
    }

    private void UpdateCalibrationCard()
    {
        if (!ViewModel.ShowCalibrationCard) return;

        var engaged = ViewModel.CalibrationEngaged;
        if (engaged == _isCardEngaged && CalibrationCardContent.Children.Count > 0)
        {
            return;
        }

        _isCardEngaged = engaged;
        CalibrationCardContent.Children.Clear();

        if (engaged)
        {
            BuildEngagedUI();
        }
        else
        {
            BuildIdleUI();
        }
        ReorderCard();
    }

    private void BuildIdleUI()
    {
        var root = CalibrationCardContent;

        var header = new TextBlock { Text = "Battery calibration", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] };
        root.Children.Add(header);

        root.Children.Add(new TextBlock { Text = "Firmware cycle: charge to 100%, discharge, recharge. Takes 12+ hours. AC must stay connected.", TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["BodySecondaryTextBlockStyle"] });
        root.Children.Add(new TextBlock { Text = ViewModel.CalibrationSavedLimitNote, Style = (Style)Application.Current.Resources["CaptionSecondaryTextBlockStyle"] });

        var prepareBtn = new Button { Content = "Prepare calibration", Margin = new Thickness(0, 10, 0, 0) };
        var confirmPanel = new StackPanel { Spacing = 10, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        
        prepareBtn.Click += (s, e) => {
            prepareBtn.Visibility = Visibility.Collapsed;
            confirmPanel.Visibility = Visibility.Visible;
        };

        // Safety lines
        var lines = new[]
        {
            "AC must stay connected; unplugging stops calibration.",
            "Sleep, shutdown, or closing the lid interrupts the cycle.",
            "You can keep using the device, but the cycle takes longer.",
            "Stop manually after recharge; firmware does not announce completion."
        };

        foreach (var line in lines)
        {
            confirmPanel.Children.Add(new TextBlock { Text = "• " + line, TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["CaptionSecondaryTextBlockStyle"] });
        }

        var check = new CheckBox { Content = "I understand" };
        var startBtn = new Button { Content = "Start calibration", IsEnabled = false, Margin = new Thickness(0, 5, 0, 0) };
        var cancelBtn = new Button { Content = "Cancel", Margin = new Thickness(5, 5, 0, 0) };

        check.Checked += (s, e) => startBtn.IsEnabled = ViewModel.CanStartCalibration;
        check.Unchecked += (s, e) => startBtn.IsEnabled = false;

        startBtn.Click += async (s, e) => await ViewModel.RequestCalibrationStartAsync();
        cancelBtn.Click += (s, e) => {
            prepareBtn.Visibility = Visibility.Visible;
            confirmPanel.Visibility = Visibility.Collapsed;
            check.IsChecked = false;
        };

        var btnPanel = new StackPanel { Orientation = Orientation.Horizontal };
        btnPanel.Children.Add(startBtn);
        btnPanel.Children.Add(cancelBtn);

        confirmPanel.Children.Add(check);
        confirmPanel.Children.Add(btnPanel);

        root.Children.Add(prepareBtn);
        root.Children.Add(confirmPanel);
    }

    private void BuildEngagedUI()
    {
        var root = CalibrationCardContent;
        root.Children.Add(new TextBlock { Text = "Calibration is running", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
        root.Children.Add(new TextBlock { Text = $"{ViewModel.CalibrationPercentText} • {ViewModel.CalibrationStateText}", Style = (Style)Application.Current.Resources["BodySecondaryTextBlockStyle"] });
        
        // Stepper
        var stepper = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        for (int i = 1; i <= 3; i++)
        {
            var text = i switch { 1 => "Charge to 100%", 2 => "Discharge", 3 => "Recharge to 100%", _ => "" };
            var step = new TextBlock { Text = $"{i} {text}" };
            if (ViewModel.CalibrationPhaseStep == i)
            {
                // Accent color? Need to access system accent.
                // Just use strong style for now.
                step.Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
            }
            stepper.Children.Add(step);
        }
        root.Children.Add(stepper);

        root.Children.Add(new TextBlock { Text = "Phases are inferred from battery readings.", Style = (Style)Application.Current.Resources["CaptionSecondaryTextBlockStyle"] });
        
        if (!string.IsNullOrEmpty(ViewModel.CalibrationNote))
        {
            root.Children.Add(new TextBlock { Text = ViewModel.CalibrationNote, Style = (Style)Application.Current.Resources["CaptionSecondaryTextBlockStyle"] });
        }

        if (ViewModel.HasCalibrationWarning)
        {
            var warning = new InfoBar { 
                Message = ViewModel.CalibrationWarningText, 
                IsOpen = true, 
                Severity = ViewModel.CalibrationWarningIsError ? InfoBarSeverity.Error : InfoBarSeverity.Warning,
                AutomationProperties = { LiveSetting = Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite }
            };
            root.Children.Add(warning);
        }

        var stopBtn = new Button { Content = ViewModel.CalibrationStopLabel, IsEnabled = !ViewModel.IsCalibrationPending };
        stopBtn.Click += async (s, e) => await ViewModel.StopCalibrationAsync();
        root.Children.Add(stopBtn);
    }




    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is "" or nameof(MainViewModel.HasError))
        {
            SyncInfoBar();
        }
        
        if (e.PropertyName is "" or nameof(MainViewModel.CalibrationEngaged) or nameof(MainViewModel.ShowCalibrationCard))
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
}
