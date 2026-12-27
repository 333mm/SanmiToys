using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using SanmiToys.Core.Services;
using SanmiToys.Modules.OmniGlance;
using SanmiToys.Modules.OmniGlance.Helpers;
using SanmiToys.Modules.OmniGlance.Models;
using SanmiToys.Modules.OmniGlance.Services;
using SanmiToys.Modules.OmniGlance.Views;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// OmniGlance のタスクトレイ単独モードでの各種警告通知、タスクバー位置準拠の配置計算、
/// 通知設定の表示条件、およびバッテリー閾値表記を検証するユニットテスト。
/// </summary>
[Collection("Localization")]
public class TrayAlertAndNotificationSettingsTests
{
    [Theory]
    [InlineData(IslandPositionSlot.StartStart, -1282, 38)]
    [InlineData(IslandPositionSlot.CenterStart, -790, 38)]
    [InlineData(IslandPositionSlot.EndStart, -298, 38)]
    [InlineData(IslandPositionSlot.StartCenter, -1282, 470)]
    [InlineData(IslandPositionSlot.EndCenter, -298, 470)]
    [InlineData(IslandPositionSlot.StartEnd, -1282, 902)]
    [InlineData(IslandPositionSlot.CenterEnd, -790, 902)]
    [InlineData(IslandPositionSlot.EndEnd, -298, 902)]
    public void NotificationPosition_AlignsVisibleBodyWithinWorkArea(IslandPositionSlot slot, double x, double y)
    {
        var workArea = new Rect(-1280, 40, 1280, 960);
        Assert.Equal((x, y), NotificationPlacement.Calculate(slot, workArea, 300, 100, 14, 12));
    }

    [Fact]
    public void NotificationPosition_BottomAvoidsIslandOnlyWhereBodiesOverlap()
    {
        var work = new Rect(-1280, 0, 1280, 1000);
        var island = new Rect(-800, 975, 320, 50);
        var (_, top) = NotificationPlacement.Calculate(IslandPositionSlot.CenterEnd, work, 322, 70, 16, 6, island);
        Assert.Equal(island.Top - 6, top + 70 - 16);
        var (_, otherTop) = NotificationPlacement.Calculate(IslandPositionSlot.EndEnd, work, 322, 70, 16, 6, island);
        Assert.Equal(work.Bottom - 6, otherTop + 70 - 16);
    }

    [Theory]
    [InlineData(0.7, 48, 38)]
    [InlineData(1.2, 48, 36.6666666667)]
    [InlineData(1.5, 32, 18.6666666667)]
    public void CompactPosition_TaskbarFitCentersBodyAtEachScale(double scale, double bar, double expectedHeight)
    {
        var bounds = new ScreenDpiBounds
        {
            ScreenLeft = -1280, ScreenTop = -100, ScreenWidth = 1280, ScreenHeight = 900,
            WorkLeft = -1280, WorkTop = -100, WorkRight = 0, WorkBottom = 800 - bar
        };
        var settings = new OmniGlanceSettings
        {
            AllowTaskbarPlacement = true, FitToTaskbar = true, PositionSlot = IslandPositionSlot.CenterEnd
        };
        double height = OmniIslandWindow.GetTaskbarPillHeight(bounds, settings, scale)!.Value;
        Assert.Equal(expectedHeight, height, 6);
        var (_, top) = OmniIslandWindow.CalculateCompactPosition(bounds, settings, scale, 300, height);
        Assert.Equal(800 - bar / 2, top + (height / 2 + 16) * scale, 6);
        Assert.InRange(top + 16 * scale, bounds.WorkBottom, 800 - height * scale);
        settings.IsCustomPosition = true;
        settings.CustomTop = top;
        Assert.Equal(height, OmniIslandWindow.GetTaskbarPillHeight(bounds, settings, scale));
        settings.CustomTop = 300;
        Assert.Null(OmniIslandWindow.GetTaskbarPillHeight(bounds, settings, scale));
        settings.IsCustomPosition = false;
        settings.AllowTaskbarPlacement = false;
        Assert.Null(OmniIslandWindow.GetTaskbarPillHeight(bounds, settings, scale));
    }

