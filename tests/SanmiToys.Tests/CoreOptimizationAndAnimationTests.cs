using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SanmiToys.Core.Helpers;
using SanmiToys.Core.Services;
using SanmiToys.Modules.OmniGlance.Models;
using SanmiToys.Modules.OmniGlance.Services;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// アプリ全体の軽量・高速化、共通基盤リファクタリング、およびマイクロアニメーション基盤の単体テスト。
/// </summary>
public class CoreOptimizationAndAnimationTests
{
    [Theory]
    [InlineData("ja")]
    [InlineData("en")]
    [InlineData("zh-Hans")]
    [InlineData("zh-Hant")]
    [InlineData("ko")]
    [InlineData("de")]
    [InlineData("fr")]
    [InlineData("es")]
    public void LocalizationService_LoadsAllSupportedLanguagesFromEmbeddedJson(string langCode)
    {
        var loc = new LocalizationService();
        loc.SetTemporaryLanguage(langCode);

        Assert.Equal(langCode, loc.EffectiveLanguageCode);
        string title = loc["Dashboard_EnabledModules"];
        string sysLang = loc["General_Language_System"];

        Assert.False(string.IsNullOrWhiteSpace(title));
        Assert.NotEqual("Dashboard_EnabledModules", title);
        Assert.False(string.IsNullOrWhiteSpace(sysLang));
        Assert.NotEqual("General_Language_System", sysLang);
    }

    [Fact]
    public void ScreenWorkAreaHelper_DetectsTaskbarEdgesAndClampsCorrectly()
    {
        var monitor = new Rect(0, 0, 1920, 1080);

        Assert.Equal(TaskbarEdge.Bottom, ScreenWorkAreaHelper.DetectTaskbarEdge(monitor, new Rect(0, 0, 1920, 1032)));
        Assert.Equal(TaskbarEdge.Top, ScreenWorkAreaHelper.DetectTaskbarEdge(monitor, new Rect(0, 48, 1920, 1032)));
        Assert.Equal(TaskbarEdge.Left, ScreenWorkAreaHelper.DetectTaskbarEdge(monitor, new Rect(64, 0, 1856, 1080)));
        Assert.Equal(TaskbarEdge.Right, ScreenWorkAreaHelper.DetectTaskbarEdge(monitor, new Rect(0, 0, 1856, 1080)));

        var work = new Rect(0, 0, 1920, 1032);
        var (left, top) = ScreenWorkAreaHelper.ClampToWorkArea(2500, -50, 300, 200, work, margin: 8);
        Assert.Equal(1612, left);
        Assert.Equal(8, top);
    }

    [Fact]
    public void PerformanceMonitorService_GatesGpuAndTempSamplingInTrayOnlyMode()
    {
        var cpuOnlyTray = new OmniGlanceSettings
        {
            EnableOverlay = false,
            EnableTrayIcons = true,
            ShowPerformance = true,
            ShowGpuUsage = true,
            TrayShowCpuUsage = false,
            TrayShowCpuTemp = false,
            TrayShowGpuUsage = false,
            TrayShowGpuTemp = false,
            TrayShowRamUsage = true,
            EnableCpuTempAlert = false,
            EnableGpuTempAlert = false
        };

        Assert.False(PerformanceMonitorService.IsGpuSamplingNeeded(cpuOnlyTray));
        Assert.False(PerformanceMonitorService.IsTempSamplingNeeded(cpuOnlyTray));

        cpuOnlyTray.TrayShowGpuTemp = true;
        Assert.True(PerformanceMonitorService.IsGpuSamplingNeeded(cpuOnlyTray));
        Assert.True(PerformanceMonitorService.IsTempSamplingNeeded(cpuOnlyTray));
    }

    [Fact]
    public void UiAnimationHelper_ReusesTransformGroupAndRespectsDisabledFlag()
    {
        Exception? threadEx = null;
        var t = new Thread(() =>
        {
            try
            {
                var border = new Border { Width = 100, Height = 40 };

                var first = UiAnimationHelper.EnsureTransforms(border);
                var second = UiAnimationHelper.EnsureTransforms(border);
                Assert.Same(first.Scale, second.Scale);
                Assert.Same(first.Rotate, second.Rotate);
                Assert.Same(first.Translate, second.Translate);

                bool? prevOverride = UiAnimationHelper.ForceAnimationsEnabled;
                try
                {
                    UiAnimationHelper.ForceAnimationsEnabled = false;
                    border.Opacity = 0.0;
                    UiAnimationHelper.AnimateEntrance(border, offsetY: 14, fromScale: 0.9, durationMs: 200);
                    Assert.Equal(1.0, border.Opacity);
                    Assert.Equal(0.0, first.Translate.Y);
                    Assert.Equal(1.0, first.Scale.ScaleX);

                    UiAnimationHelper.AnimateRotate(border, -30.0, durationMs: 180);
                    Assert.Equal(-30.0, first.Rotate.Angle);

                    UiAnimationHelper.AnimateHoverLift(border, isHovered: true, liftY: -2.0, hoverScale: 1.07);
                    Assert.Equal(-2.0, first.Translate.Y);
                    Assert.Equal(1.07, first.Scale.ScaleX, 3);

                    UiAnimationHelper.ForceAnimationsEnabled = true;
                    UiAnimationHelper.AnimatePop(border);
                    UiAnimationHelper.AnimateMuteShake(border);
                    UiAnimationHelper.AnimateSlideFade(border, offsetX: 16);
                    Assert.NotNull(UiAnimationHelper.GetCubicEaseOut());
                    Assert.True(UiAnimationHelper.GetCubicEaseOut().IsFrozen);
                }
                finally
                {
                    UiAnimationHelper.ForceAnimationsEnabled = prevOverride;
                }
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
    }

    [Fact]
    public void SystemThemeService_RefreshesWithoutException()
    {
        var svc = SystemThemeService.Instance;
        svc.RefreshFromRegistry();
        _ = svc.IsSystemLightTheme;
        _ = svc.IsAppLightTheme;
    }

    [Fact]
    public void SettingsService_SetModuleEnabled_SkipsDuplicateBroadcastWhenUnchanged()
    {
        var svc = new SettingsService();
        int changedCount = 0;
        const string testModuleId = "__UnitTest_NoDupWrite__";

        svc.SettingsChanged += id =>
        {
            if (id == testModuleId) changedCount++;
        };

        svc.SetModuleEnabled(testModuleId, true);
        int afterFirst = changedCount;
        svc.SetModuleEnabled(testModuleId, true);
        Assert.Equal(afterFirst, changedCount);

        svc.SetModuleEnabled(testModuleId, false);
        Assert.Equal(afterFirst + 1, changedCount);
    }
}
