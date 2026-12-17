using System.Text.Json;
using BattCtl.App.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace BattCtl.App.ViewModels;

// Single source of truth for the three pages and the tray tooltip.
// Every worker round trip costs ~930ms, so: cached first paint, optimistic
// toggle, and reconciliation against the authoritative read-back.
// Battery telemetry that the OS gives us for free (percent, state, rate, wear)
// comes from the BatteryMonitor instead, so it updates without touching the
// worker mailbox; the worker stays authoritative for limit, GPU, voltage and
// cycle count.
public sealed class MainViewModel : ObservableObject
{
    private const string UnknownValue = "\u2014"; // em dash, only ever a data placeholder glyph

    private readonly BattCtlClient _client;
    private readonly SnapshotCache _cache;
    private readonly CancellationTokenSource _shutdownTokenSource = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;
    private readonly PowerRequest _powerRequest = new();
    private readonly CalibrationSession _calibrationSession = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _calibrationTimer;

    private Snapshot? _snapshot;
    private BatteryReading? _live;
    private bool _refreshInFlight;
    private bool? _pendingLimitTarget;
    private string? _errorText;
    private string? _limitMessage;
    private bool _limitMessageIsError;
    private bool? _pendingGpuTarget;
    private string? _gpuMessage;
    private bool _gpuMessageIsError;
    private bool _reapplyPending;
    private string? _reapplyMessage;
    private bool _reapplySucceeded;

    // Gaming (NitroSense bridge) card state, per power context: the AC
    // (charger) and DC (battery) groups each carry their own saved
    // preference (desiredAcMode/desiredDcMode and the fan equivalents on
    // the snapshot), their own optimistic display value while a request is
    // in flight, and their own pending flags, so picking a mode in one
    // group never moves the other group's radios. Selecting a mode in the
    // inactive group only saves that preference; selecting in the active
    // group applies it now. Mirrors the GPU pending/message pattern.
    private string? _pendingAcPowerMode;
    private string? _pendingDcPowerMode;
    private string? _pendingAcFanMode;
    private string? _pendingDcFanMode;
    private bool _gamingAcPowerModePending;
    private bool _gamingDcPowerModePending;
    private bool _gamingAcFanModePending;
    private bool _gamingDcFanModePending;
    private bool _gamingAcCustomFanPending;
    private bool _gamingDcCustomFanPending;
    private string? _gamingMessage;
    private bool _gamingMessageIsError;
    // Local "Custom" selections (unlock the sliders before any command is
    // sent), one per context; see the fan request methods below.
    private string? _acFanModeOverride;
    private string? _dcFanModeOverride;
    // Custom slider positions, one pair per context. Seeded from the
    // confirmed firmware percents until the user drags them (see
    // ApplySnapshot), then owned by each slider until Apply.
    private int _acCpuFanPercentInput = 50;
    private int _acGpuFanPercentInput = 50;
    private int _dcCpuFanPercentInput = 50;
    private int _dcGpuFanPercentInput = 50;
    // A slider the user has dragged since the last seed: polls skip it so a
    // background refresh cannot pull the thumb back mid-drag. Seeding clears
    // the flag; the slider property setters set it (see below).
    private bool _acCpuSliderDirty;
    private bool _acGpuSliderDirty;
    private bool _dcCpuSliderDirty;
    private bool _dcGpuSliderDirty;

    // Calibration card state. _calibrationPending covers both directions of a
    // round trip; _calibrationStopInFlight guards Stop's reentry separately,
    // because a second Stop while the first is awaiting the worker must not
    // queue a duplicate calibration:off behind it.
    private bool _calibrationPending;
    private bool _calibrationStopInFlight;
    private bool _calibrationPendingIsStop;
    private string? _calibrationWarningText;
    private bool _calibrationWarningIsError;

    // calibration:on was accepted by the worker, but the confirming snapshot
    // read failed: the cycle may be running and nothing may treat it as off.
    private bool _calibrationStartUnverified;

    // The last confirmed calibration stop left the saved limit missing or
    // mismatched. Drives the quit follow-up in App instead of a raw snapshot
    // field comparison, which false-positives when either value is unknown.
    private bool _calibrationRestoreWarning;

    // Whether the unverified state came from an unresolved stop (true) or an
    // unresolved start (false): a later On == false resolves it with the
    // matching message and, for a stop, the restore-warning check.
    private bool _unverifiedFromStop;

    // The stop round trip in flight; a second caller awaits it instead of
    // starting a duplicate calibration:off or claiming "still on".
    private Task<bool>? _stopTask;

    // App-initiated calibration:off after a cycle ended outside the app
    // (CLI stop, firmware timeout, a resume restore the app missed).
    // One at a time; never stacked behind BattCtlResume or a parallel stop.
    private bool _externalRestoreInFlight;

    // Set when RefreshAsync is called while another refresh is in flight;
    // consumed once in finally so the queued refresh runs exactly once.
    private bool _refreshQueued;

    // Consecutive confirmed PowerOnline==false *reading events* (deduplicated
    // by the monitor), not timer ticks; two unplugs in a burst of events still
    // count toward two only if two readings actually said "off".
    private int _acOffStreak;
    private bool _acStopFired;

    // AC-loss verification: two WinRT "off" readings alone are not enough —
    // the WinRT layer reports NotPresent (read as "off") while the firmware's
    // discharge phase runs on AC. Before sending calibration:off, a fresh
    // worker snapshot must confirm powerOnline is explicitly false. Guarded
    // against concurrent confirmations, with a bounded retry cooldown so an
    // unverifiable read does not hammer the worker every telemetry tick.
    private bool _acConfirmInFlight;

    // Monotonic milliseconds (Environment.TickCount64); DateTimeOffset.Now is
    // discontinuous across a system clock change or resume.
    private long _lastAcVerifyAttempt;
    private const long AcVerifyCooldownMs = 30_000;

    private const string AcVerifyWarning = "Could not verify AC power. Calibration is still on.";

    // Whether the AC-verify note is currently the warning on the card. Tracked
    // so it is cleared only when it was the one shown, and so it never
    // overwrites a different calibration warning.
    private bool _acVerifyWarningActive;

    public MainViewModel(BattCtlClient client, SnapshotCache cache, DispatcherQueue dispatcher)
    {
        _client = client;
        _cache = cache;
        _dispatcher = dispatcher;
        Telemetry = new BatteryMonitor(dispatcher);
        Telemetry.ReadingChanged += OnTelemetryReading;
        Telemetry.Resumed += OnResumed;
        Telemetry.Start();
        RefreshCriticalBatteryPolicy();
    }

    // Set when the active power plan's critical-battery action (AC) is not
    // "Do nothing": Windows may hibernate or shut down at the critical level
    // even on AC, cutting the discharge short before the recharge. Read-only
    // check; the app never changes the policy itself.
    public const string CriticalBatteryWarningConst =
        "Windows may hibernate or shut down at its critical battery level, even while plugged in. " +
        "That stops calibration before it recharges. Set Power Options > Battery > " +
        "Critical battery action > Plugged in to \"Do nothing\" before starting, and change it back afterward.";

    private bool _showCriticalBatteryWarning;

    public bool ShowCriticalBatteryWarning => _showCriticalBatteryWarning;

    public string CriticalBatteryWarningText => CriticalBatteryWarningConst;

    // Re-read on startup and whenever the start confirmation opens. A failed
    // read is non-fatal: the warning simply stays off.
    public void RefreshCriticalBatteryPolicy()
    {
        var action = PowerPolicy.ReadAcCriticalBatteryAction();
        var show = action is not null && action != 0;
        if (_showCriticalBatteryWarning == show)
        {
            return;
        }

        _showCriticalBatteryWarning = show;
        RaisePropertyChanged(nameof(ShowCriticalBatteryWarning));
    }

    public BatteryMonitor Telemetry { get; }

    public void Dispose()
    {
        Telemetry.ReadingChanged -= OnTelemetryReading;
        Telemetry.Resumed -= OnResumed;
        Telemetry.Dispose();
        StopCalibrationTimer();
        _powerRequest.Dispose();
        Shutdown();
    }

    private void OnTelemetryReading(object? sender, BatteryReading reading)
    {
        var previousPowerOnline = _live?.PowerOnline;
        var previousPhase = _calibrationSession.CurrentPhase;
        var engaged = CalibrationEngaged;

        _live = reading;

        // The session infers its phase from live readings only, and AC loss
        // breaks the evidence chain inside Observe. Runs before the handlers
        // below so the phase the UI paints is the one this reading produced.
        if (_calibrationSession.Active)
        {
            _calibrationSession.Observe(reading.Percent, reading.State, reading.PowerOnline);
        }

        _ = OnCalibrationTelemetry(reading);

        // Edge-triggered worker refresh, only while the cycle is engaged: an AC
        // flip or a phase change means the worker's snapshot likely moved too.
        // Idle plug/unplug events never cost a worker round trip. RefreshAsync
        // is reentrancy-safe.
        var powerEdge = engaged && previousPowerOnline != reading.PowerOnline;
        var phaseEdge = engaged && _calibrationSession.Active &&
                        _calibrationSession.CurrentPhase != previousPhase;
        if (powerEdge || phaseEdge)
        {
            _ = RefreshAsync();
        }

        // Only the projections that read the live value; never a blanket raise.
        RaisePropertyChanged(nameof(PercentText));
        RaisePropertyChanged(nameof(HasPercent));
        RaisePropertyChanged(nameof(StateText));
        RaisePropertyChanged(nameof(PowerText));
        RaisePropertyChanged(nameof(StateSummaryText));
        RaisePropertyChanged(nameof(RateText));
        RaisePropertyChanged(nameof(RateLineText));
        RaisePropertyChanged(nameof(RemainingCapacityText));
        RaisePropertyChanged(nameof(EstimatedTimeText));
        RaisePropertyChanged(nameof(FullChargeCapacityText));
        RaisePropertyChanged(nameof(DesignCapacityText));
        RaisePropertyChanged(nameof(WearText));
        RaisePropertyChanged(nameof(HealthText));
        RaisePropertyChanged(nameof(HealthValue));
        RaisePropertyChanged(nameof(HasWear));
        RaisePropertyChanged(nameof(HealthSummaryText));
        RaisePropertyChanged(nameof(HasBattery));
        RaisePropertyChanged(nameof(ShowContent));
        RaisePropertyChanged(nameof(TrayTooltip));
        RaiseCalibrationProperties();

        // The pages paint imperatively from UpdateValues(), so a property-name
        // raise alone would leave the live percent and rate frozen on screen.
        // ValuesUpdated is the repaint signal for both pages; it must fire for
        // telemetry exactly as it does for a worker snapshot.
        ValuesUpdated?.Invoke();
    }

    public CancellationToken ShutdownToken => _shutdownTokenSource.Token;

    // ---- Raw state ------------------------------------------------------

    public Snapshot? Snapshot
    {
        get => _snapshot;
        private set
        {
            if (SetProperty(ref _snapshot, value))
            {
                Disks = value?.Disks?.OfType<DiskInfo>().ToArray() ?? Array.Empty<DiskInfo>();
                DiskRows = Disks.Select(disk => new DiskRow(disk)).ToArray();
                RaisePropertyChanged(nameof(DiskRows));
                RaisePropertyChanged(nameof(Disks));
                RaisePropertyChanged(nameof(HasDisks));
                RaisePropertyChanged(nameof(DisksSummaryText));
                RaisePropertyChanged(nameof(WorstDiskStatus));
                RaisePropertyChanged(nameof(HottestDiskTempText));
            RaisePropertyChanged(nameof(StorageSummaryText));
            }
        }
    }

