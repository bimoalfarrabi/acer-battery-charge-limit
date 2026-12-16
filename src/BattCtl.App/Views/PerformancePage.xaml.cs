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

        ValueFade.SetText(CpuFanCurrentValue, ViewModel.CpuFanPercentText);
        ValueFade.SetText(GpuFanCurrentValue, ViewModel.GpuFanPercentText);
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

    private void PowerModeButtons_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PowerModeButtons.SelectedItem is not RadioButton { Tag: string mode })
        {
            return;
        }

        _ = ViewModel.RequestPowerModeAsync(mode);
    }

    private void FanModeButtons_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FanModeButtons.SelectedItem is not RadioButton { Tag: string mode })
        {
            return;
        }

        _ = ViewModel.RequestFanModeAsync(mode);
    }

    private void ApplyCustomFan_Click(object sender, RoutedEventArgs e)
    {
        _ = ViewModel.RequestCustomFanAsync(ViewModel.CpuFanPercentInput, ViewModel.GpuFanPercentInput);
    }

    private void GamingInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        ViewModel.DismissGamingMessage();
    }
}
