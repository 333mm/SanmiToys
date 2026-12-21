using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using SanmiToys.Core.Services;
using SanmiToys.Modules.OmniGlance;
using SanmiToys.Modules.OmniGlance.Models;
using SanmiToys.Modules.OmniGlance.Services;
using SanmiToys.Modules.OmniGlance.Views;
using SanmiToys.Modules.SwiftVolume.Core;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// アプリ全体の低負荷化・メモリ使用量削減（リングバッファ、トレイ描画スキップ、
/// マイクポーリング停止、適応型時計タイマー、ロック時休止、GC省メモリ設定）の単体テスト。
/// </summary>
public class ResourceAndMemoryOptimizationTests
{
    [Fact]
    public void OmniMetricHistoryService_RingBuffer_PreservesOrderAndStatsAfterWrapAround()
    {
        var history = new OmniMetricHistoryService(perfCapacity: 24, batteryCapacity: 24);
        var baseTime = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);

        // 容量 24 に対して 60 サンプル投入し、複数回ラップアラウンドさせる
        for (int i = 0; i < 60; i++)
        {
            history.RecordSample(OmniTrayIconManager.KeyCpuTemp, 40.0 + i, false, baseTime.AddSeconds(i));
        }

        var latest = history.GetLatestSample(OmniTrayIconManager.KeyCpuTemp);
        Assert.NotNull(latest);
        Assert.Equal(99.0, latest!.Value.Value);

        // 保持されているのは直近 24 サンプル (76.0 〜 99.0) のみ
        var stats = history.GetStats(OmniTrayIconManager.KeyCpuTemp, TimeSpan.FromMinutes(5), baseTime.AddSeconds(60));
        Assert.Equal(24, stats.SampleCount);
        Assert.Equal(76.0, stats.Min);
        Assert.Equal(99.0, stats.Max);
        Assert.Equal(99.0, stats.Current);