    public IReadOnlyList<DiskInfo> Disks { get; private set; } = Array.Empty<DiskInfo>();
    public IReadOnlyList<DiskRow> DiskRows { get; private set; } = Array.Empty<DiskRow>();
    public bool HasDisks => Disks.Count > 0;

    public static string DiskStatusText(DiskInfo? disk) => (disk?.EffectiveStatus ?? disk?.Status) switch
    {
        "good" => "Good",
        "warning" => "Caution",
        "bad" => "Bad",
        _ => "Unknown"
    };

    public static InfoBarSeverity DiskSeverity(DiskInfo? disk) => (disk?.EffectiveStatus ?? disk?.Status) switch
    {
        "good" => InfoBarSeverity.Success,
        "warning" => InfoBarSeverity.Warning,
        "bad" => InfoBarSeverity.Error,
        _ => InfoBarSeverity.Informational
    };

    private IEnumerable<IGrouping<InfoBarSeverity, DiskInfo>> DiskGroups =>
        Disks.GroupBy(DiskSeverity).OrderByDescending(group => group.Key switch
        {
            InfoBarSeverity.Error => 3,
            InfoBarSeverity.Warning => 2,
            InfoBarSeverity.Informational => 1,
            _ => 0
        });

    public InfoBarSeverity WorstDiskStatus => DiskGroups.FirstOrDefault()?.Key ?? InfoBarSeverity.Informational;
    public string DisksSummaryText => HasDisks
        ? string.Join(", ", DiskGroups.Select(group => $"{group.Count()} {DiskStatusText(group.First())}"))
        : "No drives reported";

    private static string TemperatureText(double? value) => value is double c ? $"{c:0.#} °C" : UnknownValue;
    public string HottestDiskTempText => TemperatureText(Disks.Max(disk => disk.TemperatureC));
    public string StorageSummaryText
    {
        get
        {
            var summary = DisksSummaryText;
            if (Disks.Any(disk => disk.TemperatureC.HasValue))
            {
                summary += $" · Hottest drive: {HottestDiskTempText}";
            }
            if (Disks.Max(disk => disk.EffectiveUsagePercent) is int usage)
            {
                summary += Disks.Count > 1 ? $" · Fullest drive: {usage}% used" : $" · {usage}% used";
            }
            return summary;
        }
    }

    public static string DiskTemperatureText(DiskInfo disk) => TemperatureText(disk.TemperatureC);
    public static string DiskSizeText(DiskInfo disk) => (disk.EffectiveSizeGb ?? disk.SizeGb) is var sz && sz is > 0 ? $"{sz:#,0.##} GB" : UnknownValue;
    public static string DiskHoursText(DiskInfo disk) => disk.PowerOnHours is >= 0 ? $"{disk.PowerOnHours:N0}" : UnknownValue;
    public static string DiskModelText(DiskInfo disk) => string.IsNullOrWhiteSpace(disk.Model) ? UnknownValue : disk.Model.Trim();

    public bool HasSnapshot => _snapshot is not null;

