using System;
using System.Threading.Tasks;
using System.Windows;
using SanmiToys.Core.Interfaces;
using SanmiToys.Core.Services;
using SanmiToys.Modules.OmniGlance.Models;
using SanmiToys.Modules.OmniGlance.Services;
using SanmiToys.Modules.OmniGlance.Views;

namespace SanmiToys.Modules.OmniGlance;

public class OmniGlanceModule : IToyModule
{
    private readonly SettingsService _settingsService;
    private readonly Action<string>? _navigateAction;
    private OmniGlanceSettings _settings;
    private PerformanceMonitorService? _perfService;
    private BatteryMonitorService? _batteryService;
    private CalendarSyncService? _calendarService;
    private OmniMetricHistoryService? _historyService;
    private OmniTrayIconManager? _trayManager;
    private OmniIslandWindow? _islandWindow;
    private TrayAlertToastWindow? _trayAlertToast;
    private bool _isPerfRunning;
    private bool _isBatteryRunning;
    private bool _isCalendarRunning;
    private bool _isOverlayActive;
    private bool _isTrayFeatureActive;
    private bool _notificationsActive;
    private bool _isSystemPaused;
    private bool _systemEventsSubscribed;
    private DateTime _lastTrayCpuAlertTime = DateTime.MinValue;
    private DateTime _lastTrayGpuAlertTime = DateTime.MinValue;
    private DateTime _lastTrayRamAlertTime = DateTime.MinValue;
    private static readonly TimeSpan TrayAlertCooldown = TimeSpan.FromMinutes(5);

    internal bool IsPerfServiceRunning => _isPerfRunning;
    internal bool IsBatteryServiceRunning => _isBatteryRunning;
    internal bool IsCalendarServiceRunning => _isCalendarRunning;
    internal bool IsOverlayActive => _isOverlayActive;
    internal bool IsTrayFeatureActive => _isTrayFeatureActive;
    internal bool IsTrayRunning => _trayManager?.IsRunning ?? false;
    internal bool SkipTrayUiForTest { get; set; }

    /// <summary>
    /// テスト用フック: タスクトレイ単独モードでの警告配信を差し替えて検証可能にします。
    /// </summary>
    internal Action<IslandAlertInfo>? TrayAlertDispatchedForTest { get; set; }

    public event Action? TraySettingsChanged;

    public string Id => "OmniGlance";
    public string Name => "OmniGlance";
    public string Description => LocalizationService.Instance["OmniGlance_Desc"];
    public string IconGlyph => "\uE7C4"; // Glance / Status icon

    public OmniGlanceSettings Settings => _settings;
    public CalendarSyncService? CalendarService => _calendarService;
    public BatteryMonitorService? BatteryService => _batteryService;
    public OmniMetricHistoryService? HistoryService => _historyService;

    public bool IsEnabled
    {
        get => _settings.IsEnabled;
        set
        {
            if (_settings.IsEnabled != value)
            {
                _settings.IsEnabled = value;
                _settingsService.SetModuleSettings(Id, _settings);
                if (value) Start(); else Stop();
            }
        }
    }

    public OmniGlanceModule(SettingsService settingsService, Action<string>? navigateAction = null)
    {
        _settingsService = settingsService;
        _navigateAction = navigateAction;
        _settings = _settingsService.GetModuleSettings<OmniGlanceSettings>(Id);
        _settings.IsEnabled = _settingsService.IsModuleEnabled(Id, _settings.IsEnabled);
    }

    public Task InitializeAsync()
    {
        _perfService = new PerformanceMonitorService(() => _settings);
        _batteryService = new BatteryMonitorService(() => _settings);
        _historyService = new OmniMetricHistoryService();
        _perfService.Sampled += perf =>
        {
            _historyService.RecordPerformanceSnapshot(perf);
            EvaluateStandalonePerformanceAlerts(perf);
        };
        _batteryService.DevicesUpdated += devices => _historyService.RecordBatterySnapshot(devices);
        _batteryService.LowBatteryAlertTriggered += OnStandaloneLowBatteryAlert;
        _batteryService.ChargingStateChanged += OnStandaloneChargingStateChanged;
        _calendarService = new CalendarSyncService(() => _settings, s =>
        {
            _settings = s;
            SaveSettings();
        });
        _trayManager = new OmniTrayIconManager(
            () => _settings,
            s =>
            {
                _settings = s;
                SaveSettings();
                SyncTrayAndServicesState();
            },
            _perfService,
            _batteryService,
            _navigateAction,
            () => TraySettingsChanged?.Invoke(),
            _historyService,
            s =>
            {
                _settings = s;
                SaveSettings();
            });

        if (_settings.IsEnabled)
        {
            Start();
        }
        else
        {
            SyncTrayAndServicesState(forceStopAll: true);
        }

        if (!SkipTrayUiForTest)
        {
            SubscribeSystemEvents();
            RunOnUi(() =>
            {
                if (Application.Current != null)
                {
                    Application.Current.Exit += OnApplicationExit;
                }
            });
        }

        return Task.CompletedTask;
    }

