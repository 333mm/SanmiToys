using System;
using System.Collections.Generic;
using System.Windows;
using SanmiToys.Core.Services;
using SanmiToys.Modules.OmniGlance.Models;
using SanmiToys.Modules.OmniGlance.Services;
using SanmiToys.Modules.OmniGlance.Views;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// タスクトレイクリック時の iOS 風グラフポップアップ（履歴記録・集計・配置・多言語・トレイ連携）のユニットテスト。
/// </summary>
[Collection("Localization")]
public class TrayMetricGraphTests
{
    [Fact]
    public void MetricHistoryService_RecordsPerformanceSnapshot_AndAggregates24Buckets()
    {
        var history = new OmniMetricHistoryService();
        var baseUtc = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var perf = new SystemPerformanceInfo();

        for (int i = 0; i < 24; i++)
        {
            perf.CpuTemperature = 50 + i;
            perf.GpuTemperature = 45 + i * 0.5;
            perf.CpuUsage = 20 + i * 2;
            perf.RamUsage = 55;
            perf.PowerUsageWatts = 40 + i;
            history.RecordPerformanceSnapshot(perf, baseUtc.AddSeconds(-59 + i * 2.5));
        }

        var buckets = history.GetBuckets(
            OmniTrayIconManager.KeyCpuTemp,
            TimeSpan.FromMinutes(1),
            bucketCount: 24,
            carryForwardLastKnown: false,
            nowUtc: baseUtc);

        Assert.Equal(24, buckets.Count);
        Assert.Contains(buckets, b => b.HasData);

        var stats = history.GetStats(OmniTrayIconManager.KeyCpuTemp, TimeSpan.FromMinutes(1), baseUtc);
        Assert.Equal(24, stats.SampleCount);
        Assert.Equal(50.0, stats.Min!.Value, 1);
        Assert.Equal(73.0, stats.Max!.Value, 1);
        Assert.Equal(73.0, stats.Current!.Value, 1);
    }

    [Fact]
    public void MetricHistoryService_BatteryCarryForward_PreservesLevelAndChargingState()
    {
        var history = new OmniMetricHistoryService();
        var nowUtc = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        string key = OmniTrayIconManager.KeyBatteryPrefix + "MOUSE_1";

        // ウィンドウ開始前（7時間前）に 90%、3時間前に 60% 放電中、1時間前に 75% 充電中を記録
        history.RecordSample(key, 90, isCharging: false, timestampUtc: nowUtc.AddHours(-7));
        history.RecordSample(key, 60, isCharging: false, timestampUtc: nowUtc.AddHours(-3));
        history.RecordSample(key, 75, isCharging: true, timestampUtc: nowUtc.AddHours(-1));

        var buckets = history.GetBuckets(
            key,
            TimeSpan.FromHours(6),
            bucketCount: 24,
            carryForwardLastKnown: true,
            nowUtc: nowUtc);

        Assert.Equal(24, buckets.Count);
        Assert.All(buckets, b => Assert.True(b.HasData));

        // 最初のバケットは 7 時間前の 90% を引き継ぐ
        Assert.Equal(90.0, buckets[0].Value!.Value, 1);
        Assert.False(buckets[0].IsCharging);

        // 最後のバケットは 1 時間前の 75%・充電中を引き継ぐ
        Assert.Equal(75.0, buckets[^1].Value!.Value, 1);
        Assert.True(buckets[^1].IsCharging);
    }

    [Fact]
    public void MetricHistoryService_RespectsCapacityLimit()
    {
        var history = new OmniMetricHistoryService(perfCapacity: 30, batteryCapacity: 30);
        var startUtc = new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);

        for (int i = 0; i < 60; i++)
        {
            history.RecordSample(OmniTrayIconManager.KeyGpuTemp, 40 + i, false, startUtc.AddSeconds(i));
        }

