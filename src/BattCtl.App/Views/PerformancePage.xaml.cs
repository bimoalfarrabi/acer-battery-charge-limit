using BattCtl.App.Services;
using BattCtl.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BattCtl.App.Views;

public sealed partial class PerformancePage : Page
{
    public PerformancePage()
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
        GamingErrorBlock.Text = ViewModel.GamingErrorText;

        // Custom slider rows carry the confirmed firmware percents, so the
        // thumb position can be read against what the fans are doing now.
        ValueFade.SetText(AcCpuFanCurrentValue, ViewModel.CpuFanPercentText);
        ValueFade.SetText(AcGpuFanCurrentValue, ViewModel.GpuFanPercentText);
        ValueFade.SetText(DcCpuFanCurrentValue, ViewModel.CpuFanPercentText);
        ValueFade.SetText(DcGpuFanCurrentValue, ViewModel.GpuFanPercentText);

        ValueFade.SetText(PowerContextValue, ViewModel.PowerContextText);
        ValueFade.SetText(PowerModeCurrentValue, ViewModel.PowerModeText);
        ValueFade.SetText(FanModeCurrentValue, ViewModel.FanModeText);
        ValueFade.SetText(CpuTempValue, ViewModel.CpuTempText);
        ValueFade.SetText(GpuTempValue, ViewModel.GpuTempText);
        ValueFade.SetText(CpuFanDetailValue, ViewModel.CpuFanRpmText);
        ValueFade.SetText(GpuFanDetailValue, ViewModel.GpuFanRpmText);
        ValueFade.SetText(BatteryBoostValue, ViewModel.BatteryBoostText);
        ValueFade.SetText(CoolBoostValue, ViewModel.CoolBoostText);
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not ("" or nameof(MainViewModel.HasGamingMessage)
            or nameof(MainViewModel.GamingMessageIsError)))
        {
            return;
        }

        SyncInfoBar();
    }

    private void SyncInfoBar()
    {
        GamingInfoBar.Severity = ViewModel.GamingMessageIsError
            ? InfoBarSeverity.Error
            : InfoBarSeverity.Warning;
        GamingInfoBar.Message = ViewModel.GamingMessage ?? string.Empty;
        GamingInfoBar.IsOpen = ViewModel.HasGamingMessage;
    }

    private void AcPowerModeButtons_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AcPowerModeButtons.SelectedItem is not RadioButton { Tag: string mode })
        {
            return;
        }

        _ = ViewModel.RequestPowerModeAsync("ac", mode);
    }

    private void DcPowerModeButtons_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DcPowerModeButtons.SelectedItem is not RadioButton { Tag: string mode })
        {
            return;
        }

        _ = ViewModel.RequestPowerModeAsync("dc", mode);
    }

    private void AcFanModeButtons_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AcFanModeButtons.SelectedItem is not RadioButton { Tag: string mode })
        {
            return;
        }

        _ = ViewModel.RequestFanModeAsync("ac", mode);
    }

    private void DcFanModeButtons_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DcFanModeButtons.SelectedItem is not RadioButton { Tag: string mode })
        {
            return;
        }

        _ = ViewModel.RequestFanModeAsync("dc", mode);
    }

    private void ApplyAcCustomFan_Click(object sender, RoutedEventArgs e)
    {
        _ = ViewModel.RequestCustomFanAsync("ac", ViewModel.AcCpuFanPercentInput, ViewModel.AcGpuFanPercentInput);
    }

    private void ApplyDcCustomFan_Click(object sender, RoutedEventArgs e)
    {
        _ = ViewModel.RequestCustomFanAsync("dc", ViewModel.DcCpuFanPercentInput, ViewModel.DcGpuFanPercentInput);
    }

    private void GamingInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        ViewModel.DismissGamingMessage();
    }
}
