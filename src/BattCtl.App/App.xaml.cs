using BattCtl.App.Services;
using BattCtl.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppLifecycle;
using Windows.UI.ViewManagement;

namespace BattCtl.App;

public partial class App : Application
{
    public static MainWindow? MainWindow { get; private set; }
    public static MainViewModel ViewModel { get; private set; } = null!;
    public static UpdateService UpdateService { get; private set; } = null!;
    public static HistoryViewModel History { get; private set; } = null!;
    public static ServicesStartupViewModel? ServicesStartup { get; private set; }

    private TrayService? _tray;

    public App()
    {
        InitializeComponent();

        // A tray utility has no console; keep a crash log next to the snapshot cache.
        UnhandledException += (_, eventArgs) => LogFatal("UnhandledException", eventArgs.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
            LogFatal("AppDomain.UnhandledException", eventArgs.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
            LogFatal("UnobservedTaskException", eventArgs.Exception);

        var background = new UISettings().GetColorValue(UIColorType.Background);
        RequestedTheme = (background.R + background.G + background.B) / 3 < 128
            ? ApplicationTheme.Dark
            : ApplicationTheme.Light;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // The view model must exist before the window navigates: DashboardPage
        // and HealthPage bind App.ViewModel during x:Bind's initial evaluation,
        // which runs inside the Frame navigation below.
        ViewModel = new MainViewModel(
            new BattCtlClient(),
            new SnapshotCache(),
            Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()
                ?? throw new InvalidOperationException("The UI thread has no DispatcherQueue."));
        UpdateService = new UpdateService();

        // History must exist before the window navigates: HistoryPage binds
        // App.History during x:Bind's initial evaluation, which runs inside
        // the Frame navigation below.
        History = new HistoryViewModel(new HistoryStore());

        // ServicesStartup must exist before the window navigates:
        // ServicesStartupPage binds App.ServicesStartup during x:Bind's
        // initial evaluation, which runs inside the Frame navigation below.
        ServicesStartup = new ServicesStartupViewModel(
            new BattCtlClient(),
            new WindowsManagementService(),
            Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()
                ?? throw new InvalidOperationException("The UI thread has no DispatcherQueue."));

        ShowMainWindow();

        _tray = new TrayService();
        try
        {
            _tray.Initialize();
            // Tray events fire on the tray message-loop thread; hop to the UI thread.
            _tray.ShowRequested += () => MainWindow?.DispatcherQueue.TryEnqueue(ShowMainWindow);
            _tray.QuitRequested += () => MainWindow?.DispatcherQueue.TryEnqueue(() => _ = QuitAsync());
            _tray.ToggleRequested += () => MainWindow?.DispatcherQueue.TryEnqueue(
                async () => await ViewModel.ToggleLimitFromTrayAsync());
            _tray.CalibrationOpenRequested += () => MainWindow?.DispatcherQueue.TryEnqueue(ShowCalibration);
            _tray.CalibrationStopRequested += () => MainWindow?.DispatcherQueue.TryEnqueue(async () =>
            {
                // The stop round trip can take a while and can throw (mailbox
                // IO); show the window so the user sees progress, and never let
                // the tray thread's exception reach the process.
                ShowMainWindow();
                try
                {
                    await ViewModel.StopCalibrationAsync("Stopped from the tray.");
                }
                catch (Exception exception)
                {
                    LogFatal("Tray calibration stop", exception);
                }
            });
        }
        catch (Exception exception)
        {
            LogFatal("TrayService.Initialize", exception);
            _tray = null;
        }

        if (_tray is not null)
        {
            ViewModel.PropertyChanged += (_, eventArgs) =>
            {
                if (eventArgs.PropertyName is "" or nameof(MainViewModel.TrayTooltip))
                {
                    _tray.SetTooltip(ViewModel.TrayTooltip);
                }

                if (eventArgs.PropertyName is "" or nameof(MainViewModel.CalibrationEngaged))
                {
                    _tray.SetCalibrationActive(ViewModel.CalibrationEngaged);
                    _tray.SetLimitEnabled(ViewModel.LimitToggleEnabled);
                }
            };
            _tray.SetTooltip(ViewModel.TrayTooltip);
            _tray.SetCalibrationActive(ViewModel.CalibrationEngaged);
            _tray.SetLimitEnabled(ViewModel.LimitToggleEnabled);
        }

        // Update install must never run while a firmware calibration is on —
        // including a pending start whose command was already written, or an
        // unverified one whose confirmation read has not landed.
        UpdateService.CalibrationActiveProvider = () => ViewModel.CalibrationEngaged;

        // A second launch (or the single-instance redirect in Program) shows the
        // window; Program's own handler only calls Activate(), which cannot
        // unhide a tray-hidden window.
        AppInstance.GetCurrent().Activated += (_, _) =>
            MainWindow?.DispatcherQueue.TryEnqueue(ShowMainWindow);

        _ = ViewModel.InitializeAsync();

        // One silent update check per launch, fire-and-forget: never block
        // first paint on the network.
        if (UpdateService.AutoCheckEnabled)
        {
            _ = UpdateService.CheckForUpdatesAsync(manual: false, ViewModel.ShutdownToken);
        }
    }

    public void ShowMainWindow()
    {
        if (MainWindow is null)
        {
            MainWindow = new MainWindow();
        }

        MainWindow.AppWindow.Show();
        MainWindow.Activate();
    }

    public void ShowCalibration()
    {
        ShowMainWindow();
        MainWindow?.NavigateTo(typeof(Views.HealthPage));
    }

    private bool _quitDialogOpen;

    public async Task QuitAsync()
    {
        // Double-invocation guard: a second tray Quit while the dialog is up
        // must not stack a second dialog over the first.
        if (_quitDialogOpen)
        {
            return;
        }

        // Pending covers an in-flight start or stop: a start already written to
        // the worker can still turn calibration on, so quitting now is unsafe.
        if (!ViewModel.CalibrationEngaged)
        {
            Quit();
            return;
        }

        _quitDialogOpen = true;
        try
        {
            var window = MainWindow;
            if (window?.Content?.XamlRoot is not { } xamlRoot)
            {
                // No window to ask in: leave everything running rather than
                // killing a live calibration silently.
                ShowMainWindow();
                return;
            }

            ShowMainWindow();
            // Engaged but not active and not pending means the state could not
            // be verified yet (unverified start or unknown snapshot), not that
            // a start is in flight; the wording must not claim one is.
            var title = ViewModel.IsCalibrationActive
                ? "Battery calibration is running"
                : ViewModel.IsCalibrationPending
                    ? "Battery calibration is starting"
                    : "Battery calibration state is being verified";
            var content = ViewModel.IsCalibrationActive
                ? "Calibration is still running. Quitting with it on leaves the cycle to the firmware; the app will no longer keep the machine awake."
                : ViewModel.IsCalibrationPending
                    ? "A calibration start is in flight and may still turn the cycle on. Quitting now leaves its outcome to the firmware; the app will no longer keep the machine awake."
                    : "The calibration state could not be verified yet and may still be on. Quitting now leaves its outcome to the firmware; the app will no longer keep the machine awake.";
            var dialog = new ContentDialog
            {
                XamlRoot = xamlRoot,
                Title = title,
                // A pending or unverified start may still turn the cycle on; a
                // confirmed active one is definitely running.
                Content = content,
                PrimaryButtonText = "Stop calibration and quit",
                SecondaryButtonText = "Leave calibration on and quit",
                CloseButtonText = "Keep BattCtl running",
                DefaultButton = ContentDialogButton.Primary,
            };

            var result = await dialog.ShowAsync();
            switch (result)
            {
                case ContentDialogResult.Primary:
                    var stopped = await ViewModel.StopCalibrationAsync();
                    // StopCalibrationAsync awaits any in-flight start first and
                    // decides from a fresh snapshot; only a fresh "still on or
                    // still pending/unverified" keeps the app alive.
                    if (ViewModel.CalibrationEngaged)
                    {
                        // Use exactly what the view model observed; never claim
                        // the firmware "still reports on" when it may simply be
                        // unreadable.
                        var error = new ContentDialog
                        {
                            XamlRoot = xamlRoot,
                            Title = "Calibration could not be verified off",
                            Content = ViewModel.HasCalibrationWarning && ViewModel.CalibrationWarningText is { } warning
                                ? warning
                                : "The stop could not be verified. BattCtl stays running so it can keep the machine awake.",
                            CloseButtonText = "OK",
                        };
                        await error.ShowAsync();
                        return;
                    }

                    if (stopped && ViewModel.HasCalibrationRestoreWarning)
                    {
                        // HasCalibrationRestoreWarning is only true for a real
                        // observed problem (mismatched or unverifiable limit);
                        // unknown values never trigger this dialog.
                        var followUp = new ContentDialog
                        {
                            XamlRoot = xamlRoot,
                            Title = "Saved limit was not restored",
                            Content = "Calibration stopped, but the saved charge limit was not restored. Quit anyway, or keep BattCtl running to fix it from Settings?",
                            PrimaryButtonText = "Quit anyway",
                            CloseButtonText = "Keep running",
                            DefaultButton = ContentDialogButton.Close,
                        };
                        // Only the explicit Quit anyway tears down. Enter,
                        // Escape, clicking outside, or Close keeps the app
                        // running.
                        if (await followUp.ShowAsync() != ContentDialogResult.Primary)
                        {
                            return;
                        }
                    }

                    Quit();
                    break;

                case ContentDialogResult.Secondary:
                    // Firmware keeps calibrating; the idle-sleep prevention ends
                    // with the process.
                    Quit();
                    break;
            }
        }
        finally
        {
            _quitDialogOpen = false;
        }
    }

    public void Quit()
    {
        // Unsubscribes OS events and stops the telemetry timer; the window's
        // Closed handler only hides the window, so this is the one teardown path.
        // Dispose also cancels the shutdown token and releases the power request.
        ViewModel.Dispose();
        History.Dispose();
        ServicesStartup?.Dispose();
        _tray?.Dispose();
        Environment.Exit(0);
    }

    internal static void LogFatal(string source, Exception? exception)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BattCtl.App");
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, "error.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}: {exception}\n\n");
        }
        catch
        {
        }
    }
}