    public string? ErrorText
    {
        get => _errorText;
        private set
        {
            if (SetProperty(ref _errorText, value))
            {
                RaisePropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => _errorText is not null;

    // Which top-level surface a page should show. The live reading alone is
    // enough to show real content, and the worker snapshot keeps that true for
    // the very first paint before the first telemetry read lands.
    public bool HasBattery => _live?.HasValue == true || _snapshot?.Battery?.Present == true;
    public bool ShowContent => HasBattery;

    // ---- Battery projections ---------------------------------------------

    private BatteryInfo? Battery => _snapshot?.Battery;

    // The live reading, when a read has actually landed. Field-level ownership:
    // while the monitor is healthy it owns these fields outright, and the
    // worker snapshot is only the fallback for the very first paint.
    private BatteryReading? Live => _live?.HasValue == true ? _live : null;

    private int? MergedPercent => Live is { } live ? live.Percent : Battery?.Percent;

    private BatteryState MergedState => Live is { } live
        ? live.State
        : Battery?.State is string state ? ParseState(state) : BatteryState.Unknown;

    private static BatteryState ParseState(string state) => state switch
    {
        "Charging" => BatteryState.Charging,
        "Discharging" => BatteryState.Discharging,
        "NotCharging" => BatteryState.NotCharging,
        _ => BatteryState.Unknown
    };

    private bool? MergedPowerOnline => Live is { } live ? live.PowerOnline : Battery?.PowerOnline;

    private double? MergedWear => Live is { } live ? live.WearPercent : Battery?.WearPercent;

    private int? MergedEstimatedMinutes => Live is { } live
        ? live.EstimatedMinutes
        : Battery?.EstimatedMinutes;

    public string PercentText => MergedPercent?.ToString() ?? UnknownValue;
    public bool HasPercent => MergedPercent is not null;

    public string StateText => MergedState switch
    {
        BatteryState.Charging => "Charging",
        BatteryState.Discharging => "Discharging",
        BatteryState.NotCharging => "Not charging",
        _ => "Unknown"
    };

    public string PowerText => MergedPowerOnline switch
    {
        true => "AC connected",
        false => "On battery",
        null => UnknownValue
    };

    public string StateSummaryText
    {
        get
        {
            if (MergedState == BatteryState.Unknown && MergedPowerOnline is null)
            {
                return UnknownValue;
            }

            var state = MergedState == BatteryState.Unknown ? null : StateText;
            var power = MergedPowerOnline is null ? null : PowerText;
            return string.Join(" \u00B7 ", new[] { state, power }.Where(s => s is not null));
        }
    }

    public string WearText => MergedWear is double wear ? $"{wear:0.0}%" : UnknownValue;

    public string HealthText => MergedWear is double wear ? $"{100.0 - wear:0.0}%" : UnknownValue;

    // Floor for the progress bar binding only; HasWear keeps the bar hidden
    // when wear is unknown, so this 0 never reaches a text label.
    public double HealthValue => MergedWear is double wear ? Math.Clamp(100.0 - wear, 0, 100) : 0;

    public bool HasWear => MergedWear is not null;

    public string CycleCountText => Battery?.CycleCount?.ToString() ?? UnknownValue;

    public string VoltageText => Battery?.VoltageMv is int mv ? $"{mv / 1000.0:0.00} V" : UnknownValue;

    public string RateText => Live is { } live
        ? live.RateWatts is double watts ? $"{watts:0.0} W" : UnknownValue
        : Battery?.RateMw is int mw ? $"{mw / 1000.0:0.0} W" : UnknownValue;

    public string DesignCapacityText => (Live?.DesignCapacityMWh ?? Battery?.DesignCapacityMWh) is int d
        ? $"{d:N0} mWh"
        : UnknownValue;

    public string FullChargeCapacityText => (Live?.FullChargeCapacityMWh ?? Battery?.FullChargeCapacityMWh) is int f
        ? $"{f:N0} mWh"
        : UnknownValue;

    public string RemainingCapacityText => (Live?.RemainingCapacityMWh ?? Battery?.RemainingCapacityMWh) is int r
        ? $"{r:N0} mWh"
        : UnknownValue;

    public string EstimatedTimeText
    {
        get
        {
            if (MergedEstimatedMinutes is not int minutes)
            {
                return UnknownValue;
            }

            var span = TimeSpan.FromMinutes(minutes);
            return span.TotalHours >= 1
                ? $"{(int)span.TotalHours} h {span.Minutes} min"
                : $"{span.Minutes} min";
        }
    }

    // Only the numbers, or the one fact the line above cannot express. The line
    // above already names the state and the power source, so repeating
    // "Discharging" or "not charging" here would say the same thing twice.
    public string RateLineText
    {
        get
        {
            var rate = Live?.RateWatts;

            switch (MergedState)
            {
                case BatteryState.Charging:
                    return rate is double chargeWatts ? $"+{chargeWatts:0.0} W" : string.Empty;

                case BatteryState.Discharging:
                    if (rate is not double dischargeWatts)
                    {
                        return string.Empty;
                    }

                    var line = $"\u2212{Math.Abs(dischargeWatts):0.0} W";
                    if (MergedEstimatedMinutes is int dischargeMinutes)
                    {
                        line += $" \u00B7 {FormatLeft(dischargeMinutes)} left";
                    }

                    return line;

                // AC with no flow: the limit is why it stopped, and that is the
                // one thing the state line cannot say. While calibration runs
                // the limit is not in force, so the 80% claim would be a lie.
                case BatteryState.NotCharging when MergedPowerOnline == true:
                    if (CalibrationEngaged)
                    {
                        return $"Limit paused (calibrating, saved: {SavedLimitText})";
                    }

                    return _snapshot?.LimitOn switch
                    {
                        true => "Holding at the 80% limit",
                        false => "Charging to 100%",
                        null => string.Empty
                    };

                default:
                    return string.Empty;
            }
        }
    }

    private static string FormatLeft(int minutes)
    {
        var span = TimeSpan.FromMinutes(Math.Max(0, minutes));
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}h {span.Minutes}m"
            : $"{span.Minutes}m";
    }

    public string HealthSummaryText => MergedWear is double wear
        ? $"{100.0 - wear:0.0}% of design capacity remains"
        : "Wear could not be read";

    // ---- Charge limit ----------------------------------------------------

    public bool IsLimitPending => _pendingLimitTarget is not null;

    // What the switch shows: the user's optimistic choice while pending,
    // otherwise the last confirmed state. This is what keeps the flip instant.
    public bool LimitDisplayValue => _pendingLimitTarget ?? _snapshot?.LimitOn ?? false;

    public bool LimitToggleEnabled =>
        !IsLimitPending && !CalibrationEngaged &&
        _snapshot?.Supported == true && _snapshot?.LimitOn is not null;

    public string LimitStateText
    {
        get
        {
            // Calibration owns the firmware limit while it runs; whatever the
            // last confirmed value was, it is not in force right now.
            if (CalibrationEngaged)
            {
                return $"Charge limit paused during calibration (saved: {SavedLimitText}).";
            }

            if (_pendingLimitTarget is bool target)
            {
                return target ? "Turning the limit on\u2026" : "Turning the limit off\u2026";
            }

            return _snapshot?.LimitOn switch
            {
                true => "Charging stops at 80%.",
                false => "The battery charges to 100%.",
                null when _snapshot?.Supported == false =>
                    "State unknown. The worker could not reach the firmware charge-limit interface; battery data above is still live.",
                null => "State unknown. The worker has not reported the limit yet.",
            };
        }
    }

    public string? LimitMessage
    {
        get => _limitMessage;
        private set
        {
            if (SetProperty(ref _limitMessage, value))
            {
                RaisePropertyChanged(nameof(HasLimitMessage));
            }
        }
    }

    public bool HasLimitMessage => _limitMessage is not null;

    public bool LimitMessageIsError
    {
        get => _limitMessageIsError;
        private set => SetProperty(ref _limitMessageIsError, value);
    }

    public string SavedLimitText => _snapshot?.Desired switch
    {
        true => "On (80%)",
        false => "Off (100%)",
        null => "Unknown"
    };

    // ---- GPU --------------------------------------------------------------

    public bool IsGpuPending => _pendingGpuTarget is not null;

    public bool GpuPresent => _snapshot?.Gpu?.Present == true;

    // What the switch shows: the user's optimistic choice while pending,
    // otherwise the last confirmed state.
    public bool GpuDisplayValue => _pendingGpuTarget ?? _snapshot?.Gpu?.Enabled ?? false;

    public bool GpuToggleEnabled =>
        !IsGpuPending && _snapshot?.Gpu?.Present == true &&
        _snapshot?.Gpu?.Enabled is not null && _snapshot?.Gpu?.DrivingDisplay != true;

    public bool ShowGpuRetry =>
        GpuPresent && _snapshot?.Gpu?.Enabled is null && _pendingGpuTarget is null;

    public string GpuStateText
    {
        get
        {
            if (_pendingGpuTarget is bool target)
            {
                return target ? "Turning the GPU on\u2026" : "Turning the GPU off\u2026";
            }

            var gpu = _snapshot?.Gpu;
            if (gpu is null || gpu.Present != true)
            {
                return "State unknown. The worker has not reported the GPU.";
            }

            if (gpu.Enabled is null)
            {
                return "State unknown. The worker could not read the GPU state.";
            }

            if (gpu.DrivingDisplay == true)
            {
                return "On. This GPU is driving a display, so it cannot be turned off.";
            }

            if (gpu.Enabled == true)
            {
                return "On. Available to apps that need it.";
            }

            return gpu.ProblemCode is int code && code != 22
                ? $"Off. The device reports a problem (code {code})."
                : "Off. Apps use the Intel GPU. Screens wired to the GPU stay dark.";
        }
    }

    public string? GpuMessage
    {
        get => _gpuMessage;
        private set
        {
            if (SetProperty(ref _gpuMessage, value))
            {
                RaisePropertyChanged(nameof(HasGpuMessage));
            }
        }
    }

    public bool HasGpuMessage => _gpuMessage is not null;

    public bool GpuMessageIsError
    {
        get => _gpuMessageIsError;
        private set => SetProperty(ref _gpuMessageIsError, value);
    }

    public void DismissGpuMessage() => GpuMessage = null;

    // A guard refusal is the safety design working, not a failure, so it is a
    // warning carrying the worker's own words.
    public async Task RequestGpuChangeAsync(bool target)
    {
        if (_pendingGpuTarget is not null || target == _snapshot?.Gpu?.Enabled)
        {
            return;
        }

        _pendingGpuTarget = target;
        GpuMessage = null;
        RaiseAllPropertiesChanged();

        try
        {
            await _client.SendCommandAsync(target ? "gpu:on" : "gpu:off", _shutdownTokenSource.Token);
            var snapshot = await _client.GetSnapshotAsync(_shutdownTokenSource.Token);
            ApplySnapshot(snapshot, persist: true);

            if (snapshot.Gpu?.Enabled == target)
            {
                GpuMessage = null;
            }
            else
            {
                GpuMessageIsError = false;
                GpuMessage = "The change was sent, but the worker did not confirm it. The switch shows the last confirmed state.";
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (BattCtlException exception) when (exception.Error == BattCtlError.GpuRefused)
        {
            GpuMessageIsError = false;
            GpuMessage = exception.Message;
        }
        catch (BattCtlException exception)
        {
            GpuMessageIsError = true;
            GpuMessage = FriendlyGpuMessage(exception);
        }
        finally
        {
            _pendingGpuTarget = null;
            RaiseAllPropertiesChanged();
        }
    }

    // ---- Gaming (NitroSense bridge) ---------------------------------------
    //
    // Power mode and fan mode are saved separately for the charger (AC) and
    // for battery operation (DC). The snapshot's desiredAcMode/desiredDcMode
    // and desiredAcFan/desiredDcFan carry those saved preferences; the
    // firmware-reported powerMode/cpuFanMode/gpuFanMode/percents say what is
    // actually running right now and are shown separately in Monitoring.
    // Optimistic display + pending flag, same shape as the charge limit and
    // GPU cards above, but per context.

    public bool GamingPresent => _snapshot?.Gaming?.Present == true;

    public bool GamingHasError => _snapshot?.Gaming?.Error is not null;

    public string GamingErrorText => _snapshot?.Gaming?.Error ?? string.Empty;

    // Whether any gaming control may be interacted with: present and no
    // reported firmware error. Both context groups stay enabled while the
    // other context is active (picking there saves a preference), so the
    // guards below only layer the per-group pending checks on top of this.
    private bool GamingControlsEnabled => GamingPresent && !GamingHasError;

    // The machine's current power context, from the worker. Null when the
    // worker did not report one: no group is marked active then.
    public string? PowerContext => _snapshot?.Gaming?.PowerContext;

    public bool IsAcContext => PowerContext == "ac";

    public bool IsDcContext => PowerContext == "dc";

    public string PowerContextText => PowerContext switch
    {
        "ac" => "On charger now",
        "dc" => "On battery now",
        _ => UnknownValue
    };

    public bool IsAcPowerModePending => _gamingAcPowerModePending;

    public bool IsDcPowerModePending => _gamingDcPowerModePending;

    public bool IsAcFanModePending => _gamingAcFanModePending;

    public bool IsDcFanModePending => _gamingDcFanModePending;

    public bool IsAcCustomFanPending => _gamingAcCustomFanPending;

    public bool IsDcCustomFanPending => _gamingDcCustomFanPending;

    // Firmware state right now (not a preference): what the worker reports
    // as running. Shown in Monitoring and on the Dashboard card.
    public string? CurrentPowerMode => _snapshot?.Gaming?.PowerMode;

    // The worker reports one fan mode per channel (cpuFanMode, gpuFanMode);
    // the UI shows one combined current mode. Every write here sets both at
    // once, so they should always agree. If they disagree (set from
    // elsewhere, such as the CLI), the UI shows unknown rather than
    // picking a side.
    public string? CurrentFanMode
    {
        get
        {
            var gaming = _snapshot?.Gaming;
            if (gaming is null)
            {
                return null;
            }

            return gaming.CpuFanMode == gaming.GpuFanMode ? gaming.CpuFanMode : null;
        }
    }

    public string PowerModeText => FormatPowerMode(CurrentPowerMode);

    public string FanModeText => FormatFanMode(CurrentFanMode);

    public string PerformanceSummaryText
    {
        get
        {
            var mode = FormatPowerMode(CurrentPowerMode);
            return PowerContext switch
            {
                "ac" => $"{mode} \u00B7 On charger now",
                "dc" => $"{mode} \u00B7 On battery now",
                _ => $"{mode} mode \u00B7 {FormatFanMode(CurrentFanMode)} fan"
            };
        }
    }

    // Per-context display values: the user's optimistic choice while a
    // request is in flight, otherwise that context's saved preference. A
    // null preference means "not set": no radio is checked. The firmware
    // state above is never used to fill these in.
    public string? AcPowerModeDisplayValue => _pendingAcPowerMode ?? _snapshot?.Gaming?.DesiredAcMode;

    public string? DcPowerModeDisplayValue => _pendingDcPowerMode ?? _snapshot?.Gaming?.DesiredDcMode;

    // Local "Custom" selection (unlocks the sliders before any command is
    // sent) wins over a pending Auto/Max request, which wins over that
    // context's saved fan preference.
    public string? AcFanModeDisplayValue => _acFanModeOverride ?? _pendingAcFanMode ?? _snapshot?.Gaming?.DesiredAcFan;

    public string? DcFanModeDisplayValue => _dcFanModeOverride ?? _pendingDcFanMode ?? _snapshot?.Gaming?.DesiredDcFan;

    public bool AcPowerModeControlsEnabled => GamingControlsEnabled && !IsAcPowerModePending;

    public bool DcPowerModeControlsEnabled => GamingControlsEnabled && !IsDcPowerModePending;

    public bool AcFanModeControlsEnabled => GamingControlsEnabled && !IsAcFanModePending;

    public bool DcFanModeControlsEnabled => GamingControlsEnabled && !IsDcFanModePending;

    public bool AcCustomFanControlsEnabled =>
        AcFanModeControlsEnabled && AcFanModeDisplayValue == "custom" && !IsAcCustomFanPending;

    public bool DcCustomFanControlsEnabled =>
        DcFanModeControlsEnabled && DcFanModeDisplayValue == "custom" && !IsDcCustomFanPending;

    // Shown under each group's heading. A set preference names the mode; an
    // unset one says so plainly instead of implying a selection.
    public string AcPowerModeSavedText => FormatSavedPowerMode(_snapshot?.Gaming?.DesiredAcMode);

    public string DcPowerModeSavedText => FormatSavedPowerMode(_snapshot?.Gaming?.DesiredDcMode);

    public string AcFanModeSavedText => FormatSavedFanMode(_snapshot?.Gaming?.DesiredAcFan, _snapshot?.Gaming?.DesiredAcFanCpu, _snapshot?.Gaming?.DesiredAcFanGpu);

    public string DcFanModeSavedText => FormatSavedFanMode(_snapshot?.Gaming?.DesiredDcFan, _snapshot?.Gaming?.DesiredDcFanCpu, _snapshot?.Gaming?.DesiredDcFanGpu);

    public bool IsAcPowerModeQuiet => AcPowerModeDisplayValue == "quiet";
    public bool IsAcPowerModeDefault => AcPowerModeDisplayValue == "default";
    public bool IsAcPowerModeExtreme => AcPowerModeDisplayValue == "extreme";
    public bool IsDcPowerModeQuiet => DcPowerModeDisplayValue == "quiet";
    public bool IsDcPowerModeDefault => DcPowerModeDisplayValue == "default";
    public bool IsDcPowerModeExtreme => DcPowerModeDisplayValue == "extreme";
    public bool IsAcFanModeAuto => AcFanModeDisplayValue == "auto";
    public bool IsAcFanModeMax => AcFanModeDisplayValue == "max";
    public bool IsAcFanModeCustom => AcFanModeDisplayValue == "custom";
    public bool IsDcFanModeAuto => DcFanModeDisplayValue == "auto";
    public bool IsDcFanModeMax => DcFanModeDisplayValue == "max";
    public bool IsDcFanModeCustom => DcFanModeDisplayValue == "custom";

    // Custom slider positions, one pair per context. Seeded from the
    // confirmed state by SeedCustomFanSlidersFrom until the user drags a
    // slider; from then on that slider keeps the user's value across polls
    // until Apply confirms it (the confirmed snapshot reseeds it). A value
    // only reaches the worker on Apply.
    public int AcCpuFanPercentInput
    {
        get => _acCpuFanPercentInput;
        set
        {
            if (SetProperty(ref _acCpuFanPercentInput, Math.Clamp(value, 20, 100)))
            {
                _acCpuSliderDirty = true;
            }
        }
    }

    public int AcGpuFanPercentInput
    {
        get => _acGpuFanPercentInput;
        set
        {
            if (SetProperty(ref _acGpuFanPercentInput, Math.Clamp(value, 20, 100)))
            {
                _acGpuSliderDirty = true;
            }
        }
    }

    public int DcCpuFanPercentInput
    {
        get => _dcCpuFanPercentInput;
        set
        {
            if (SetProperty(ref _dcCpuFanPercentInput, Math.Clamp(value, 20, 100)))
            {
                _dcCpuSliderDirty = true;
            }
        }
    }

    public int DcGpuFanPercentInput
    {
        get => _dcGpuFanPercentInput;
        set
        {
            if (SetProperty(ref _dcGpuFanPercentInput, Math.Clamp(value, 20, 100)))
            {
                _dcGpuSliderDirty = true;
            }
        }
    }

    public string CpuTempText => _snapshot?.Gaming?.CpuTempC is int c ? $"{c}\u00B0C" : UnknownValue;
    public string GpuTempText => _snapshot?.Gaming?.GpuTempC is int g ? $"{g}\u00B0C" : UnknownValue;
    public string SystemTempText => _snapshot?.Gaming?.SystemTempC is int s ? $"{s}\u00B0C" : UnknownValue;
    public string CpuFanRpmText => _snapshot?.Gaming?.CpuFanRpm is int rpm ? $"{rpm:N0} RPM" : UnknownValue;
    public string GpuFanRpmText => _snapshot?.Gaming?.GpuFanRpm is int rpm ? $"{rpm:N0} RPM" : UnknownValue;
    public string CpuFanPercentText => _snapshot?.Gaming?.CpuFanPercent is int p ? $"{p}%" : UnknownValue;
    public string GpuFanPercentText => _snapshot?.Gaming?.GpuFanPercent is int p ? $"{p}%" : UnknownValue;

    public string BatteryBoostText => _snapshot?.Gaming?.BatteryBoost switch
    {
        true => "On",
        false => "Off",
        null => UnknownValue
    };

    public string CoolBoostText => _snapshot?.Gaming?.CoolBoost switch
    {
        true => "On",
        false => "Off",
        null => UnknownValue
    };

    public string? GamingMessage
    {
        get => _gamingMessage;
        private set
        {
            if (SetProperty(ref _gamingMessage, value))
            {
                RaisePropertyChanged(nameof(HasGamingMessage));
            }
        }
    }

    public bool HasGamingMessage => _gamingMessage is not null;

    public bool GamingMessageIsError
    {
        get => _gamingMessageIsError;
        private set => SetProperty(ref _gamingMessageIsError, value);
    }

    public void DismissGamingMessage() => GamingMessage = null;

    // A guard refusal is the safety design working, not a failure, so it is a
    // warning carrying the worker's own words (same contract as the GPU
    // card). Both request methods write the explicit-context command: the
    // active group's choice applies now, the inactive group's choice is
    // saved as that context's preference only, and the message says which.
    public async Task RequestPowerModeAsync(string context, string mode)
    {
        if (context is not ("ac" or "dc"))
        {
            throw new ArgumentOutOfRangeException(nameof(context), context, "Context must be ac or dc.");
        }

        if (mode is not ("quiet" or "default" or "extreme"))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Mode must be quiet, default, or extreme.");
        }

        var isActive = context == PowerContext;
        if (context == "ac")
        {
            if (_gamingAcPowerModePending || mode == AcPowerModeDisplayValue)
            {
                return;
            }

            _pendingAcPowerMode = mode;
            _gamingAcPowerModePending = true;
        }
        else
        {
            if (_gamingDcPowerModePending || mode == DcPowerModeDisplayValue)
            {
                return;
            }

            _pendingDcPowerMode = mode;
            _gamingDcPowerModePending = true;
        }

        GamingMessage = null;
        RaiseAllPropertiesChanged();

        try
        {
            await _client.SendCommandAsync($"gaming:mode:{context}:{mode}", _shutdownTokenSource.Token);
            var snapshot = await _client.GetSnapshotAsync(_shutdownTokenSource.Token);
            ApplySnapshot(snapshot, persist: true);

            GamingMessageIsError = false;
            GamingMessage = GamingContextSettledMessage(context, mode, isActive,
                SavedPowerMode(snapshot.Gaming, context) == mode,
                isActive && snapshot.Gaming?.PowerMode == mode);
        }
        catch (OperationCanceledException)
        {
        }
        catch (BattCtlException exception) when (exception.Error == BattCtlError.GamingRefused)
        {
            GamingMessageIsError = false;
            GamingMessage = exception.Message;
        }
        catch (BattCtlException exception)
        {
            GamingMessageIsError = true;
            GamingMessage = FriendlyGamingMessage(exception);
        }
        finally
        {
            // Clear only this request's context: the other group stays
            // clickable (it saves a preference) while this one is pending.
            if (context == "ac")
            {
                _pendingAcPowerMode = null;
                _gamingAcPowerModePending = false;
            }
            else
            {
                _pendingDcPowerMode = null;
                _gamingDcPowerModePending = false;
            }

            RaiseAllPropertiesChanged();
        }
    }

    public async Task RequestFanModeAsync(string context, string mode)
    {
        if (context is not ("ac" or "dc"))
        {
            throw new ArgumentOutOfRangeException(nameof(context), context, "Context must be ac or dc.");
        }

        if (mode is not ("auto" or "max" or "custom"))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Mode must be auto, max, or custom.");
        }

        var isActive = context == PowerContext;

        // Custom has no single-command save of its own here: selecting it
        // only unlocks that context's sliders locally. The percents go out
        // through RequestCustomFanAsync on Apply, so nothing is sent here.
        if (mode == "custom")
        {
            if (context == "ac")
            {
                if (_acFanModeOverride != "custom")
                {
                    _acFanModeOverride = "custom";
                    RaiseAllPropertiesChanged();
                }
            }
            else if (_dcFanModeOverride != "custom")
            {
                _dcFanModeOverride = "custom";
                RaiseAllPropertiesChanged();
            }

            return;
        }

        if (context == "ac")
        {
            if (_gamingAcFanModePending || mode == AcFanModeDisplayValue)
            {
                return;
            }

            _acFanModeOverride = null;
            _pendingAcFanMode = mode;
            _gamingAcFanModePending = true;
        }
        else
        {
            if (_gamingDcFanModePending || mode == DcFanModeDisplayValue)
            {
                return;
            }

            _dcFanModeOverride = null;
            _pendingDcFanMode = mode;
            _gamingDcFanModePending = true;
        }

        GamingMessage = null;
        RaiseAllPropertiesChanged();

        try
        {
            await _client.SendCommandAsync($"gaming:fan:{context}:{mode}", _shutdownTokenSource.Token);
            var snapshot = await _client.GetSnapshotAsync(_shutdownTokenSource.Token);
            ApplySnapshot(snapshot, persist: true);

            GamingMessageIsError = false;
            var saved = SavedFanMode(snapshot.Gaming, context) == mode;
            var confirmed = CurrentFanModeIn(snapshot.Gaming) == mode;
            GamingMessage = GamingContextSettledMessage(context, mode, isActive, saved, isActive && confirmed);
        }
        catch (OperationCanceledException)
        {
        }
        catch (BattCtlException exception) when (exception.Error == BattCtlError.GamingRefused)
        {
            GamingMessageIsError = false;
            GamingMessage = exception.Message;
        }
        catch (BattCtlException exception)
        {
            GamingMessageIsError = true;
            GamingMessage = FriendlyGamingMessage(exception);
        }
        finally
        {
            if (context == "ac")
            {
                _pendingAcFanMode = null;
                _gamingAcFanModePending = false;
            }
            else
            {
                _pendingDcFanMode = null;
                _gamingDcFanModePending = false;
            }

            RaiseAllPropertiesChanged();
        }
    }

    public async Task RequestCustomFanAsync(string context, int cpuPercent, int gpuPercent)
    {
        if (context is not ("ac" or "dc"))
        {
            throw new ArgumentOutOfRangeException(nameof(context), context, "Context must be ac or dc.");
        }

        var isActive = context == PowerContext;
        var cpu = Math.Clamp(cpuPercent, 20, 100);
        var gpu = Math.Clamp(gpuPercent, 20, 100);

        if (context == "ac")
        {
            if (_gamingAcCustomFanPending)
            {
                return;
            }

            _gamingAcCustomFanPending = true;
        }
        else
        {
            if (_gamingDcCustomFanPending)
            {
                return;
            }

            _gamingDcCustomFanPending = true;
        }

        GamingMessage = null;
        RaiseAllPropertiesChanged();

        try
        {
            await _client.SendCommandAsync($"gaming:fan:{context}:custom:{cpu}:{gpu}", _shutdownTokenSource.Token);
            var snapshot = await _client.GetSnapshotAsync(_shutdownTokenSource.Token);
            ApplySnapshot(snapshot, persist: true);

            var gaming = snapshot.Gaming;
            var savedCpu = context == "ac" ? gaming?.DesiredAcFanCpu : gaming?.DesiredDcFanCpu;
            var savedGpu = context == "ac" ? gaming?.DesiredAcFanGpu : gaming?.DesiredDcFanGpu;
            var saved = SavedFanMode(gaming, context) == "custom" && savedCpu == cpu && savedGpu == gpu;
            var confirmed = gaming?.CpuFanPercent == cpu && gaming?.GpuFanPercent == gpu
                && gaming?.CpuFanMode == "custom" && gaming?.GpuFanMode == "custom";
            GamingMessageIsError = false;
            GamingMessage = GamingContextSettledMessage(context, "custom", isActive, saved, isActive && confirmed);
            if (saved)
            {
                // The confirmed snapshot now carries this context's saved
                // custom preference on its own; the local override has done
                // its job and would otherwise mask a later external change.
                if (context == "ac")
                {
                    _acFanModeOverride = null;
                }
                else
                {
                    _dcFanModeOverride = null;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (BattCtlException exception) when (exception.Error == BattCtlError.GamingRefused)
        {
            GamingMessageIsError = false;
            GamingMessage = exception.Message;
        }
        catch (BattCtlException exception)
        {
            GamingMessageIsError = true;
            GamingMessage = FriendlyGamingMessage(exception);
        }
        finally
        {
            if (context == "ac")
            {
                _gamingAcCustomFanPending = false;
            }
            else
            {
                _gamingDcCustomFanPending = false;
            }

            RaiseAllPropertiesChanged();
        }
    }

    // The settled message for a per-context choice. The active group applies
    // now, so a fully confirmed read-back stays quiet and anything less
    // reports ConfirmationPendingMessage. The inactive group only saves, so
    // its message says saved for that context rather than applied now. The
    // warning severity drops the InfoBar to informational intent without an
    // error flag; a refused send never reaches here.
    private static string? GamingContextSettledMessage(
        string context, string mode, bool isActive, bool saved, bool confirmed)
    {
        if (isActive)
        {
            return confirmed ? null : ConfirmationPendingMessage;
        }

        var label = context == "ac" ? "charger" : "battery";
        var fan = mode is "auto" or "max" or "custom";
        return saved
            ? $"Saved for {label}. It applies when this {label} setup is active, so nothing changed right now: {FormatContextMode(mode, fan)}."
            : ConfirmationPendingMessage;
    }

    private static string? SavedPowerMode(GamingInfo? gaming, string context) =>
        context == "ac" ? gaming?.DesiredAcMode : gaming?.DesiredDcMode;

    private static string? SavedFanMode(GamingInfo? gaming, string context) =>
        context == "ac" ? gaming?.DesiredAcFan : gaming?.DesiredDcFan;

    private static string? CurrentFanModeIn(GamingInfo? gaming)
    {
        if (gaming is null)
        {
            return null;
        }

        return gaming.CpuFanMode == gaming.GpuFanMode ? gaming.CpuFanMode : null;
    }

    private static string FormatPowerMode(string? mode) => mode switch
    {
        "quiet" => "Quiet",
        "default" => "Default",
        "extreme" => "Extreme",
        _ => UnknownValue
    };

    private static string FormatFanMode(string? mode) => mode switch
    {
        "auto" => "Auto",
        "max" => "Max",
        "custom" => "Custom",
        _ => UnknownValue
    };

    private static string FormatContextMode(string mode, bool fan) =>
        fan ? FormatFanMode(mode) : FormatPowerMode(mode);

    private static string FormatSavedPowerMode(string? mode) => mode switch
    {
        "quiet" => "Saved: Quiet",
        "default" => "Saved: Default",
        "extreme" => "Saved: Extreme",
        _ => "Not set"
    };

    private static string FormatSavedFanMode(string? mode, int? cpu, int? gpu) => mode switch
    {
        "auto" => "Saved: Auto",
        "max" => "Saved: Max",
        "custom" when cpu is int c && gpu is int g => $"Saved: Custom ({c}% CPU, {g}% GPU)",
        "custom" => "Saved: Custom",
        _ => "Not set"
    };

    private const string ConfirmationPendingMessage =
        "The change was sent, but the worker did not confirm it. The control shows the last confirmed state.";

    private static string FriendlyGamingMessage(BattCtlException exception)
    {
        return exception.Error switch
        {
            BattCtlError.Unsupported => "This firmware does not expose the gaming controls.",
            BattCtlError.NotInstalled => "The BattCtl service is not installed on this machine.",
            BattCtlError.TaskStartFailed => "The BattCtl scheduled task could not be started.",
            BattCtlError.Timeout => "The BattCtl service did not answer in time.",
            BattCtlError.ProviderFailure => "The gaming firmware interface returned an error.",
            BattCtlError.MailboxBusy => "BattCtl is busy with another request; try again in a moment.",
            _ => exception.Message
        };
    }

    // ---- Settings ---------------------------------------------------------

    public bool ReapplyPending
    {
        get => _reapplyPending;
        private set
        {
            if (SetProperty(ref _reapplyPending, value))
            {
                RaisePropertyChanged(nameof(CanReapply));
            }
        }
    }

    public bool CanReapply => !ReapplyPending && _snapshot?.Desired is not null;

    public string? ReapplyMessage
    {
        get => _reapplyMessage;
        private set
        {
            if (SetProperty(ref _reapplyMessage, value))
            {
                RaisePropertyChanged(nameof(HasReapplyMessage));
            }
        }
    }

    public bool HasReapplyMessage => _reapplyMessage is not null;

    public bool ReapplySucceeded
    {
        get => _reapplySucceeded;
        private set => SetProperty(ref _reapplySucceeded, value);
    }

    public IReadOnlyList<string> RestoreLogLines
    {
        get
        {
            var log = _snapshot?.RestoreLog;
            if (log is null || log.Count == 0)
            {
                return Array.Empty<string>();
            }

            // The contract delivers oldest first; the viewer shows newest first.
            return log.AsEnumerable().Reverse().Select(FormatLogEntry).ToList();
        }
    }

    public bool HasRestoreLog => RestoreLogLines.Count > 0;

    public bool ShowLimitRetry =>
        HasSnapshot && _snapshot?.LimitOn is null && _pendingLimitTarget is null;

    public void DismissLimitMessage() => LimitMessage = null;

    public void DismissError() => ErrorText = null;

    public void DismissReapply() => ReapplyMessage = null;

    public string TrayTooltip
    {
        get
        {
            var percent = MergedPercent;
            if (percent is null && _snapshot?.Battery is not { } battery)
            {
                return "Battery Charge Limit";
            }

            // While calibrating, the phase is the interesting fact. Never a
            // completion claim: "calibrating" is all that is known. While a
            // start/stop is in flight or unverified, the limit reading may be
            // stale, so no "limit on/off" claim either.
            if (CalibrationEngaged)
            {
                if (IsCalibrationActive)
                {
                    return $"{percent?.ToString() ?? UnknownValue}% \u00B7 calibrating ({CalibrationPhaseLabel.ToLowerInvariant()})";
                }

                return $"{percent?.ToString() ?? UnknownValue}% \u00B7 calibration {(_calibrationPending ? "pending" : "unverified")}";
            }

            var limit = _snapshot?.LimitOn switch
            {
                true => "limit on",
                false => "limit off",
                null => "limit unknown"
            };

            return $"{percent?.ToString() ?? UnknownValue}% \u00B7 {StateText.ToLowerInvariant()} \u00B7 {limit}";
        }
    }

    // ---- Calibration -------------------------------------------------------

    private CalibrationInfo? Calibration => _snapshot?.Calibration;

    // On == true only. A missing or unreadable calibration object is unknown,
    // never off, so nothing here lets null read as "not running".
    public bool IsCalibrationSupported => Calibration?.Supported == true;

    public bool IsCalibrationActive => Calibration?.On == true;

    public bool ShowCalibrationCard => IsCalibrationSupported;

    public bool IsCalibrationPending => _calibrationPending;

    // calibration:on was sent and accepted, but no snapshot has confirmed the
    // state yet. Never folded into IsCalibrationActive; guards read both.
    public bool IsCalibrationUnverified => _calibrationStartUnverified;

    // Every state where the cycle may still be running. Strict On == true is
    // not enough: a single snapshot whose calibration object failed to read
    // (On == null) must not make the app forget a cycle it knows is running,
    // so an active session with an unknown reading stays engaged too.
    public bool MaybeCalibrationOn =>
        IsCalibrationActive || _calibrationStartUnverified ||
        (_calibrationSession.Active && Calibration?.On is null);

    // Engaged covers every state where the firmware cycle may be running or a
    // command that could turn it on is in flight.
    public bool CalibrationEngaged => MaybeCalibrationOn || IsCalibrationPending;

    public bool CanStartCalibration =>
        IsCalibrationSupported && !CalibrationEngaged &&
        (Live?.Present == true || _snapshot?.Battery?.Present == true) &&
        MergedPowerOnline == true;

    public string CalibrationPercentText => MergedPercent?.ToString() ?? UnknownValue;

    public string CalibrationStateText => MergedState switch
    {
        BatteryState.Charging => "Charging",
        BatteryState.Discharging => "Discharging",
        BatteryState.NotCharging => "Holding / idle",
        _ => "State unknown"
    };

    public int CalibrationPhaseStep => _calibrationSession.CurrentPhase switch
    {
        CalibrationSession.Phase.ChargingToFull => 1,
        CalibrationSession.Phase.Discharging => 2,
        CalibrationSession.Phase.Recharging => 3,
        CalibrationSession.Phase.FullAfterDischarge => 4,
        _ => 0
    };

    public string CalibrationPhaseLabel => _calibrationSession.CurrentPhase switch
    {
        CalibrationSession.Phase.ChargingToFull => "Charging to full",
        CalibrationSession.Phase.Discharging => "Discharging",
        CalibrationSession.Phase.Recharging => "Recharging",
        CalibrationSession.Phase.FullAfterDischarge => "Full after discharge",
        _ => "Watching"
    };

    // Only claimed when this session started the cycle; an external start has
    // an unobserved charge phase, so no full-cycle claim is ever honest there.
    public bool CalibrationFullAfterDischarge => _calibrationSession.CanClaimFullCycle;

    public string? CalibrationNote =>
        IsCalibrationActive && _calibrationSession.Active && !_calibrationSession.StartedLocally
            ? "Started outside this app session. The app will keep the machine awake but cannot verify a full cycle."
            : null;

    public string? CalibrationWarningText
    {
        get => _calibrationWarningText;
        private set
        {
            if (SetProperty(ref _calibrationWarningText, value))
            {
                RaisePropertyChanged(nameof(HasCalibrationWarning));
            }
        }
    }

    public bool HasCalibrationWarning => _calibrationWarningText is not null;

    // True only after a confirmed stop observed a real limit problem: desired
    // and limit both readable and different, or a desired value the firmware
    // could not confirm. Unknown values never warn.
    public bool HasCalibrationRestoreWarning => _calibrationRestoreWarning;

    // Restore classification for a fresh snapshot. Unknown never counts as a
    // mismatch: Desired null is "nothing to restore" and LimitOn null is
    // "could not be verified", not "was not restored".
    private static bool IsRestoreMismatch(Snapshot snapshot) =>
        snapshot.Desired is bool desired && snapshot.LimitOn is bool limit && desired != limit;

    private static bool IsRestoreUnverified(Snapshot snapshot) =>
        snapshot.Desired is bool && snapshot.LimitOn is null;

    // Shared by the explicit stop and the external-off reconcile: one place
    // decides what a stopped cycle says about the saved limit.
    private void ReportRestoreState(Snapshot snapshot, string? successText)
    {
        if (IsRestoreMismatch(snapshot))
        {
            _calibrationRestoreWarning = true;
            CalibrationWarningIsError = true;
            CalibrationWarningText =
                "Calibration is off, but the saved charge limit was not restored. Re-apply it from Settings.";
        }
        else if (IsRestoreUnverified(snapshot))
        {
            _calibrationRestoreWarning = true;
            CalibrationWarningIsError = true;
            CalibrationWarningText =
                "Calibration is off, but the saved charge limit could not be verified. Re-apply it from Settings.";
        }
        else
        {
            // Confirmed off with a verified matching limit (or nothing saved):
            // clear any stale restore warning and show the plain note.
            _calibrationRestoreWarning = false;
            CalibrationWarningIsError = false;
            CalibrationWarningText = successText;
        }

        RaisePropertyChanged(nameof(HasCalibrationRestoreWarning));
    }

    // A confirmed-good limit state invalidates any restore warning still on
    // the card; called on a new calibration start and after a successful
    // limit change or re-apply, so a later quit cannot reuse a stale warning.
    private void ClearRestoreWarning()
    {
        if (!_calibrationRestoreWarning)
        {
            return;
        }

        _calibrationRestoreWarning = false;
        RaisePropertyChanged(nameof(HasCalibrationRestoreWarning));
    }

    public bool CalibrationWarningIsError
    {
        get => _calibrationWarningIsError;
        private set => SetProperty(ref _calibrationWarningIsError, value);
    }

    public string CalibrationStopLabel =>
        _calibrationPending && _calibrationPendingIsStop ? "Stopping\u2026" : "Stop calibration";

    // The card can always be dismissed (it is a view surface); start/stop
    // availability is CanStartCalibration's job. Dismissing a restore warning
    // also drops its flag, or the next snapshot would immediately re-show it.
    public void DismissCalibrationMessage()
    {
        ClearRestoreWarning();
        _acVerifyWarningActive = false;
        CalibrationWarningText = null;
    }

    public string CalibrationSavedLimitNote =>
        $"Saved limit: {SavedLimitText}. The limit stays paused while calibration runs; it is restored when calibration stops.";

    private void RaiseCalibrationProperties()
    {
        RaisePropertyChanged(nameof(IsCalibrationSupported));
        RaisePropertyChanged(nameof(IsCalibrationActive));
        RaisePropertyChanged(nameof(IsCalibrationUnverified));
        RaisePropertyChanged(nameof(ShowCalibrationCard));
        RaisePropertyChanged(nameof(IsCalibrationPending));
        RaisePropertyChanged(nameof(CanStartCalibration));
        RaisePropertyChanged(nameof(CalibrationPercentText));
        RaisePropertyChanged(nameof(CalibrationStateText));
        RaisePropertyChanged(nameof(CalibrationPhaseStep));
        RaisePropertyChanged(nameof(CalibrationPhaseLabel));
        RaisePropertyChanged(nameof(CalibrationNote));
        RaisePropertyChanged(nameof(CalibrationFullAfterDischarge));
        RaisePropertyChanged(nameof(CalibrationSavedLimitNote));
        RaisePropertyChanged(nameof(CalibrationStopLabel));
        RaisePropertyChanged(nameof(TrayTooltip));
        RaisePropertyChanged(nameof(CalibrationEngaged));
        RaisePropertyChanged(nameof(ShowCriticalBatteryWarning));
    }

    // Raised whenever the engaged state may have flipped (active, unverified,
    // or pending changed); the window listens to re-evaluate 1 Hz sampling and
    // the app to update tray flags.
    private void RaiseCalibrationEngagedChanged()
    {
        CalibrationActiveChanged?.Invoke(CalibrationEngaged);
        // Tray tooltip, limit switch availability and the paused-limit text all
        // read the engaged state; a flip rebinds them too.
        RaisePropertyChanged(nameof(TrayTooltip));
        RaisePropertyChanged(nameof(LimitToggleEnabled));
        RaisePropertyChanged(nameof(LimitDisplayValue));
        RaisePropertyChanged(nameof(LimitStateText));
    }

    private async Task OnCalibrationTelemetry(BatteryReading reading)
    {
        try
        {
            if (reading.PowerOnline == false)
            {
                // A WinRT "off" reading alone must never release the wake
                // request: the WinRT layer reports NotPresent (read as "off")
                // while the firmware's discharge phase runs on AC. Count it
                // toward the AC streak; the release belongs to the worker
                // snapshot (VerifyAcLossAsync), an unknown AC state, or the
                // cycle ending, quitting, or disposing.
                _acOffStreak++;
            }
            else if (reading.PowerOnline == true)
            {
                _acOffStreak = 0;
                _acStopFired = false;
                if (CalibrationEngaged && !_calibrationStopInFlight)
                {
                    _powerRequest.Acquire();
                }

                ClearAcVerifyWarning();
            }
            else
            {
                // Unknown AC state: release — the machine may sleep, but we
                // must not claim a keep-awake we cannot justify. Only a
                // running calibration should see the verification warning;
                // while idle, clear any stale one instead of claiming
                // "Calibration is still on."
                _powerRequest.Release();
                if (CalibrationEngaged)
                {
                    ShowAcVerifyWarning();
                }
                else
                {
                    ClearAcVerifyWarning();
                }
            }

            if (CalibrationEngaged && reading.PowerOnline == false &&
                _acOffStreak >= 2 && !_acStopFired && !_acConfirmInFlight &&
                Environment.TickCount64 - _lastAcVerifyAttempt >= AcVerifyCooldownMs)
            {
                // Two WinRT readings said "off", but the WinRT layer can report
                // a false quirk during the firmware's AC discharge, so the
                // worker snapshot is the referee before any calibration:off.
                // _acStopFired is consumed only by a stop that actually sends
                // (inside StopCoreAsync); a failed verification keeps it armed
                // and retries after the cooldown instead of every tick.
                _acConfirmInFlight = true;
                _lastAcVerifyAttempt = Environment.TickCount64;
                try
                {
                    await VerifyAcLossAsync();
                }
                finally
                {
                    _acConfirmInFlight = false;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown; nothing to reconcile.
        }
        catch (Exception exception)
        {
            // A telemetry handler must never take the app down, but it must not
            // hide a real fault either.
            App.LogFatal(nameof(OnCalibrationTelemetry), exception);
        }
    }

    // The worker snapshot decides an AC stop. Kept as its own method so the
    // telemetry handler stays readable; runs only while engaged.
    private async Task VerifyAcLossAsync()
    {
        var snapshot = await ReadSnapshotQuietly();
        var workerPower = snapshot?.Battery?.PowerOnline;

        if (snapshot is null || workerPower is null)
        {
            // No write and no stop: the state is unverified. Say so and let the
            // cooldown gate the next attempt.
            ShowAcVerifyWarning();
            return;
        }

        if (workerPower == true)
        {
            // AC is actually present: the WinRT "off" readings were the quirk.
            // Reset the streak, reacquire the wake request while engaged (the
            // worker's word outranks the stale WinRT reading here), and clear
            // this specific verification warning if it is showing.
            _acOffStreak = 0;
            if (CalibrationEngaged && !_calibrationStopInFlight)
            {
                _powerRequest.Acquire();
            }

            ClearAcVerifyWarning();

            return;
        }

        // Worker confirms explicitly false: a real AC loss, safe to stop.
        // The wake request is released here even if the stop below later
        // returns still-on or unverified: on a confirmed AC loss the
        // keep-awake is no longer justified.
        _acVerifyWarningActive = false;
        _powerRequest.Release();
        await StopCalibrationAsync("The power adapter was disconnected.", fromAc: true);
    }

    private void ShowAcVerifyWarning()
    {
        if (CalibrationWarningText is { } current && current != AcVerifyWarning)
        {
            // A different calibration warning is showing; leave it alone.
            return;
        }

        _acVerifyWarningActive = true;
        CalibrationWarningIsError = false;
        CalibrationWarningText = AcVerifyWarning;
    }

    private void ClearAcVerifyWarning()
    {
        if (!_acVerifyWarningActive)
        {
            return;
        }

        _acVerifyWarningActive = false;
        if (CalibrationWarningText == AcVerifyWarning)
        {
            CalibrationWarningText = null;
        }
    }

    private async void OnResumed(object? sender, EventArgs eventArgs)
    {
        // Resumed can fire twice (OS event + fallback); everything below is
        // idempotent, so a double raise reconciles the same state twice.
        try
        {
            if (_calibrationSession.Active)
            {
                _calibrationSession.ResetEvidence();
            }

            Telemetry.Refresh();

            if (CalibrationEngaged && !_calibrationStopInFlight && MergedPowerOnline == true)
            {
                _powerRequest.Acquire();
            }

            await RefreshAsync();
        }
        catch (OperationCanceledException)
        {
            // Shutdown; nothing to reconcile.
        }
        catch (Exception exception)
        {
            App.LogFatal(nameof(OnResumed), exception);
        }
    }

    // Stored so a quit/stop during an in-flight start awaits it instead of
    // racing a calibration:on that has already been written to the worker.
    private Task? _startTask;

    // The worker's success message said the cycle was already running: an
    // external start, which this session must never claim as locally started.
    private bool _startSaidAlreadyOn;

    public Task RequestCalibrationStartAsync()
    {
        var inFlight = _startTask;
        if (inFlight is not null && !inFlight.IsCompleted)
        {
            return inFlight;
        }

        _startTask = RequestCalibrationStartCoreAsync();
        return _startTask;
    }

    private async Task RequestCalibrationStartCoreAsync()
    {
        if (!CanStartCalibration)
        {
            return;
        }

        _calibrationPending = true;
        _calibrationPendingIsStop = false;
        _startSaidAlreadyOn = false;
        CalibrationWarningText = null;
        _acVerifyWarningActive = false;
        // A new start must not inherit a restore warning from a cycle that has
        // already ended; a stale one would resurface at quit for no reason.
        ClearRestoreWarning();
        RaiseCalibrationProperties();
        // Sampling and tray flags must turn on for a pending start now, not
        // only when the round trip settles.
        RaiseCalibrationEngagedChanged();

        // Acquire before the command: if the machine can be kept awake, the
        // cycle should start; if it cannot, nothing was sent.
        if (!_powerRequest.Acquire())
        {
            _calibrationPending = false;
            CalibrationWarningIsError = true;
            CalibrationWarningText =
                "Windows refused the keep-awake request, so calibration was not started. Try again.";
            RaiseCalibrationProperties();
            RaiseCalibrationEngagedChanged();
            return;
        }

        try
        {
            // Whether the write may have reached the worker. Refusals that
            // happen before the write release; anything after (timeout,
            // provider failure, unexpected error) is decided from a snapshot.
            try
            {
                var startResult = await _client.SendCommandAsync("calibration:on", _shutdownTokenSource.Token);
                _startSaidAlreadyOn = startResult.Message.Contains("already on", StringComparison.OrdinalIgnoreCase);
            }
            catch (OperationCanceledException)
            {
                // Shutdown may release; nothing was confirmed as sent.
                _powerRequest.Release();
                return;
            }
            catch (BattCtlException exception) when (
                exception.Error is BattCtlError.CalibrationRefused
                    or BattCtlError.Unsupported)
            {
                // Refusals that happen before the write: nothing was sent, so
                // an immediate release is safe.
                _powerRequest.Release();
                CalibrationWarningIsError = false;
                CalibrationWarningText = exception.Message;
                return;
            }
            catch (BattCtlException exception) when (
                exception.Error is BattCtlError.MailboxBusy
                    or BattCtlError.NotInstalled
                    or BattCtlError.TaskStartFailed
                    || (exception.Error == BattCtlError.BadRequest &&
                        exception.Message.Contains("malformed", StringComparison.OrdinalIgnoreCase)))
            {
                // Retry-path errors: the worker answered, but the write may
                // still have landed (mailbox contention) or a snapshot can now
                // be read. Read once before releasing so the reconcile — not
                // the error alone — decides whether the cycle is running.
                var retrySnapshot = await ReadSnapshotQuietly();
                var retryOn = retrySnapshot?.Calibration?.On;

                if (retryOn == true)
                {
                    // Calibration is confirmed running. Whether the write
                    // landed or the cycle was started externally, ApplySnapshot
                    // below begins the session honestly (as external, since a
                    // retry error never let the message be parsed); the
                    // request stays held either way.
                    if (retrySnapshot is not null)
                    {
                        ApplySnapshot(retrySnapshot, persist: true);
                    }

                    CalibrationWarningText = null;
                    return;
                }

                if (retryOn is null)
                {
                    // Unknown (unreadable snapshot or degraded calibration
                    // object): mark unverified BEFORE applying so the reconcile
                    // cannot end the session, then keep request/session/timer.
                    _unverifiedFromStop = false;
                    _calibrationStartUnverified = true;
                    if (retrySnapshot is not null)
                    {
                        ApplySnapshot(retrySnapshot, persist: true);
                    }

                    _calibrationSession.Begin(startedLocally: true);
                    StartCalibrationTimer();
                    CalibrationWarningIsError = false;
                    CalibrationWarningText =
                        "Calibration start was sent, but its state could not be verified yet.";
                    return;
                }

                // Explicit On == false: nothing is running, safe to release.
                if (retrySnapshot is not null)
                {
                    ApplySnapshot(retrySnapshot, persist: true);
                }

                _powerRequest.Release();
                _calibrationStartUnverified = false;
                CalibrationWarningIsError = true;
                CalibrationWarningText = $"Calibration could not be started: {exception.Message}";
                return;
            }
            catch (BattCtlException exception) when (
                exception.Error is BattCtlError.GpuRefused
                    || exception.Error == BattCtlError.BadRequest)
            {
                // Definitive refusals the worker answered before any write
                // could land (the malformed-BadRequest retry case is caught
                // above): nothing was sent, so an immediate release is safe.
                // Timeout and ProviderFailure fall through to the bare catch
                // below, where the snapshot decides.
                _powerRequest.Release();
                CalibrationWarningIsError = true;
                CalibrationWarningText = $"Calibration could not be started: {exception.Message}";

                return;
            }
            catch
            {
                // Timeout, provider failure, or an unexpected send error: the
                // command may still have been written to the worker, so the
                // request stays held and the snapshot decides.
            }

            var snapshot = await ReadSnapshotQuietly();
            var confirmedOn = snapshot?.Calibration?.On;

            if (snapshot is not null && confirmedOn == true)
            {
                // Confirmed on: apply first (caches it, runs the external
                // reconcile), then own the session as locally started. Active
                // is true immediately. A success message of "already on" means
                // the cycle was started externally: begin as external so no
                // full-cycle claim is ever made on someone else's cycle.
                ApplySnapshot(snapshot, persist: true);
                _calibrationStartUnverified = false;
                _calibrationSession.Begin(startedLocally: !_startSaidAlreadyOn);
                StartCalibrationTimer();
                CalibrationWarningText = null;
                return;
            }

            if (confirmedOn is null)
            {
                // Unknown (unreadable snapshot or degraded calibration object):
                // mark unverified BEFORE applying so the reconcile cannot end
                // the session, then keep request/session/timer.
                _unverifiedFromStop = false;
                _calibrationStartUnverified = true;
                if (snapshot is not null)
                {
                    ApplySnapshot(snapshot, persist: true);
                }

                _calibrationSession.Begin(startedLocally: !_startSaidAlreadyOn);
                StartCalibrationTimer();
                CalibrationWarningIsError = false;
                CalibrationWarningText =
                    "Calibration start was sent, but its state could not be verified yet.";
                return;
            }

            // confirmedOn == false (which requires a non-null snapshot): the
            // worker accepted the start but the firmware reports calibration
            // as off. Release and say so.
            if (snapshot is not null)
            {
                ApplySnapshot(snapshot, persist: true);
            }

            _powerRequest.Release();
            _calibrationStartUnverified = false;
            // Error-styled on purpose (Task 5 owns the styling): a start that
            // did not take effect is a fault, not a status note.
            CalibrationWarningIsError = true;
            CalibrationWarningText =
                "The worker accepted the start, but the firmware reports calibration as off.";
        }
        catch (OperationCanceledException)
        {
            // Shutdown during the confirming read; Dispose releases the request.
        }
        catch (Exception exception)
        {
            // Unexpected failure of the post-send decision: the write may be
            // in flight, so the request stays held and the unverified state
            // keeps the session and timer until a snapshot resolves it.
            _unverifiedFromStop = false;
            _calibrationStartUnverified = true;
            _calibrationSession.Begin(startedLocally: true);
            StartCalibrationTimer();
            CalibrationWarningIsError = true;
            CalibrationWarningText = $"Calibration start could not be verified: {exception.Message}";
        }
        finally
        {
            _calibrationPending = false;
            _startTask = null;
            RaiseCalibrationProperties();
            RaiseCalibrationEngagedChanged();
        }
    }

    // A second caller (tray, quit dialog, AC loss) joins the same round trip
    // instead of queueing a duplicate calibration:off or claiming "still on".
    // The loop re-checks after awaiting a pending start: several callers may
    // be parked on one calibration:on, and only the first to observe it
    // settled creates the stop; the rest join it.
    public async Task<bool> StopCalibrationAsync(string? reason = null, bool fromAc = false)
    {
        while (true)
        {
            var inFlight = _stopTask;
            if (inFlight is not null && !inFlight.IsCompleted)
            {
                return await inFlight;
            }

            var pendingStart = _startTask;
            if (pendingStart is not null && !pendingStart.IsCompleted)
            {
                try
                {
                    await pendingStart;
                }
                catch
                {
                    // The start reports its own outcome; the stop proceeds.
                }

                // Loop: the start settled, re-check for a stop that a parallel
                // caller created in the meantime.
                continue;
            }

            // The start settled (or none was in flight): it may have confirmed
            // on, turned unverified, or failed outright. MaybeCalibrationOn
            // keeps an unknown snapshot from reporting an active cycle as
            // "already stopped"; the stop still sends calibration:off so the
            // state gets resolved.
            if (!MaybeCalibrationOn)
            {
                return true;
            }

            var stop = StopCoreAsync(reason, fromAc);
            _stopTask = stop;
            return await stop;
        }
    }

    private async Task<bool> StopCoreAsync(string? reason, bool fromAc)
    {
        _calibrationStopInFlight = true;
        _calibrationPending = true;
        _calibrationPendingIsStop = true;
        RaiseCalibrationProperties();

        try
        {
            if (reason is not null)
            {
                CalibrationWarningIsError = false;
                CalibrationWarningText = reason;
            }

            // The AC auto-stop consumes its one attempt only when an AC-driven
            // stop actually sends; a manual, tray, or quit stop never consumes
            // it, so a manual stop that leaves calibration on does not block
            // the next unplug's auto-stop.
            if (fromAc)
            {
                _acStopFired = true;
            }

            try
            {
                await _client.SendCommandAsync("calibration:off", _shutdownTokenSource.Token);
            }
            catch (Exception)
            {
                // Fall through: the fresh snapshot below decides, never the
                // command result alone. A cancelled send still gets one read
                // attempt so a partially processed stop can be confirmed.
            }

            var snapshot = await ReadSnapshotQuietly();
            var confirmedOn = snapshot?.Calibration?.On;

            // Only a fresh snapshot with On == false releases the request, ends
            // the session, and stops the timer. A null read or a null/degraded
            // calibration object is unknown: the cycle may still be running,
            // and this method must not claim either way.
            if (snapshot is null || confirmedOn is null)
            {
                if (snapshot is not null)
                {
                    ApplySnapshot(snapshot, persist: true);
                }

                _unverifiedFromStop = true;
                _calibrationStartUnverified = true;
                CalibrationWarningIsError = true;
                CalibrationWarningText =
                    "The stop was sent, but the calibration state could not be read. Calibration may still be on; try stopping again.";
                return false;
            }

            ApplySnapshot(snapshot, persist: true);

            if (confirmedOn == true)
            {
                // Still on. Keep the request while AC holds; the user decides.
                if (MergedPowerOnline == true)
                {
                    _powerRequest.Acquire();
                }

                CalibrationWarningIsError = true;
                CalibrationWarningText =
                    "Calibration is still on. Stop it again or run battctl calibration:off.";
                return false;
            }

            // Fresh snapshot confirms off: release, end, stop polling.
            _powerRequest.Release();
            _calibrationSession.End();
            _calibrationStartUnverified = false;
            StopCalibrationTimer();
            _acOffStreak = 0;

            ReportRestoreState(snapshot, reason);

            return true;
        }
        finally
        {
            _calibrationStopInFlight = false;
            _calibrationPending = false;
            _stopTask = null;
            RaiseCalibrationProperties();
            RaiseCalibrationEngagedChanged();
        }
    }

    // One quiet read for decision points: never throws, never writes a banner.
    private async Task<Snapshot?> ReadSnapshotQuietly()
    {
        try
        {
            return await _client.GetSnapshotAsync(_shutdownTokenSource.Token);
        }
        catch
        {
            return null;
        }
    }

    private void StartCalibrationTimer()
    {
        if (_calibrationTimer is not null)
        {
            if (!_calibrationTimer.IsRunning)
            {
                _calibrationTimer.Start();
            }

            return;
        }

        _calibrationTimer = _dispatcher.CreateTimer();
        _calibrationTimer.Interval = TimeSpan.FromSeconds(60);
        _calibrationTimer.IsRepeating = true;
        _calibrationTimer.Tick += async (_, _) => await RefreshAsync();
        _calibrationTimer.Start();
    }

    private void StopCalibrationTimer()
    {
        if (_calibrationTimer is { IsRunning: true })
        {
            _calibrationTimer.Stop();
        }
    }

    // ---- Lifecycle --------------------------------------------------------

    // Paints the cached snapshot synchronously, then refreshes in the background.
    public async Task InitializeAsync()
    {
        var cached = _cache.Load();
        if (cached is not null)
        {
            ApplySnapshot(cached.Snapshot, persist: false, asOf: cached.SavedAt);
        }

        await RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        if (_refreshInFlight)
        {
            // One queued follow-up so a refresh that arrived mid-refresh
            // (a resume refresh behind a pre-sleep request) is not dropped.
            // The queued run consumes the flag and never reschedules itself.
            if (!_shutdownTokenSource.IsCancellationRequested)
            {
                _refreshQueued = true;
            }

            return;
        }

        if (_shutdownTokenSource.IsCancellationRequested)
        {
            return;
        }

        _refreshInFlight = true;
        try
        {
            var snapshot = await _client.GetSnapshotAsync(_shutdownTokenSource.Token);
            ApplySnapshot(snapshot, persist: true);
            ErrorText = null;
        }
        catch (OperationCanceledException)
        {
        }
        catch (BattCtlException exception) when (exception.Error == BattCtlError.MailboxBusy)
        {
            // Transient contention with a CLI call. Keep whatever is on screen and
            // stay quiet; the next poll retries. Turning this into a banner would
            // make a normal overlap look like a failure.
        }
        catch (BattCtlException exception)
        {
            ErrorText = FriendlyMessage(exception);
        }
        catch (Exception exception)
        {
            ErrorText = $"Unexpected error: {exception.Message}";
        }
        finally
        {
            _refreshInFlight = false;
            RaiseAllPropertiesChanged();

            var runQueued = _refreshQueued && !_shutdownTokenSource.IsCancellationRequested;
            _refreshQueued = false;
            if (runQueued)
            {
                _ = RefreshAsync();
            }
        }
    }

    // Optimistic toggle: the switch has already moved when this is called.
    public async Task RequestLimitChangeAsync(bool target)
    {
        // Echo filter first: initial binding and programmatic sync land here
        // and must never see the calibration refusal message.
        if (_pendingLimitTarget is not null || target == _snapshot?.LimitOn)
        {
            return;
        }

        // Calibration owns the limit; the worker's exit 6 is the backstop.
        if (CalibrationEngaged)
        {
            LimitMessageIsError = false;
            LimitMessage = "Battery calibration is running. Stop it before changing the charge limit.";
            // Snap the switch back to the confirmed state: the binding has
            // already moved to the user's choice.
            RaisePropertyChanged(nameof(LimitDisplayValue));
            return;
        }

        _pendingLimitTarget = target;
        LimitMessage = null;
        RaiseAllPropertiesChanged();

        try
        {
            await _client.SendCommandAsync(target ? "on" : "off", _shutdownTokenSource.Token);
            var snapshot = await _client.GetSnapshotAsync(_shutdownTokenSource.Token);
            ApplySnapshot(snapshot, persist: true);

            if (snapshot.LimitOn == target)
            {
                LimitMessage = null;
                ClearRestoreWarning();
            }
            else
            {
                LimitMessageIsError = false;
                LimitMessage = "The change was sent, but the worker did not confirm it. The switch shows the last confirmed state.";
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (BattCtlException exception)
        {
            LimitMessageIsError = true;
            LimitMessage = FriendlyMessage(exception);
        }
        finally
        {
            // Clearing the pending target rebinds the switch to the confirmed
            // state, which animates it back on disagreement.
            _pendingLimitTarget = null;
            RaiseAllPropertiesChanged();
        }
    }

    public async Task ToggleLimitFromTrayAsync()
    {
        if (CalibrationEngaged)
        {
            LimitMessageIsError = false;
            LimitMessage = "Battery calibration is running. Stop it before changing the charge limit.";
            return;
        }

        if (_pendingLimitTarget is not null || _snapshot?.Supported != true || _snapshot.LimitOn is null)
        {
            return;
        }

        await RequestLimitChangeAsync(!_snapshot.LimitOn.Value);
    }

    // Re-asserts the saved (desired) state. The IPC client only exposes
    // on/off/toggle/status, so re-apply sends the desired state explicitly.
    public async Task ReapplySavedLimitAsync()
    {
        if (CalibrationEngaged)
        {
            ReapplySucceeded = false;
            ReapplyMessage = "Battery calibration is running. Stop it before re-applying the limit.";
            return;
        }

        if (_snapshot?.Desired is not bool desired || ReapplyPending)
        {
            return;
        }

        ReapplyPending = true;
        ReapplyMessage = null;
        try
        {
            await _client.SendCommandAsync(desired ? "on" : "off", _shutdownTokenSource.Token);
            var snapshot = await _client.GetSnapshotAsync(_shutdownTokenSource.Token);
            ApplySnapshot(snapshot, persist: true);

            ReapplySucceeded = snapshot.LimitOn == desired;
            if (ReapplySucceeded)
            {
                ClearRestoreWarning();
            }

            ReapplyMessage = ReapplySucceeded
                ? $"Saved limit re-applied: {(desired ? "on" : "off")}."
                : "The command was sent, but the worker did not confirm the saved state.";
        }
        catch (OperationCanceledException)
        {
        }
        catch (BattCtlException exception)
        {
            ReapplySucceeded = false;
            ReapplyMessage = FriendlyMessage(exception);
        }
        finally
        {
            ReapplyPending = false;
            RaiseAllPropertiesChanged();
        }
    }

    public string GetStatusJson()
    {
        return _snapshot is null
            ? "{ }"
            : JsonSerializer.Serialize(_snapshot, new JsonSerializerOptions { WriteIndented = true });
    }

    public void Shutdown()
    {
        _shutdownTokenSource.Cancel();
    }

    private void ApplySnapshot(Snapshot snapshot, bool persist, DateTime? asOf = null)
    {
        var wasEngaged = CalibrationEngaged;
        var wasActive = IsCalibrationActive;
        var wasUnverified = _calibrationStartUnverified;
        Snapshot = snapshot;
        if (persist)
        {
            _cache.Save(snapshot);
        }

        // A launch or a cached snapshot that already shows calibration on:
        // begin an external session (no full-cycle claim), show the card, and
        // hold the wake request while AC is confirmed. Never auto-start.
        if (IsCalibrationActive && !_calibrationSession.Active)
        {
            _calibrationStartUnverified = false;
            _calibrationSession.Begin(startedLocally: false);
            StartCalibrationTimer();
            if (MergedPowerOnline == true)
            {
                _powerRequest.Acquire();
            }
        }
        else if (IsCalibrationActive && _calibrationStartUnverified)
        {
            // A later snapshot confirms the unverified start. An unresolved
            // stop confirmed back ON keeps its "still on" warning instead of
            // silently clearing it.
            _calibrationStartUnverified = false;
            if (!_unverifiedFromStop)
            {
                CalibrationWarningText = null;
            }
        }
        else if (!IsCalibrationActive && _calibrationStartUnverified &&
                 snapshot.Calibration is not null && snapshot.Calibration.On == false)
        {
            // Only an explicit false resolves the unverified state as off. A
            // null/degraded calibration object stays unverified. The message
            // depends on whether a start or a stop was unresolved; a resolved
            // stop also re-checks the saved-limit restore.
            _calibrationStartUnverified = false;
            _powerRequest.Release();
            _calibrationSession.End();
            StopCalibrationTimer();
            _acOffStreak = 0;

            if (_unverifiedFromStop)
            {
                ReportRestoreState(snapshot, null);
            }
            else
            {
                CalibrationWarningIsError = true;
                CalibrationWarningText =
                    "The worker accepted the start, but the firmware reports calibration as off.";
            }
        }
        else if (!IsCalibrationActive && !_calibrationStartUnverified && _calibrationSession.Active &&
                 snapshot.Calibration is not null && snapshot.Calibration.On == false)
        {
            // The worker itself reports the cycle ended (CLI, firmware
            // timeout); reconcile the session without a Stop round trip. An
            // unverified start is handled by the branch above instead. The
            // saved limit is checked exactly like a Stop: a cycle that ended
            // outside the app must not silently return to idle with the limit
            // missing or left at 100%.
            _powerRequest.Release();
            // Read the discharge evidence before End(): a Windows hibernate at
            // the critical battery level ends the cycle before the recharge,
            // and the note below needs to know what was observed.
            var sawDischarge = _calibrationSession.SawDischarge;
            var canClaimFullCycle = _calibrationSession.CanClaimFullCycle;
            _calibrationSession.End();
            StopCalibrationTimer();
            _acOffStreak = 0;

            ReportRestoreState(snapshot, null);

            // Interrupted before the recharge, with the saved limit verified
            // restored: a neutral note, never an error and never a full-cycle
            // claim. A real restore warning above is left untouched.
            if (!_calibrationRestoreWarning && sawDischarge && !canClaimFullCycle)
            {
                CalibrationWarningIsError = false;
                CalibrationWarningText =
                    "Calibration ended before the recharge; the saved limit was restored.";
            }

            // The worker still owns the restore write, but nudging its
            // idempotent calibration:off lets a limit left unrestored by an
            // external end converge without waiting for the user. Only a
            // snapshot that actually shows a wrong or unverified limit
            // triggers the nudge; a matching limit needs neither the write
            // nor the failure path it can open.
            if (IsRestoreMismatch(snapshot) || IsRestoreUnverified(snapshot))
            {
                _ = TriggerExternalRestoreAsync();
            }
        }

        // A restore warning must not outlive the state that set it: the 60s
        // calibration timer stops with the session, so ordinary polls are the
        // only later snapshots. While the cycle is confirmed off and not
        // engaged, re-classify the saved limit: a now-restored limit clears
        // the warning, a still-mismatched one keeps it. Gated on an existing
        // restore warning so unrelated warnings are never cleared here.
        if (_calibrationRestoreWarning && !CalibrationEngaged &&
            snapshot.Calibration?.On == false)
        {
            ReportRestoreState(snapshot, null);
        }

        if (IsCalibrationActive != wasActive || _calibrationStartUnverified != wasUnverified)
        {
            // Argument is the engaged state at both sites; MainWindow's
            // listener and the tray flags read it as "calibration relevance
            // changed", not as the raw active value.
            CalibrationActiveChanged?.Invoke(CalibrationEngaged);
        }

        if (CalibrationEngaged != wasEngaged)
        {
            RaiseCalibrationEngagedChanged();
        }

        SeedCustomFanSlidersFrom(snapshot);
        ValuesUpdated?.Invoke();
        RaiseAllPropertiesChanged();
    }

    // Slider positions follow the confirmed state until the user drags:
    // each context's pair starts from that context's saved custom percents,
    // then from the firmware percents, then 50. A slider the user has
    // touched keeps their value across polls; once an Apply confirms, this
    // reseeds it (and clears the dirty flag) from the fresh snapshot.
    private void SeedCustomFanSlidersFrom(Snapshot snapshot)
    {
        var gaming = snapshot.Gaming;
        if (!_acCpuSliderDirty)
        {
            _acCpuFanPercentInput = gaming?.DesiredAcFanCpu ?? gaming?.CpuFanPercent ?? 50;
        }

        if (!_acGpuSliderDirty)
        {
            _acGpuFanPercentInput = gaming?.DesiredAcFanGpu ?? gaming?.GpuFanPercent ?? 50;
        }

        if (!_dcCpuSliderDirty)
        {
            _dcCpuFanPercentInput = gaming?.DesiredDcFanCpu ?? gaming?.CpuFanPercent ?? 50;
        }

        if (!_dcGpuSliderDirty)
        {
            _dcGpuFanPercentInput = gaming?.DesiredDcFanGpu ?? gaming?.GpuFanPercent ?? 50;
        }

        _acCpuSliderDirty = false;
        _acGpuSliderDirty = false;
        _dcCpuSliderDirty = false;
        _dcGpuSliderDirty = false;
    }

    // Converge the saved limit after a cycle ended outside the app: send the
    // worker's idempotent calibration:off, then read and apply a fresh
    // snapshot. Fire-and-forget and guarded, never waiting on BattCtlResume.
    private async Task TriggerExternalRestoreAsync()
    {
        if (_externalRestoreInFlight || _shutdownTokenSource.IsCancellationRequested)
        {
            return;
        }

        _externalRestoreInFlight = true;
        try
        {
            await _client.SendCommandAsync("calibration:off", _shutdownTokenSource.Token);
            var snapshot = await _client.GetSnapshotAsync(_shutdownTokenSource.Token);
            ApplySnapshot(snapshot, persist: true);
        }
        catch (OperationCanceledException)
        {
            // Shutdown or a superseding stop: nothing to report.
        }
        catch (Exception exception)
        {
            // The send or the follow-up read failed, but the write may still
            // have landed. Log the cause, then re-read and apply a fresh
            // snapshot so the ordinary classification decides: only a still
            // wrong or unverified limit marks the restore failed.
            App.LogFatal(nameof(TriggerExternalRestoreAsync), exception);
            await RecheckExternalRestoreAsync();
        }
        finally
        {
            _externalRestoreInFlight = false;
        }
    }

    // A failed calibration:off is not yet a failed restore: the worker may
    // have applied the limit anyway. Read a fresh snapshot and apply it so
    // the ordinary classification runs; only a missing read or a snapshot
    // that still shows a wrong or unverified limit marks the restore failed.
    private async Task RecheckExternalRestoreAsync()
    {
        var fresh = await ReadSnapshotQuietly();
        if (fresh is not null)
        {
            ApplySnapshot(fresh, persist: true);
            if (!IsRestoreMismatch(fresh) && !IsRestoreUnverified(fresh))
            {
                return;
            }
        }

        MarkExternalRestoreFailed();
    }

    // The automatic restore could not be completed; keep a clear warning on
    // the card. A later snapshot confirming a matching limit clears it again.
    private void MarkExternalRestoreFailed()
    {
        _calibrationRestoreWarning = true;
        CalibrationWarningIsError = true;
        CalibrationWarningText =
            "Calibration is off, but the saved charge limit could not be restored. Re-apply it from Settings.";
        RaisePropertyChanged(nameof(HasCalibrationRestoreWarning));
    }

    // Raised when the calibration active state flips; the window listens to
    // re-evaluate sampling, the app to update the tray menu.
    public event Action<bool>? CalibrationActiveChanged;

    // Pages use this to cross-fade value text that actually changed.
    public event Action? ValuesUpdated;

    private static string FormatLogEntry(RestoreLogEntry entry)
    {
        var time = DateTime.TryParse(entry.At, out var at) ? at.ToString("HH:mm:ss") : entry.At ?? string.Empty;
        return $"{time}  {entry.Message}";
    }

    private static string FriendlyMessage(BattCtlException exception)
    {
        return exception.Error switch
        {
            BattCtlError.NotInstalled => "The BattCtl service is not installed on this machine.",
            BattCtlError.TaskStartFailed => "The BattCtl scheduled task could not be started.",
            BattCtlError.Timeout => "The BattCtl service did not answer in time.",
            BattCtlError.Unsupported => "This firmware does not expose a charge limit.",
            BattCtlError.ProviderFailure => "The battery provider returned an error.",
            // Transient: another battctl process holds the mailbox. Say nothing
            // alarming \u2014 the next refresh will pick it up.
            BattCtlError.MailboxBusy => "BattCtl is busy with another request; this reading may be a moment old.",
            // The deployed worker predates the snapshot command; say so plainly.
            BattCtlError.BadRequest when exception.Message.Contains("malformed", StringComparison.OrdinalIgnoreCase) =>
                "The installed BattCtl worker is outdated and does not know the snapshot command. Re-run the installer to update it.",
            // A refused calibration start (no battery, no charger, a cycle
            // already running) speaks in the worker's own words.
            BattCtlError.CalibrationRefused => exception.Message,
            _ => exception.Message
        };
    }

    private static string FriendlyGpuMessage(BattCtlException exception)
    {
        return exception.Error switch
        {
            // The battery-specific "Unsupported" text does not fit here.
            BattCtlError.Unsupported => "No controllable dedicated GPU was found on this machine.",
            BattCtlError.NotInstalled => "The BattCtl service is not installed on this machine.",
            BattCtlError.TaskStartFailed => "The BattCtl scheduled task could not be started.",
            BattCtlError.Timeout => "The BattCtl service did not answer in time.",
            BattCtlError.ProviderFailure => "The GPU provider returned an error.",
            BattCtlError.MailboxBusy => "BattCtl is busy with another request; try again in a moment.",
            _ => exception.Message
        };
    }
}

public sealed class DiskRow
{
    public DiskRow(DiskInfo disk)
    {
        Model = MainViewModel.DiskModelText(disk);
        Status = MainViewModel.DiskStatusText(disk);
        Severity = MainViewModel.DiskSeverity(disk);
        Temperature = MainViewModel.DiskTemperatureText(disk);
        Hours = MainViewModel.DiskHoursText(disk);
        Size = MainViewModel.DiskSizeText(disk);
        Health = disk.EffectiveHealthPercent;
        Usage = disk.EffectiveUsagePercent;
        HealthLabel = disk.HealthPercent.HasValue ? "Health" : "Est. health";
    }

    public string Model { get; }
    public string Status { get; }
    public InfoBarSeverity Severity { get; }
    public string Temperature { get; }
    public string Hours { get; }
    public string Size { get; }
    private int? Health { get; }
    private int? Usage { get; }
    public string HealthLabel { get; }
    public bool HasHealth => Health.HasValue;
    public bool HasUsage => Usage.HasValue;
    public double HealthValue => Health ?? 0;
    public double UsageValue => Usage ?? 0;
    public string HealthPercentText => HasHealth ? $"{Health}%" : "—";
    public string UsagePercentText => HasUsage ? $"{Usage}%" : "—";
}