    private void SubscribeSystemEvents()
    {
        if (_systemEventsSubscribed) return;
        try
        {
            Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _systemEventsSubscribed = true;
        }
        catch { }
    }

    private void UnsubscribeSystemEvents()
    {
        if (!_systemEventsSubscribed) return;
        try
        {
            Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        }
        catch { }
        _systemEventsSubscribed = false;
    }

    private void OnSessionSwitch(object? sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock)
        {
            SetSystemPaused(true);
        }
        else if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock)
        {
            SetSystemPaused(false);
        }
    }

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Suspend)
        {
            SetSystemPaused(true);
        }
        else if (e.Mode == Microsoft.Win32.PowerModes.Resume)
        {
            SetSystemPaused(false);
        }
    }

    /// <summary>
    /// 画面ロック・スリープ移行中はセンサーポーリングとトレイ描画を一時停止し、復帰時に即時再開します。
    /// </summary>
    internal void SetSystemPaused(bool paused)
    {
        if (_isSystemPaused == paused) return;
        _isSystemPaused = paused;

        if (paused)
        {
            _notificationsActive = false;
            RunOnUi(CloseStandaloneToast);
            if (_isPerfRunning)
            {
                _perfService?.Stop();
                _isPerfRunning = false;
            }
            if (_isBatteryRunning)
            {
                _batteryService?.Stop();
                _isBatteryRunning = false;
            }
            _trayManager?.SetPaused(true);
        }
        else
        {
            _trayManager?.SetPaused(false);
            SyncTrayAndServicesState();
        }
    }

    private void OnApplicationExit(object? sender, ExitEventArgs e)
    {
        UnsubscribeSystemEvents();
        _perfService?.Dispose();
        _batteryService?.Dispose();
        _trayManager?.Dispose();
        try { _islandWindow?.Close(); } catch { }
        _islandWindow = null;
        try { _trayAlertToast?.Close(); } catch { }
    }

    public void Start()
    {
        SyncTrayAndServicesState();
    }

    public void Stop()
    {
        SyncTrayAndServicesState(forceStopAll: true);
    }

    public void SaveSettings()
    {
        _settingsService.SetModuleSettings(Id, _settings);
    }

    public void UpdateOverlay(bool forceRebuildTrayOrder = false)
    {
        SyncTrayAndServicesState(forceRebuildTrayOrder);
    }

    /// <summary>
    /// モジュール有効状態 (IsEnabled) と、独立した「オーバーレイ・ボックス表示 (EnableOverlay)」
    /// および「タスクトレイ表示 (EnableTrayIcons)」の各トグル状態に応じて、
    /// オーバーレイウィンドウ・タスクトレイアイコン・各種監視サービスの稼働状態を同期する。
    /// </summary>
    public void SyncTrayAndServicesState(bool forceRebuildTrayOrder = false, bool forceStopAll = false)
    {
        bool moduleActive = !forceStopAll && _settings.IsEnabled;
        bool overlayActive = moduleActive && _settings.EnableOverlay;
        bool trayActive = moduleActive && _settings.EnableTrayIcons;

        _isOverlayActive = overlayActive;
        _isTrayFeatureActive = trayActive;
        _notificationsActive = moduleActive && !_isSystemPaused;

        bool performanceAlertsEnabled = _settings.EnableCpuTempAlert || _settings.EnableGpuTempAlert || _settings.EnableMemoryAlert;
        bool batteryAlertsEnabled = _settings.IsLowBatteryAlertEnabled || _settings.EnableChargingStateAlert;
        bool needPerf = _notificationsActive && (overlayActive || trayActive || performanceAlertsEnabled);
        bool needBattery = _notificationsActive && (overlayActive || (trayActive && _settings.TrayShowBattery) || batteryAlertsEnabled);
        bool needCalendar = overlayActive;
        AlarmTimerService.Instance.SetMonitoringEnabled(overlayActive);

        if (needPerf && !_isPerfRunning)
        {
            _perfService?.Start();
            _isPerfRunning = true;
        }
        else if (!needPerf && _isPerfRunning)
        {
            _perfService?.Stop();
            _isPerfRunning = false;
        }

        if (needBattery && !_isBatteryRunning)
        {
            _batteryService?.Start();
            _isBatteryRunning = true;
        }
        else if (!needBattery && _isBatteryRunning)
        {
            _batteryService?.Stop();
            _isBatteryRunning = false;
        }

        if (needCalendar && !_isCalendarRunning)
        {
            _calendarService?.Start();
            _isCalendarRunning = true;
        }
        else if (!needCalendar && _isCalendarRunning)
        {
            _calendarService?.Stop();
            _isCalendarRunning = false;
        }

        if (!SkipTrayUiForTest)
        {
            // 1. オーバーレイ・ボックスウィンドウの同期
            RunOnUi(() =>
            {
                if (overlayActive)
                {
                    if (_islandWindow == null && _perfService != null && _batteryService != null)
                    {
                        _islandWindow = new OmniIslandWindow(
                            () => _settings,
                            s => SaveSettings(),
                            _perfService,
                            _batteryService,
                            _calendarService,
                            _navigateAction);
                    }
                    _islandWindow?.Show();
                    _islandWindow?.ApplySettings();
                }
                else
                {
                    // オーバーレイ OFF（タスクトレイ単独モード等）ではウィンドウを Hide せず Close して
                    // WPF ビジュアルツリー・タイマー・DWM サーフェスを完全解放する
                    if (_islandWindow != null)
                    {
                        try { _islandWindow.Close(); } catch { }
                        _islandWindow = null;
                        SanmiToys.Core.Helpers.MemoryTrimHelper.TrimWorkingSetDelayed(1500);
                    }
                }
            });

            // 2. タスクトレイアイコンの同期
            if (trayActive)
            {
                _trayManager?.ApplySettings(forceRebuildTrayOrder);
            }
            else
            {
                _trayManager?.Stop();
            }

            if (!_notificationsActive || overlayActive || !(performanceAlertsEnabled || batteryAlertsEnabled))
                RunOnUi(CloseStandaloneToast);
        }
    }

    public Task RefreshBatteryScanAsync()
    {
        return _batteryService?.ScanAsync() ?? Task.CompletedTask;
    }

    public Task SyncCalendarAsync()
    {
        return _calendarService?.SyncAsync() ?? Task.CompletedTask;
    }

    internal void EvaluateStandalonePerformanceAlerts(SystemPerformanceInfo perf, DateTime? nowOverride = null)
    {
        // オーバーレイ表示中は OmniIslandWindow 側がアラートを担うため二重発火を防止
        if (!_notificationsActive || _isOverlayActive) return;

        var now = nowOverride ?? DateTime.Now;
        var loc = LocalizationService.Instance;

        if (_settings.EnableCpuTempAlert && perf.CpuTemperature >= _settings.CpuTempAlertThreshold)
        {
            if (now - _lastTrayCpuAlertTime > TrayAlertCooldown)
            {
                _lastTrayCpuAlertTime = now;
                DispatchAlert(new IslandAlertInfo
                {
                    Type = IslandAlertType.CpuTemperature,
                    Title = loc["OmniGlance_CpuTempAlert"],
                    Message = string.Format(loc["OmniGlance_Alert_CpuCritical_Desc"], perf.CpuTempText),
                    LevelText = perf.CpuTempText,
                    BadgeText = "HOT",
                    Symbol = Wpf.Ui.Controls.SymbolRegular.DeveloperBoard20,
                    AlertColor = System.Windows.Media.Color.FromRgb(0xD9, 0x36, 0x3E)
                });
                return;
            }
        }

        if (_settings.EnableGpuTempAlert && perf.GpuTemperature >= _settings.GpuTempAlertThreshold)
        {
            if (now - _lastTrayGpuAlertTime > TrayAlertCooldown)
            {
                _lastTrayGpuAlertTime = now;
                DispatchAlert(new IslandAlertInfo
                {
                    Type = IslandAlertType.GpuTemperature,
                    Title = loc["OmniGlance_GpuTempAlert"],
                    Message = string.Format(loc["OmniGlance_Alert_GpuCritical_Desc"], perf.GpuTempText),
                    LevelText = perf.GpuTempText,
                    BadgeText = "HOT",
                    Symbol = Wpf.Ui.Controls.SymbolRegular.WindowDevTools20,
                    AlertColor = System.Windows.Media.Color.FromRgb(0xD9, 0x36, 0x3E)
                });
                return;
            }
        }

        if (_settings.EnableMemoryAlert && perf.RamUsage >= _settings.MemoryAlertThreshold)
        {
            if (now - _lastTrayRamAlertTime > TrayAlertCooldown)
            {
                _lastTrayRamAlertTime = now;
                DispatchAlert(new IslandAlertInfo
                {
                    Type = IslandAlertType.MemoryUsage,
                    Title = loc["OmniGlance_MemoryAlert"],
                    Message = string.Format(loc["OmniGlance_Alert_MemoryCritical_Desc"], perf.RamText),
                    LevelText = perf.RamText,
                    BadgeText = "FULL",
                    Symbol = Wpf.Ui.Controls.SymbolRegular.Ram20,
                    AlertColor = System.Windows.Media.Color.FromRgb(0xD9, 0x6B, 0x00)
                });
            }
        }
    }

    private void OnStandaloneLowBatteryAlert(DeviceBatteryInfo device)
    {
        if (!_notificationsActive || _isOverlayActive || !_settings.IsLowBatteryAlertEnabled) return;

        DispatchAlert(BuildBatteryAlertInfo(device));
    }

    private void OnStandaloneChargingStateChanged(DeviceBatteryInfo device, bool isCharging)
    {
        if (!_notificationsActive || _isOverlayActive || !_settings.EnableChargingStateAlert) return;

        DispatchAlert(BuildChargingAlertInfo(device, isCharging));
    }

    /// <summary>
    /// デバイスの充電開始・終了（満充電完了含む）通知用の <see cref="IslandAlertInfo"/> を構築します。
    /// </summary>
    internal static IslandAlertInfo BuildChargingAlertInfo(DeviceBatteryInfo device, bool isCharging)
    {
        var loc = LocalizationService.Instance;
        if (isCharging)
        {
            return new IslandAlertInfo
            {
                Type = IslandAlertType.ChargingStarted,
                DeviceName = device.Name,
                Title = loc["OmniGlance_Alert_ChargingStartedTitle"],
                Message = string.Format(loc["OmniGlance_Alert_ChargingStartedFormat"], device.Name, device.BatteryLevel),
                LevelText = device.BatteryText,
                BadgeText = "CHG",
                Symbol = Wpf.Ui.Controls.SymbolRegular.BatteryCharge24,
                IsMouse = device.IsMouse,
                AlertColor = System.Windows.Media.Color.FromRgb(0x16, 0xA3, 0x4A)
            };
        }

        bool isCompleted = device.BatteryLevel >= 99;
        return new IslandAlertInfo
        {
            Type = isCompleted ? IslandAlertType.ChargingCompleted : IslandAlertType.ChargingStopped,
            DeviceName = device.Name,
            Title = isCompleted
                ? loc["OmniGlance_Alert_ChargingCompletedTitle"]
                : loc["OmniGlance_Alert_ChargingStoppedTitle"],
            Message = string.Format(
                isCompleted
                    ? loc["OmniGlance_Alert_ChargingCompletedFormat"]
                    : loc["OmniGlance_Alert_ChargingStoppedFormat"],
                device.Name,
                device.BatteryLevel),
            LevelText = device.BatteryText,
            BadgeText = isCompleted ? "FULL" : "END",
            Symbol = device.Symbol,
            IsMouse = device.IsMouse,
            AlertColor = isCompleted
                ? System.Windows.Media.Color.FromRgb(0x0D, 0x94, 0x88)
                : System.Windows.Media.Color.FromRgb(0x25, 0x63, 0xEB)
        };
    }

    internal static IslandAlertInfo BuildBatteryAlertInfo(DeviceBatteryInfo device)
    {
        var loc = LocalizationService.Instance;
        string title = device.IsCriticalBattery
            ? loc["OmniGlance_Alert_CriticalTitle"]
            : loc["OmniGlance_Alert_LowTitle"];
        string message = string.Format(loc["OmniGlance_Alert_RemainingFormat"], device.Name, device.BatteryLevel);
        var alertColor = device.IsCriticalBattery
            ? System.Windows.Media.Color.FromRgb(0xD9, 0x36, 0x3E)
            : System.Windows.Media.Color.FromRgb(0xD9, 0x6B, 0x00);

        return new IslandAlertInfo
        {
            Type = device.IsCriticalBattery ? IslandAlertType.CriticalBattery : IslandAlertType.LowBattery,
            DeviceName = device.Name,
            Title = title,
            Message = message,
            LevelText = device.BatteryText,
            BadgeText = device.IsCriticalBattery ? "CRIT" : "LOW",
            Symbol = device.IsMouse ? Wpf.Ui.Controls.SymbolRegular.BatteryWarning24 : device.Symbol,
            IsMouse = device.IsMouse,
            AlertColor = alertColor
        };
    }

    private void CloseStandaloneToast()
    {
        _trayAlertToast?.Close();
        _trayAlertToast = null;
    }

    private void DispatchAlert(IslandAlertInfo alert, bool preview = false)
    {
        if (!preview && !_notificationsActive) return;
        if (_isOverlayActive && _islandWindow != null)
        {
            _islandWindow.TriggerAlert(alert);
            return;
        }

        if (TrayAlertDispatchedForTest != null)
        {
            TrayAlertDispatchedForTest(alert);
            return;
        }

        if (SkipTrayUiForTest) return;

        RunOnUi(() =>
        {
            if (!preview && !_notificationsActive) return;
            if (_trayAlertToast == null || !_trayAlertToast.IsLoaded)
            {
                _trayAlertToast = new TrayAlertToastWindow(() => _settings);
                _trayAlertToast.Closed += (_, _) => _trayAlertToast = null;
            }
            _trayAlertToast.ShowAlert(alert);
        });
    }

    public void TriggerTestAlert()
    {
        TriggerTestBatteryAlert();
    }

    public void TriggerTestBatteryAlert()
    {
        var testDev = new DeviceBatteryInfo
        {
            Id = "TEST_DEVICE",
            Name = "Wireless Studio Headset",
            Category = DeviceCategory.Headset,
            BatteryLevel = 9,
            IsCharging = false,
            IsConnected = true,
            IsLowBattery = false,
            IsCriticalBattery = true
        };

        DispatchAlert(BuildBatteryAlertInfo(testDev), preview: true);
    }

    public void TriggerTestCpuTempAlert()
    {
        var loc = LocalizationService.Instance;
        DispatchAlert(new IslandAlertInfo
        {
            Type = IslandAlertType.CpuTemperature,
            Title = loc["OmniGlance_CpuTempAlert"],
            Message = string.Format(loc["OmniGlance_Alert_CpuCritical_Desc"], "88°C"),
            LevelText = "88°C",
            BadgeText = "HOT",
            Symbol = Wpf.Ui.Controls.SymbolRegular.DeveloperBoard20,
            AlertColor = System.Windows.Media.Color.FromRgb(0xD9, 0x36, 0x3E)
        }, preview: true);
    }

    public void TriggerTestGpuTempAlert()
    {
        var loc = LocalizationService.Instance;
        DispatchAlert(new IslandAlertInfo
        {
            Type = IslandAlertType.GpuTemperature,
            Title = loc["OmniGlance_GpuTempAlert"],
            Message = string.Format(loc["OmniGlance_Alert_GpuCritical_Desc"], "85°C"),
            LevelText = "85°C",
            BadgeText = "HOT",
            Symbol = Wpf.Ui.Controls.SymbolRegular.WindowDevTools20,
            AlertColor = System.Windows.Media.Color.FromRgb(0xD9, 0x36, 0x3E)
        }, preview: true);
    }

    public void TriggerTestMemoryAlert()
    {
        var loc = LocalizationService.Instance;
        DispatchAlert(new IslandAlertInfo
        {
            Type = IslandAlertType.MemoryUsage,
            Title = loc["OmniGlance_MemoryAlert"],
            Message = string.Format(loc["OmniGlance_Alert_MemoryCritical_Desc"], "94%"),
            LevelText = "94%",
            BadgeText = "FULL",
            Symbol = Wpf.Ui.Controls.SymbolRegular.Ram20,
            AlertColor = System.Windows.Media.Color.FromRgb(0xD9, 0x6B, 0x00)
        }, preview: true);
    }

    public object? CreateSettingsView()
    {
        return new OmniGlanceSettingsView(this);
    }

    private static void RunOnUi(Action action)
    {
        var app = Application.Current;
        if (app?.Dispatcher == null) return;
        if (app.Dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            app.Dispatcher.InvokeAsync(action);
        }
    }
}