    [Fact]
    public void NotificationPosition_DefaultsToAutoAndPersistsIndependentlyOfBox()
    {
        var settings = JsonSerializer.Deserialize<OmniGlanceSettings>("{}")!;
        Assert.Null(settings.NotificationPositionSlot);
        settings.Orientation = IslandOrientation.Box;
        settings.BoxPositionSlot = IslandPositionSlot.StartStart;
        settings.NotificationPositionSlot = IslandPositionSlot.EndCenter;

        var restored = JsonSerializer.Deserialize<OmniGlanceSettings>(JsonSerializer.Serialize(settings))!;
        Assert.Equal(IslandPositionSlot.EndCenter, restored.NotificationPositionSlot);
        Assert.Equal(IslandPositionSlot.StartStart, restored.PositionSlot);
    }

    [Fact]
    public async Task OmniGlanceModule_NotificationsWorkWithoutTrayOrOverlay()
    {
        var module = new OmniGlanceModule(new SettingsService()) { SkipTrayUiForTest = true };
        var settings = module.Settings;
        settings.IsEnabled = true;
        settings.EnableTrayIcons = false;
        settings.EnableOverlay = false;
        settings.EnableCpuTempAlert = true;
        settings.CpuTempAlertThreshold = 80;
        settings.EnableGpuTempAlert = false;
        settings.EnableMemoryAlert = false;
        settings.LowBatteryAlertOverride = true;
        settings.EnableChargingStateAlert = true;
        var alerts = new List<IslandAlertInfo>();
        module.TrayAlertDispatchedForTest = alerts.Add;

        await module.InitializeAsync();
        try
        {
            Assert.False(module.IsTrayFeatureActive);
            Assert.False(module.IsOverlayActive);
            Assert.True(module.IsPerfServiceRunning);
            Assert.True(module.IsBatteryServiceRunning);
            Assert.False(module.IsCalendarServiceRunning);
            var sample = new SystemPerformanceInfo { CpuTemperature = 90 };
            module.EvaluateStandalonePerformanceAlerts(sample);
            Assert.Contains(alerts, alert => alert.Type == IslandAlertType.CpuTemperature);

            settings.EnableCpuTempAlert = false;
            settings.LowBatteryAlertOverride = false;
            settings.EnableChargingStateAlert = false;
            module.SyncTrayAndServicesState();
            Assert.False(module.IsPerfServiceRunning);
            Assert.False(module.IsBatteryServiceRunning);
        }
        finally
        {
            module.Stop();
        }
    }

    [Fact]
    public void TrayAlertToastWindow_DetectTaskbarEdgeFromBounds_DetectsAllFourEdges()
    {
        var screen = new Rect(0, 0, 1920, 1080);

        Assert.Equal(TaskbarEdge.Bottom, TrayAlertToastWindow.DetectTaskbarEdgeFromBounds(screen, new Rect(0, 0, 1920, 1032)));
        Assert.Equal(TaskbarEdge.Top, TrayAlertToastWindow.DetectTaskbarEdgeFromBounds(screen, new Rect(0, 48, 1920, 1032)));
        Assert.Equal(TaskbarEdge.Left, TrayAlertToastWindow.DetectTaskbarEdgeFromBounds(screen, new Rect(64, 0, 1856, 1080)));
        Assert.Equal(TaskbarEdge.Right, TrayAlertToastWindow.DetectTaskbarEdgeFromBounds(screen, new Rect(0, 0, 1856, 1080)));
    }

    [Fact]
    public void TrayAlertToastWindow_CalculateToastPosition_AlignsWithTaskbarEdge()
    {
        double w = 340;
        double h = 90;
        double margin = 14;

        var bottomWork = new Rect(0, 0, 1920, 1032);
        var (bLeft, bTop) = TrayAlertToastWindow.CalculateToastPosition(TaskbarEdge.Bottom, bottomWork, w, h, margin);
        Assert.Equal(bottomWork.Right - w + margin - 12, bLeft, 1);
        Assert.Equal(bottomWork.Bottom - h + margin - 10, bTop, 1);

        var topWork = new Rect(0, 48, 1920, 1032);
        var (tLeft, tTop) = TrayAlertToastWindow.CalculateToastPosition(TaskbarEdge.Top, topWork, w, h, margin);
        Assert.Equal(topWork.Right - w + margin - 12, tLeft, 1);
        Assert.Equal(topWork.Top - margin + 10, tTop, 1);

        var leftWork = new Rect(64, 0, 1856, 1080);
        var (lLeft, lTop) = TrayAlertToastWindow.CalculateToastPosition(TaskbarEdge.Left, leftWork, w, h, margin);
        Assert.Equal(leftWork.Left - margin + 10, lLeft, 1);
        Assert.Equal(leftWork.Bottom - h + margin - 12, lTop, 1);

        var rightWork = new Rect(0, 0, 1856, 1080);
        var (rLeft, rTop) = TrayAlertToastWindow.CalculateToastPosition(TaskbarEdge.Right, rightWork, w, h, margin);
        Assert.Equal(rightWork.Right - w + margin - 10, rLeft, 1);
        Assert.Equal(rightWork.Bottom - h + margin - 12, rTop, 1);
    }