        var stats = history.GetStats(OmniTrayIconManager.KeyGpuTemp, TimeSpan.FromMinutes(5), startUtc.AddSeconds(60));
        Assert.Equal(30, stats.SampleCount);
        Assert.Equal(70.0, stats.Min!.Value, 1);
        Assert.Equal(99.0, stats.Max!.Value, 1);
    }

    [Fact]
    public void TrayMetricGraphPopupWindow_CalculatePopupPosition_PlacesAboveBottomTaskbarAndClampsToMonitor()
    {
        var workArea = new Rect(0, 0, 1920, 1032);
        double popupW = 360;
        double popupH = 284;
        double margin = 14;

        // 画面右下トレイアイコンをクリックした場合
        var (leftRightEdge, topBottomBar) = TrayMetricGraphPopupWindow.CalculatePopupPosition(
            cursorDipX: 1880,
            cursorDipY: 1055,
            popupWidth: popupW,
            popupHeight: popupH,
            workArea: workArea,
            shadowMargin: margin);

        // 右端から見切れず、タスクバー直上（workArea.Bottom 付近）に収まる
        Assert.True(leftRightEdge + popupW - margin <= workArea.Right - 7.9);
        Assert.Equal(workArea.Bottom - popupH + margin - 8, topBottomBar, 1);

        // タスクバーが上部にある場合は作業領域上端のすぐ下に配置
        var (_, topUpperBar) = TrayMetricGraphPopupWindow.CalculatePopupPosition(
            cursorDipX: 1200,
            cursorDipY: 20,
            popupWidth: popupW,
            popupHeight: popupH,
            workArea: new Rect(0, 48, 1920, 1032),
            shadowMargin: margin);

        Assert.Equal(48 - margin + 8, topUpperBar, 1);
    }

    [Fact]
    public void OmniTrayIconManager_LeftClick_InvokesMetricGraphForTemperatureAndBattery()
    {
        var settings = new OmniGlanceSettings { IsEnabled = true, EnableTrayIcons = true };
        using var perf = new PerformanceMonitorService(() => settings);
        using var bat = new BatteryMonitorService(() => settings);
        var history = new OmniMetricHistoryService();

        var clickedKeys = new List<string>();
        using var tray = new OmniTrayIconManager(
            () => settings,
            _ => { },
            perf,
            bat,
            historyService: history)
        {
            RunOnCurrentThreadForTest = true,
            MetricGraphClickOverride = key => clickedKeys.Add(key)
        };

        tray.HandleTrayLeftClick(OmniTrayIconManager.KeyCpuTemp);
        tray.HandleTrayLeftClick(OmniTrayIconManager.KeyGpuTemp);
        tray.HandleTrayLeftClick(OmniTrayIconManager.KeyBatteryPrefix + "LOGI_1");

        Assert.Equal(
            new[]
            {
                OmniTrayIconManager.KeyCpuTemp,
                OmniTrayIconManager.KeyGpuTemp,
                OmniTrayIconManager.KeyBatteryPrefix + "LOGI_1"
            },
            clickedKeys);
    }

    [Fact]
    public void GraphPopupLocalizationKeys_ExistAcrossAll8Languages()
    {
        var loc = LocalizationService.Instance;
        string originalLang = loc.CurrentLanguageCode;
        string[] languages = ["ja", "en", "zh-Hans", "zh-Hant", "ko", "de", "fr", "es"];
        string[] requiredKeys =
        [
            "OmniGlance_Graph_Now",
            "OmniGlance_Graph_Min",
            "OmniGlance_Graph_Avg",
            "OmniGlance_Graph_Max",
            "OmniGlance_Graph_AlertLine",
            "OmniGlance_Graph_Status_Normal",
            "OmniGlance_Graph_Status_Hot",
            "OmniGlance_Graph_Status_High",
            "OmniGlance_Graph_Status_Charging",
            "OmniGlance_Graph_Status_Discharging",
            "OmniGlance_Graph_Status_LowBattery",
            "OmniGlance_Graph_RecordedAt",
            "OmniGlance_Graph_OpenSettings"
        ];

        try
        {
            foreach (var lang in languages)
            {
                loc.SetTemporaryLanguage(lang);
                foreach (var key in requiredKeys)
                {
                    string val = loc[key];
                    Assert.False(string.IsNullOrWhiteSpace(val), $"Missing key '{key}' in '{lang}'");
                    Assert.NotEqual(key, val);
                }
            }
        }
        finally
        {
            loc.SetTemporaryLanguage(originalLang);
        }
    }

    [Fact]
    public void TrayMetricGraph_TimeRangeSelection_PersistsIndependentlyForPerfAndBattery()
    {
        var settings = new OmniGlanceSettings();
        Assert.Equal("1m", settings.TrayGraphPerfRange);
        Assert.Equal("1h", settings.TrayGraphBatteryRange);

        int saveCalls = 0;
        Action<OmniGlanceSettings> save = _ => saveCalls++;

        // パフォーマンス指標で "15m" (index 1) を選択 -> 保存され、別のパフォーマンス指標でも復元される
        TrayMetricGraphPopupWindow.SaveSelectedRange(OmniTrayIconManager.KeyCpuTemp, 1, settings, save);
        Assert.Equal("15m", settings.TrayGraphPerfRange);
        Assert.Equal(1, saveCalls);
        Assert.Equal(1, TrayMetricGraphPopupWindow.ResolveSavedRangeIndex(OmniTrayIconManager.KeyCpuTemp, settings));
        Assert.Equal(1, TrayMetricGraphPopupWindow.ResolveSavedRangeIndex(OmniTrayIconManager.KeyGpuTemp, settings));

        // バッテリー指標で "24h" (index 2) を選択 -> パフォーマンス側の設定に影響せず独立して保存・復元される
        string batKey = OmniTrayIconManager.KeyBatteryPrefix + "MOUSE_1";
        TrayMetricGraphPopupWindow.SaveSelectedRange(batKey, 2, settings, save);
        Assert.Equal("24h", settings.TrayGraphBatteryRange);
        Assert.Equal("15m", settings.TrayGraphPerfRange);
        Assert.Equal(2, saveCalls);
        Assert.Equal(2, TrayMetricGraphPopupWindow.ResolveSavedRangeIndex(batKey, settings));

        // 同じ値の再選択時は不要な保存を行わない
        TrayMetricGraphPopupWindow.SaveSelectedRange(batKey, 2, settings, save);
        Assert.Equal(2, saveCalls);

        // JSON 往復後も保持される
        string json = System.Text.Json.JsonSerializer.Serialize(settings);
        var restored = System.Text.Json.JsonSerializer.Deserialize<OmniGlanceSettings>(json);
        Assert.NotNull(restored);
        Assert.Equal(1, TrayMetricGraphPopupWindow.ResolveSavedRangeIndex(OmniTrayIconManager.KeyRamUsage, restored));
        Assert.Equal(2, TrayMetricGraphPopupWindow.ResolveSavedRangeIndex(batKey, restored));

        // 未知の文字列は安全に先頭インデックス (0) へフォールバック
        restored!.TrayGraphPerfRange = "invalid";
        restored.TrayGraphBatteryRange = "";
        Assert.Equal(0, TrayMetricGraphPopupWindow.ResolveSavedRangeIndex(OmniTrayIconManager.KeyCpuTemp, restored));
        Assert.Equal(0, TrayMetricGraphPopupWindow.ResolveSavedRangeIndex(batKey, restored));
    }
}
