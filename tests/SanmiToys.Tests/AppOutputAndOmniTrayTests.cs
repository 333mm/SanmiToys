using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SanmiToys.Core.Services;
using SanmiToys.Modules.OmniGlance;
using SanmiToys.Modules.OmniGlance.Models;
using SanmiToys.Modules.SwiftVolume.Core;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// SwiftVolumeアプリ別出力デバイス変更とOmniGlanceタスクトレイ機能の単体テスト
/// </summary>
public class AppOutputAndOmniTrayTests
{
    [Theory]
    [InlineData(1.0f, false, 30, true)]
    [InlineData(1.0f, false, 0, true)]
    [InlineData(1.0f, false, 100, false)]
    [InlineData(0.65f, false, 30, false)]
    [InlineData(1.0f, true, 30, false)]
    public void InitialAppVolume_PreservesExistingWindowsLevelsAndMute(float current, bool muted, int volume, bool expected)
    {
        Assert.Equal(expected, SanmiToys.Modules.SwiftVolume.Core.DeviceEnumerationService
            .ShouldApplyInitialAppVolume(current, muted, volume));
    }

    [Fact]
    public void OmniGlanceSettingsView_UsesValidSymbolRegular()
    {
        Assert.True(Enum.IsDefined(typeof(Wpf.Ui.Controls.SymbolRegular), Wpf.Ui.Controls.SymbolRegular.Desktop24));
        Assert.True(Enum.IsDefined(typeof(Wpf.Ui.Controls.SymbolRegular), Wpf.Ui.Controls.SymbolRegular.Temperature24));
        Assert.True(Enum.IsDefined(typeof(Wpf.Ui.Controls.SymbolRegular), Wpf.Ui.Controls.SymbolRegular.BatteryCharge24));
        Assert.True(Enum.IsDefined(typeof(Wpf.Ui.Controls.SymbolRegular), Wpf.Ui.Controls.SymbolRegular.ReOrderDotsVertical16));
        Assert.True(Enum.IsDefined(typeof(Wpf.Ui.Controls.SymbolRegular), Wpf.Ui.Controls.SymbolRegular.Keyboard24));
        Assert.True(Enum.IsDefined(typeof(Wpf.Ui.Controls.SymbolRegular), Wpf.Ui.Controls.SymbolRegular.Headphones24));
        Assert.True(Enum.IsDefined(typeof(Wpf.Ui.Controls.SymbolRegular), Wpf.Ui.Controls.SymbolRegular.Games24));
        Assert.True(Enum.IsDefined(typeof(Wpf.Ui.Controls.SymbolRegular), Wpf.Ui.Controls.SymbolRegular.Phone24));
        Assert.True(Enum.IsDefined(typeof(Wpf.Ui.Controls.SymbolRegular), Wpf.Ui.Controls.SymbolRegular.Flash20));
        Assert.True(Enum.IsDefined(typeof(Wpf.Ui.Controls.SymbolRegular), Wpf.Ui.Controls.SymbolRegular.Eye24));
        Assert.True(Enum.IsDefined(typeof(Wpf.Ui.Controls.SymbolRegular), Wpf.Ui.Controls.SymbolRegular.EyeOff24));
        Assert.True(Enum.IsDefined(typeof(Wpf.Ui.Controls.SymbolRegular), Wpf.Ui.Controls.SymbolRegular.Dismiss16));
        Assert.True(Enum.IsDefined(typeof(Wpf.Ui.Controls.SymbolRegular), Wpf.Ui.Controls.SymbolRegular.Temperature20));
        Assert.True(Enum.IsDefined(typeof(Wpf.Ui.Controls.SymbolRegular), Wpf.Ui.Controls.SymbolRegular.CursorHover24));
    }