    [Fact]
    public async Task OmniGlanceModule_TrayOnlyMode_DispatchesCpuGpuRamAndBatteryAlerts()
    {
        var settingsService = new SettingsService();
        var module = new OmniGlanceModule(settingsService)
        {
            SkipTrayUiForTest = true
        };

        var dispatched = new List<IslandAlertInfo>();
        module.TrayAlertDispatchedForTest = alert => dispatched.Add(alert);

        module.Settings.IsEnabled = true;
        module.Settings.EnableOverlay = false;
        module.Settings.EnableTrayIcons = true;
        module.Settings.EnableCpuTempAlert = true;
        module.Settings.CpuTempAlertThreshold = 80;
        module.Settings.EnableGpuTempAlert = true;
        module.Settings.GpuTempAlertThreshold = 80;
        module.Settings.EnableMemoryAlert = true;
        module.Settings.MemoryAlertThreshold = 85;

        await module.InitializeAsync();
        module.SyncTrayAndServicesState();

        Assert.True(module.IsTrayFeatureActive);
        Assert.False(module.IsOverlayActive);

        // 1. CPU 高温
        var perf = new SystemPerformanceInfo { CpuTemperature = 86, GpuTemperature = 50, RamUsage = 50 };
        var now = new DateTime(2026, 12, 11, 12, 0, 0);
        module.EvaluateStandalonePerformanceAlerts(perf, now);

        // 2. GPU 高温
        perf.CpuTemperature = 55;
        perf.GpuTemperature = 84;
        module.EvaluateStandalonePerformanceAlerts(perf, now.AddSeconds(5));

        // 3. メモリ逼迫
        perf.GpuTemperature = 55;
        perf.RamUsage = 92;
        module.EvaluateStandalonePerformanceAlerts(perf, now.AddSeconds(10));

        // 4. バッテリー低下警告（テストトリガー経由）
        module.TriggerTestBatteryAlert();

        Assert.Equal(4, dispatched.Count);
        Assert.Equal(IslandAlertType.CpuTemperature, dispatched[0].Type);
        Assert.Equal(IslandAlertType.GpuTemperature, dispatched[1].Type);
        Assert.Equal(IslandAlertType.MemoryUsage, dispatched[2].Type);
        Assert.Equal(IslandAlertType.CriticalBattery, dispatched[3].Type);

        // オーバーレイ有効時はトレイ単独アラート経路は重複発火しない
        dispatched.Clear();
        module.Settings.EnableOverlay = true;
        module.SyncTrayAndServicesState();
        perf.CpuTemperature = 90;
        module.EvaluateStandalonePerformanceAlerts(perf, now.AddMinutes(10));
        Assert.Empty(dispatched);

        module.Stop();
    }