        var buckets = history.GetBuckets(OmniTrayIconManager.KeyCpuTemp, TimeSpan.FromSeconds(24), bucketCount: 6, nowUtc: baseTime.AddSeconds(60));
        Assert.Equal(6, buckets.Count);
        Assert.All(buckets, b => Assert.True(b.HasData));
    }

    [Fact]
    public void OmniTrayIconManager_TooltipOnlyChange_SkipsIconReRendering()
    {
        Exception? staException = null;
        var thread = new Thread(() =>
        {
            try
            {
                var settings = new OmniGlanceSettings
                {
                    IsEnabled = true,
                    EnableTrayIcons = true,
                    EnableOverlay = false,
                    TrayShowCpuUsage = true,
                    TrayShowCpuTemp = false,
                    TrayShowGpuUsage = false,
                    TrayShowGpuTemp = false,
                    TrayShowRamUsage = false,
                    TrayShowPowerUsage = false,
                    TrayShowBattery = false
                };

                using var perf = new PerformanceMonitorService(() => settings);
                using var bat = new BatteryMonitorService(() => settings);
                using var mgr = new OmniTrayIconManager(() => settings, _ => { }, perf, bat)
                {
                    RunOnCurrentThreadForTest = true,
                    ShellNotifyOverride = (_, _) => true,
                    ShellGetRectOverride = id => id == 4501 ? (1000, 1040, 1024, 1072) : (1024, 1040, 1048, 1072)
                };

                perf.PerformanceInfo.CpuUsage = 20.0;
                perf.PerformanceInfo.CpuTemperature = 45.0;
                mgr.Start();

                int initialRenders = mgr.IconRenderCountForTest;
                Assert.True(initialRenders >= 2); // Icon + Value の初回描画

                // CPU 使用率は 20% のまま、ツールチップにのみ含まれる CPU 温度を 45℃ -> 52℃ に変化させる
                perf.PerformanceInfo.CpuTemperature = 52.0;
                mgr.UpdateAllIcons();

                // 絵柄は不変のため IconRenderCountForTest は増えず、TooltipOnlyUpdateCountForTest のみ増加すること
                Assert.Equal(initialRenders, mgr.IconRenderCountForTest);
                Assert.True(mgr.TooltipOnlyUpdateCountForTest >= 2);
            }
            catch (Exception ex)
            {
                staException = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(staException);
    }

    [Fact]
    public void SwiftVolumeTrayManager_ShouldRunMicGlowPollTimer_OnlyWhenUnmutedAndGlowEnabled()
    {
        Assert.True(SwiftVolumeTrayManager.ShouldRunMicGlowPollTimer(isStarted: true, isSuspended: false, showMicTrayIcon: true, enableMicGlow: true, isMicMuted: false));
        Assert.False(SwiftVolumeTrayManager.ShouldRunMicGlowPollTimer(isStarted: true, isSuspended: false, showMicTrayIcon: true, enableMicGlow: true, isMicMuted: true));
        Assert.False(SwiftVolumeTrayManager.ShouldRunMicGlowPollTimer(isStarted: true, isSuspended: false, showMicTrayIcon: true, enableMicGlow: false, isMicMuted: false));
        Assert.False(SwiftVolumeTrayManager.ShouldRunMicGlowPollTimer(isStarted: true, isSuspended: false, showMicTrayIcon: false, enableMicGlow: true, isMicMuted: false));
        Assert.False(SwiftVolumeTrayManager.ShouldRunMicGlowPollTimer(isStarted: true, isSuspended: true, showMicTrayIcon: true, enableMicGlow: true, isMicMuted: false));
        Assert.False(SwiftVolumeTrayManager.ShouldRunMicGlowPollTimer(isStarted: false, isSuspended: false, showMicTrayIcon: true, enableMicGlow: true, isMicMuted: false));
    }

    [Fact]
    public void OmniIslandWindow_CalculateOptimalClockInterval_AdaptsToShowSecondsAndMinuteBoundary()
    {
        var midMinute = new DateTime(2026, 12, 18, 12, 34, 20, 0);
        Assert.Equal(TimeSpan.FromSeconds(1), OmniIslandWindow.CalculateOptimalClockInterval(showSeconds: true, isExpanded: false, midMinute));
        Assert.Equal(TimeSpan.FromSeconds(1), OmniIslandWindow.CalculateOptimalClockInterval(showSeconds: false, isExpanded: true, midMinute));

        // 秒表示 OFF & コンパクト時は最大 5 秒に緩和されること
        var compactMid = OmniIslandWindow.CalculateOptimalClockInterval(showSeconds: false, isExpanded: false, midMinute);
        Assert.Equal(TimeSpan.FromSeconds(5), compactMid);

        // 分境界直前 (58.5 秒) は次の 00 秒に合わせて 1.54 秒程度で起床すること
        var nearMinute = new DateTime(2026, 12, 18, 12, 34, 58, 500);
        var compactNear = OmniIslandWindow.CalculateOptimalClockInterval(showSeconds: false, isExpanded: false, nearMinute);
        Assert.InRange(compactNear.TotalMilliseconds, 1400, 1700);
    }

    [Fact]
    public async System.Threading.Tasks.Task OmniGlanceModule_SetSystemPaused_SuspendsAndResumesServicesCleanly()
    {
        var module = new OmniGlanceModule(SettingsService.Instance)
        {
            SkipTrayUiForTest = true
        };
        module.Settings.IsEnabled = true;
        module.Settings.EnableOverlay = false;
        module.Settings.EnableTrayIcons = true;
        module.Settings.TrayShowBattery = true;

        await module.InitializeAsync();
        Assert.True(module.IsPerfServiceRunning);
        Assert.True(module.IsBatteryServiceRunning);

        module.SetSystemPaused(true);
        Assert.False(module.IsPerfServiceRunning);
        Assert.False(module.IsBatteryServiceRunning);

        module.SetSystemPaused(false);
        Assert.True(module.IsPerfServiceRunning);
        Assert.True(module.IsBatteryServiceRunning);

        module.Stop();
    }

    [Fact]
    public void BatteryMonitorService_And_HostGcConfig_UseLowOverheadDefaults()
    {
        Assert.Equal(30000, BatteryMonitorService.DefaultScanIntervalMs);

        string templatePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "SanmiToys.Host", "runtimeconfig.template.json"));
        Assert.True(File.Exists(templatePath), $"runtimeconfig.template.json not found at {templatePath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(templatePath));
        var cfg = doc.RootElement.GetProperty("configProperties");
        Assert.True(cfg.GetProperty("System.GC.ConserveMemory").GetInt32() >= 5);
        Assert.False(cfg.GetProperty("System.GC.RetainVM").GetBoolean());
    }
}