    [Fact]
    public void OmniTrayIconManager_RenderFixedAndDeviceIcons_CreatesValidHIcons()
    {
        IntPtr fixedIcon = IntPtr.Zero;
        IntPtr deviceIcon = IntPtr.Zero;
        IntPtr valueIcon = IntPtr.Zero;
        Exception? threadEx = null;
        var t = new Thread(() =>
        {
            try
            {
                fixedIcon = SanmiToys.Modules.OmniGlance.Services.OmniTrayIconManager.RenderFixedSymbolIcon(
                    SanmiToys.Modules.OmniGlance.Services.OmniTrayIconManager.KeyCpuTemp,
                    System.Windows.Media.Colors.White,
                    System.Windows.Media.Colors.White);
                deviceIcon = SanmiToys.Modules.OmniGlance.Services.OmniTrayIconManager.RenderDeviceCategoryIcon(
                    DeviceCategory.Mouse,
                    System.Windows.Media.Colors.White,
                    false);
                valueIcon = SanmiToys.Modules.OmniGlance.Services.OmniTrayIconManager.RenderValueIcon(
                    "68",
                    "%",
                    System.Windows.Media.Colors.White);
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();

        Assert.Null(threadEx);
        Assert.NotEqual(IntPtr.Zero, fixedIcon);
        Assert.NotEqual(IntPtr.Zero, deviceIcon);
        Assert.NotEqual(IntPtr.Zero, valueIcon);
    }

    [Fact]
    public void PhoneLinkBatteryProvider_IgnoresNotificationPercentages_ReturnsRealBattery()
    {
        string json = """
        {
          "type": "AdaptiveCard",
          "body": [
            {
              "type": "Image",
              "tooltip": "バッテリー残量 68%%、充電中",
              "altText": "デバイスが充電中です。現在、バッテリ残量は 68%% です"
            },
            {
              "type": "TextBlock",
              "text": "68%"
            },
            {
              "type": "Container",
              "preview": {
                "body": [
                  { "type": "TextBlock", "text": "15%オフクーポンを2枚進呈しました！" }
                ]
              }
            }
          ]
        }
        """;

        var (level, isCharging, isConnected) =
            SanmiToys.Modules.OmniGlance.Services.BatteryProviders.PhoneLinkBatteryProvider.ParseCompanionJson(json);

        Assert.Equal(68, level);
        Assert.True(isCharging);
        Assert.True(isConnected);
    }

    [Fact]
    public void OmniTrayIconManager_MoveSetAndHideSet_UpdatesOrderAndVisibility()
    {
        var settings = new OmniGlanceSettings
        {
            EnableTrayIcons = false, // テスト内でShell_NotifyIconを呼ばないようにする
            TrayShowCpuUsage = true,
            TrayShowCpuTemp = true,
            TrayShowRamUsage = true
        };
        var perf = new SanmiToys.Modules.OmniGlance.Services.PerformanceMonitorService(() => settings);
        var bat = new SanmiToys.Modules.OmniGlance.Services.BatteryMonitorService(() => settings);
        var manager = new SanmiToys.Modules.OmniGlance.Services.OmniTrayIconManager(
            () => settings,
            s => settings = s,
            perf,
            bat);

        // CpuTemp を左（先頭 CpuUsage の位置）へ移動
        bool moved = manager.MoveSetInOrder(SanmiToys.Modules.OmniGlance.Services.OmniTrayIconManager.KeyCpuTemp, -1);
        Assert.True(moved);
        Assert.Equal(SanmiToys.Modules.OmniGlance.Services.OmniTrayIconManager.KeyCpuTemp, settings.TrayItemOrder[0]);
        Assert.Equal(SanmiToys.Modules.OmniGlance.Services.OmniTrayIconManager.KeyCpuUsage, settings.TrayItemOrder[1]);

        // 先頭をさらに左へは移動不可
        Assert.False(manager.MoveSetInOrder(SanmiToys.Modules.OmniGlance.Services.OmniTrayIconManager.KeyCpuTemp, -1));

        // HideSet で対象セットを非表示（格納）
        manager.HideSet(SanmiToys.Modules.OmniGlance.Services.OmniTrayIconManager.KeyCpuTemp);
        Assert.False(settings.TrayShowCpuTemp);

        perf.Dispose();
        bat.Dispose();
    }

    [Fact]
    public void OmniTrayIconManager_NormalizeOrder_ExpandsPerDeviceBatteriesAndPreservesOrder()
    {
        var custom = new System.Collections.Generic.List<string> { "Battery:mouse-1", "CpuTemp", "InvalidKey", "Battery:phone-1" };
        var normalized = SanmiToys.Modules.OmniGlance.Services.OmniTrayIconManager.NormalizeOrder(
            custom,
            new[] { "mouse-1", "phone-1", "kb-1" });

        Assert.Equal("Battery:mouse-1", normalized[0]);
        Assert.Equal("CpuTemp", normalized[1]);
        Assert.Equal("Battery:phone-1", normalized[2]);
        Assert.Contains("Battery:kb-1", normalized);
        Assert.Contains("CpuUsage", normalized);
        Assert.Contains("RamUsage", normalized);
        Assert.DoesNotContain("InvalidKey", normalized);
    }

    [Theory]
    [InlineData(@"\\?\SWD#MMDEVAPI#{0.0.0.00000000}.{12345678-1234-1234-1234-1234567890ab}#{e6327cad-dcec-4949-ae8a-991e976a79d2}", "{0.0.0.00000000}.{12345678-1234-1234-1234-1234567890ab}")]
    [InlineData("{0.0.0.00000000}.{abcdef12-3456-7890-abcd-ef1234567890}", "{0.0.0.00000000}.{abcdef12-3456-7890-abcd-ef1234567890}")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void PolicyConfig_ExtractEndpointId_ParsesCorrectly(string? raw, string? expected)
    {
        var result = PolicyConfig.ExtractEndpointId(raw);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void PolicyConfig_GetApplicationOutputDevice_DoesNotThrowOnCurrentProcess()
    {
        uint currentPid = (uint)Environment.ProcessId;
        var ex = Record.Exception(() => PolicyConfig.GetApplicationOutputDevice(currentPid));
        Assert.Null(ex);
    }

    [Fact]
    public void OmniGlanceSettings_TrayProperties_HaveExpectedDefaultsAndSerialize()
    {
        var settings = new OmniGlanceSettings();
        Assert.False(settings.IsEnabled);
        Assert.True(settings.EnableOverlay);
        Assert.False(settings.EnableTrayIcons);
        Assert.True(settings.TrayShowCpuUsage);
        Assert.True(settings.TrayShowCpuTemp);
        Assert.False(settings.TrayShowGpuUsage);
        Assert.False(settings.TrayShowGpuTemp);
        Assert.True(settings.TrayShowRamUsage);
        Assert.True(settings.TrayShowBattery);

        settings.EnableOverlay = false;
        settings.EnableTrayIcons = true;
        settings.TrayShowGpuUsage = true;
        settings.TrayShowGpuTemp = true;

        var json = JsonSerializer.Serialize(settings);
        var restored = JsonSerializer.Deserialize<OmniGlanceSettings>(json);

        Assert.NotNull(restored);
        Assert.False(restored!.EnableOverlay);
        Assert.True(restored.EnableTrayIcons);
        Assert.True(restored.TrayShowGpuUsage);
        Assert.True(restored.TrayShowGpuTemp);
    }

    [Fact]
    public void OmniGlanceSettings_IgnoresLegacyTrayDisplayModeProperty()
    {
        // 廃止されたタスクバーミニバー方式の設定値が既存JSONに残っていても安全に読み込めること
        const string legacyJson = """
        {
          "IsEnabled": true,
          "EnableTrayIcons": true,
          "TrayDisplayMode": 0
        }
        """;

        var restored = JsonSerializer.Deserialize<OmniGlanceSettings>(legacyJson);

        Assert.NotNull(restored);
        Assert.True(restored!.IsEnabled);
        Assert.True(restored.EnableTrayIcons);
    }

    [Fact]
    public async Task OmniGlanceModule_OverlayAndTrayToggles_OperateIndependently()
    {
        var settingsService = new SettingsService();
        var module = new OmniGlanceModule(settingsService)
        {
            SkipTrayUiForTest = true
        };

        // 1. OmniGlance ON + タスクトレイのみ ON + オーバーレイ/ボックス OFF
        module.Settings.IsEnabled = true;
        module.Settings.EnableOverlay = false;
        module.Settings.EnableTrayIcons = true;
        module.Settings.TrayShowBattery = true;
        // 充電通知が有効だと、トレイのバッテリー表示を消しても監視が必要になる。
        module.Settings.EnableChargingStateAlert = false;
        module.Settings.LowBatteryAlertOverride = null;
        module.Settings.EnableCpuTempAlert = false;
        module.Settings.EnableGpuTempAlert = false;
        module.Settings.EnableMemoryAlert = false;

        await module.InitializeAsync();
        Assert.True(module.IsEnabled);
        Assert.False(module.IsOverlayActive);
        Assert.True(module.IsTrayFeatureActive);
        Assert.True(module.IsPerfServiceRunning);
        Assert.True(module.IsBatteryServiceRunning);
        Assert.False(module.IsCalendarServiceRunning);

        // トレイのバッテリー表示のみOFFにするとバッテリー監視だけ停止する
        module.Settings.TrayShowBattery = false;
        module.SyncTrayAndServicesState();
        Assert.True(module.IsPerfServiceRunning);
        Assert.False(module.IsBatteryServiceRunning);

        // 2. OmniGlance ON + オーバーレイ/ボックスのみ ON + タスクトレイ OFF
        module.Settings.EnableOverlay = true;
        module.Settings.EnableTrayIcons = false;
        module.SyncTrayAndServicesState();
        Assert.True(module.IsOverlayActive);
        Assert.False(module.IsTrayFeatureActive);
        Assert.True(module.IsPerfServiceRunning);
        Assert.True(module.IsBatteryServiceRunning);
        Assert.True(module.IsCalendarServiceRunning);

        // 3. OmniGlance ON + 両方 ON
        module.Settings.EnableTrayIcons = true;
        module.SyncTrayAndServicesState();
        Assert.True(module.IsOverlayActive);
        Assert.True(module.IsTrayFeatureActive);
        Assert.True(module.IsPerfServiceRunning);
        Assert.True(module.IsBatteryServiceRunning);
        Assert.True(module.IsCalendarServiceRunning);

        // 4. OmniGlance ON + 両方 OFF -> 全監視停止
        module.Settings.EnableOverlay = false;
        module.Settings.EnableTrayIcons = false;
        module.SyncTrayAndServicesState();
        Assert.False(module.IsOverlayActive);
        Assert.False(module.IsTrayFeatureActive);
        Assert.False(module.IsPerfServiceRunning);
        Assert.False(module.IsBatteryServiceRunning);
        Assert.False(module.IsCalendarServiceRunning);

        // 5. 両方 ON 設定のままモジュール全体を OFF (Stop) -> すべて停止
        module.Settings.EnableOverlay = true;
        module.Settings.EnableTrayIcons = true;
        module.SyncTrayAndServicesState();
        Assert.True(module.IsOverlayActive);
        Assert.True(module.IsTrayFeatureActive);

        module.Settings.IsEnabled = false;
        module.Stop();
        Assert.False(module.IsOverlayActive);
        Assert.False(module.IsTrayFeatureActive);
        Assert.False(module.IsPerfServiceRunning);
        Assert.False(module.IsBatteryServiceRunning);
        Assert.False(module.IsCalendarServiceRunning);
    }

    [Theory]
    [InlineData("SwiftVolume_AppOutput_Header")]
    [InlineData("SwiftVolume_AppOutput_SystemDefault")]
    [InlineData("SwiftVolume_AppOutput_DefaultTag")]
    [InlineData("SwiftVolume_AppOutput_TooltipFormat")]
    [InlineData("SwiftVolume_AppOutput_RightClickHint")]
    [InlineData("OmniGlance_Tray_Section")]
    [InlineData("OmniGlance_Tray_Enable")]
    [InlineData("OmniGlance_Tray_Enable_Desc")]
    [InlineData("OmniGlance_Tray_ItemsHeader")]
    [InlineData("OmniGlance_Tray_CpuUsage")]
    [InlineData("OmniGlance_Tray_CpuTemp")]
    [InlineData("OmniGlance_Tray_GpuUsage")]
    [InlineData("OmniGlance_Tray_GpuTemp")]
    [InlineData("OmniGlance_Tray_RamUsage")]
    [InlineData("OmniGlance_Tray_PowerUsage")]
    [InlineData("OmniGlance_Tray_Battery")]
    [InlineData("OmniGlance_Tray_HideAll")]
    [InlineData("OmniGlance_Tray_MoveLeft")]
    [InlineData("OmniGlance_Tray_MoveRight")]
    [InlineData("OmniGlance_Tray_HideThisSet")]
    [InlineData("OmniGlance_Tray_OpenReorderBar")]
    [InlineData("OmniGlance_Tray_ReorderHint")]
    public void LocalizationService_ContainsNewKeys(string key)
    {
        var value = LocalizationService.Instance[key];
        Assert.False(string.IsNullOrWhiteSpace(value));
        Assert.NotEqual(key, value);
    }
}