    [Fact]
    public void BatteryThresholdLabels_ExplicitlyMentionBatteryAndAvoidParentheses()
    {
        var loc = LocalizationService.Instance;
        string original = loc.CurrentLanguageCode;

        try
        {
            loc.SetTemporaryLanguage("ja");
            Assert.Contains("バッテリー", loc["OmniGlance_LowThreshold"]);
            Assert.Contains("バッテリー", loc["OmniGlance_CriticalThreshold"]);
            Assert.DoesNotContain("(", loc["OmniGlance_LowThreshold"]);
            Assert.DoesNotContain("（", loc["OmniGlance_LowThreshold"]);
            Assert.DoesNotContain("(", loc["OmniGlance_CriticalThreshold"]);
            Assert.DoesNotContain("（", loc["OmniGlance_CriticalThreshold"]);

            loc.SetTemporaryLanguage("en");
            Assert.Contains("Battery", loc["OmniGlance_LowThreshold"], StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Battery", loc["OmniGlance_CriticalThreshold"], StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("(", loc["OmniGlance_LowThreshold"]);
            Assert.DoesNotContain("(", loc["OmniGlance_CriticalThreshold"]);
        }
        finally
        {
            loc.SetTemporaryLanguage(original);
        }
    }

    [Fact]
    public void OmniGlanceSettings_EnableChargingStateAlert_DefaultsToBatteryDisplayState()
    {
        // デフォルト（オーバーレイ＋バッテリー表示 ON）では ON
        var defaultSettings = new OmniGlanceSettings();
        Assert.True(defaultSettings.EnableChargingStateAlert);

        // タスクトレイ単独モードでバッテリー表示 ON のとき ON
        var trayBatteryOn = new OmniGlanceSettings
        {
            EnableOverlay = false,
            ShowBattery = false,
            EnableTrayIcons = true,
            TrayShowBattery = true
        };
        Assert.True(trayBatteryOn.EnableChargingStateAlert);

        // オーバーレイ・タスクトレイともにバッテリー表示 OFF のとき OFF
        var batteryDisplayOff = new OmniGlanceSettings
        {
            EnableOverlay = true,
            ShowBattery = false,
            EnableTrayIcons = true,
            TrayShowBattery = false
        };
        Assert.False(batteryDisplayOff.EnableChargingStateAlert);

        // 明示的に OFF / ON を指定した場合はその値が優先されること
        trayBatteryOn.EnableChargingStateAlert = false;
        Assert.False(trayBatteryOn.EnableChargingStateAlert);

        batteryDisplayOff.EnableChargingStateAlert = true;
        Assert.True(batteryDisplayOff.EnableChargingStateAlert);
    }

    [Fact]
    public void BatteryMonitorService_EvaluateChargingTransition_DetectsStartStopAndRespectsOption()
    {
        var cache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var settings = new OmniGlanceSettings { EnableChargingStateAlert = true };

        var mouse = new DeviceBatteryInfo
        {
            Id = "WIRELESS_PID",
            Name = "Sprime PM1",
            Category = DeviceCategory.Mouse,
            BatteryLevel = 45,
            IsCharging = false,
            IsOptionEnabled = true
        };

        // 初回検出時はベースライン記録のみで通知しないこと
        Assert.Null(BatteryMonitorService.EvaluateChargingTransition(cache, mouse, settings));

        // 変化なしは通知しないこと
        Assert.Null(BatteryMonitorService.EvaluateChargingTransition(cache, mouse, settings));

        // ケーブル接続で有線 PID に変わっても Name で同一デバイスと認識し、充電開始を検知すること
        var mouseWired = new DeviceBatteryInfo
        {
            Id = "WIRED_PID",
            Name = "Sprime PM1",
            Category = DeviceCategory.Mouse,
            BatteryLevel = 46,
            IsCharging = true,
            IsOptionEnabled = true
        };
        Assert.Equal(true, BatteryMonitorService.EvaluateChargingTransition(cache, mouseWired, settings));

        // 充電継続中は重複通知しないこと
        Assert.Null(BatteryMonitorService.EvaluateChargingTransition(cache, mouseWired, settings));

        // 充電終了（抜去・完了）を検知すること
        mouse.BatteryLevel = 100;
        mouse.IsCharging = false;
        Assert.Equal(false, BatteryMonitorService.EvaluateChargingTransition(cache, mouse, settings));

        // オプション OFF 時は通知せず状態のみ更新すること
        settings.EnableChargingStateAlert = false;
        mouse.IsCharging = true;
        Assert.Null(BatteryMonitorService.EvaluateChargingTransition(cache, mouse, settings));

        // オプションを再度 ON にしても直前の true が記録済みなので誤発火せず、次の false で終了通知すること
        settings.EnableChargingStateAlert = true;
        Assert.Null(BatteryMonitorService.EvaluateChargingTransition(cache, mouse, settings));
        mouse.IsCharging = false;
        Assert.Equal(false, BatteryMonitorService.EvaluateChargingTransition(cache, mouse, settings));

        // 個別無効化されたデバイスは通知しないこと
        mouse.IsOptionEnabled = false;
        mouse.IsCharging = true;
        Assert.Null(BatteryMonitorService.EvaluateChargingTransition(cache, mouse, settings));
    }

    [Fact]
    public void OmniGlanceModule_BuildChargingAlertInfo_BuildsDistinctAlertsForStartStopAndFull()
    {
        var loc = LocalizationService.Instance;
        string original = loc.CurrentLanguageCode;
        try
        {
            loc.SetTemporaryLanguage("ja");
            var dev = new DeviceBatteryInfo
            {
                Id = "DEV1",
                Name = "Test Mouse",
                Category = DeviceCategory.Mouse,
                BatteryLevel = 55,
                IsCharging = true
            };

            var startAlert = OmniGlanceModule.BuildChargingAlertInfo(dev, isCharging: true);
            Assert.Equal(IslandAlertType.ChargingStarted, startAlert.Type);
            Assert.Equal("CHG", startAlert.BadgeText);
            Assert.Equal("55%", startAlert.LevelText);
            Assert.Contains("Test Mouse", startAlert.Message);

            dev.BatteryLevel = 72;
            dev.IsCharging = false;
            var stopAlert = OmniGlanceModule.BuildChargingAlertInfo(dev, isCharging: false);
            Assert.Equal(IslandAlertType.ChargingStopped, stopAlert.Type);
            Assert.Equal("END", stopAlert.BadgeText);
            Assert.Equal(loc["OmniGlance_Alert_ChargingStoppedTitle"], stopAlert.Title);

            dev.BatteryLevel = 100;
            var fullAlert = OmniGlanceModule.BuildChargingAlertInfo(dev, isCharging: false);
            Assert.Equal(IslandAlertType.ChargingCompleted, fullAlert.Type);
            Assert.Equal("FULL", fullAlert.BadgeText);
            Assert.Equal(loc["OmniGlance_Alert_ChargingCompletedTitle"], fullAlert.Title);
        }
        finally
        {
            loc.SetTemporaryLanguage(original);
        }
    }

    [Fact]
    public async Task OmniGlanceModule_TrayOnlyMode_StartsBatteryServiceWhenChargingAlertEnabled()
    {
        var module = new OmniGlanceModule(new SettingsService())
        {
            SkipTrayUiForTest = true
        };
        module.Settings.IsEnabled = true;
        module.Settings.EnableOverlay = false;
        module.Settings.EnableTrayIcons = true;
        module.Settings.TrayShowBattery = false;
        module.Settings.EnableChargingStateAlert = false;
        module.Settings.LowBatteryAlertOverride = false;

        await module.InitializeAsync();
        Assert.False(module.IsBatteryServiceRunning);

        module.Settings.EnableChargingStateAlert = true;
        module.SyncTrayAndServicesState();
        Assert.True(module.IsBatteryServiceRunning);

        module.Stop();
    }

    [Theory]
    [InlineData("ja")]
    [InlineData("en")]
    [InlineData("zh-Hans")]
    [InlineData("zh-Hant")]
    [InlineData("ko")]
    [InlineData("de")]
    [InlineData("fr")]
    [InlineData("es")]
    public void ChargingAlertLocalizationKeys_ResolveAcrossAllLanguages(string langCode)
    {
        var loc = new LocalizationService();
        loc.SetTemporaryLanguage(langCode);

        string[] keys =
        {
            "OmniGlance_ChargingAlert_Title",
            "OmniGlance_ChargingAlert_Desc",
            "OmniGlance_Alert_ChargingStartedTitle",
            "OmniGlance_Alert_ChargingStartedFormat",
            "OmniGlance_Alert_ChargingStoppedTitle",
            "OmniGlance_Alert_ChargingStoppedFormat",
            "OmniGlance_Alert_ChargingCompletedTitle",
            "OmniGlance_Alert_ChargingCompletedFormat"
        };

        foreach (var key in keys)
        {
            string val = loc[key];
            Assert.False(string.IsNullOrWhiteSpace(val));
            Assert.NotEqual(key, val);
        }
    }
}
