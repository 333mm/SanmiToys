using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SanmiToys.Modules.OmniGlance.Models;
using SanmiToys.Modules.OmniGlance.Services;
using SanmiToys.Modules.OmniGlance.Services.BatteryProviders;
using SanmiToys.Modules.SwiftVolume.Core;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// デバイス切断・接続時のタスクトレイ表示フリーズ防止および SwiftVolume 音量適用検証の単体テスト
/// </summary>
public class DeviceChangeStabilityTests
{
    private sealed class HungBatteryProvider : IBatteryProvider
    {
        public string ProviderName => "HungTestProvider";

        public async Task<List<DeviceBatteryInfo>> GetDevicesAsync(OmniGlanceSettings settings)
        {
            await Task.Delay(Timeout.Infinite);
            return new List<DeviceBatteryInfo>();
        }
    }

    private sealed class HealthyBatteryProvider : IBatteryProvider
    {
        public string ProviderName => "HealthyTestProvider";

        public Task<List<DeviceBatteryInfo>> GetDevicesAsync(OmniGlanceSettings settings)
        {
            return Task.FromResult(new List<DeviceBatteryInfo>
            {
                new DeviceBatteryInfo
                {
                    Id = "TEST_MOUSE_1",
                    Name = "Test Wireless Mouse",
                    Category = DeviceCategory.Mouse,
                    BatteryLevel = 75,
                    IsConnected = true
                }
            });
        }
    }

    [Theory]
    [InlineData(0.50f, 0.50f, true)]
    [InlineData(0.51f, 0.50f, true)]
    [InlineData(0.48f, 0.50f, true)]
    [InlineData(0.20f, 0.80f, false)] // 古いCOMプロキシへのサイレント書き込み失敗を検知
    [InlineData(0.00f, 0.50f, false)]
    public void AudioDeviceHelper_IsVolumeApplied_DetectsSilentWriteFailure(float actualScalar, float expectedScalar, bool expectedApplied)
    {
        bool applied = AudioDeviceHelper.IsVolumeApplied(actualScalar, expectedScalar);
        Assert.Equal(expectedApplied, applied);
    }

    [Fact]
    public async Task BatteryMonitorService_ScanProviderWithTimeoutAsync_ReturnsEmptyWhenProviderHangs()
    {
        var provider = new HungBatteryProvider();
        var settings = new OmniGlanceSettings();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await BatteryMonitorService.ScanProviderWithTimeoutAsync(provider, settings, timeoutMs: 120);
        sw.Stop();

        Assert.Empty(result);
        Assert.True(sw.ElapsedMilliseconds < 1500, $"タイムアウト待機が長すぎます: {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task BatteryMonitorService_ScanProviderWithTimeoutAsync_ReturnsDevicesWhenHealthy()
    {
        var provider = new HealthyBatteryProvider();
        var settings = new OmniGlanceSettings();

        var result = await BatteryMonitorService.ScanProviderWithTimeoutAsync(provider, settings, timeoutMs: 1000);

        Assert.Single(result);
        Assert.Equal("TEST_MOUSE_1", result[0].Id);
        Assert.Equal(75, result[0].BatteryLevel);
    }

    [Fact]
    public void OmniTrayIconManager_RecoversFromTransientAddAndModifyFailures()
    {
        Exception? threadEx = null;
        int addAttempts = 0;
        int modifyAttempts = 0;
        bool failAdds = true;
        bool failNextModify = false;

        var t = new Thread(() =>
        {
            try
            {
                var settings = new OmniGlanceSettings
                {
                    EnableTrayIcons = true,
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
                using var manager = new OmniTrayIconManager(
                    () => settings,
                    _ => { },
                    perf,
                    bat)
                {
                    RunOnCurrentThreadForTest = true
                };

                manager.ShellNotifyOverride = (msg, _) =>
                {
                    const uint NIM_ADD = 0x00000000;
                    const uint NIM_MODIFY = 0x00000001;
                    if (msg == NIM_ADD)
                    {
                        addAttempts++;
                        return !failAdds;
                    }
                    if (msg == NIM_MODIFY)
                    {
                        modifyAttempts++;
                        if (failNextModify)
                        {
                            failNextModify = false;
                            return false;
                        }
                        return true;
                    }
                    return true;
                };

                // 1. デバイス変更直後の Explorer ビジーを模擬し、初回 NIM_ADD をすべて失敗させる
                manager.Start();
                Assert.True(addAttempts >= 2);
                Assert.Equal(0, modifyAttempts);

                // 2. Explorer 復旧後、次回 UpdateAllIcons で未登録スロットが自動リトライ登録＆更新されること
                failAdds = false;
                int addBeforeRetry = addAttempts;
                manager.UpdateAllIcons();
                Assert.True(addAttempts > addBeforeRetry, "NIM_ADD の自動リトライが実行されませんでした");
                Assert.True(modifyAttempts >= 2, "復旧後のアイコン描画更新 (NIM_MODIFY) が実行されませんでした");

                // 3. NIM_MODIFY が一時失敗した場合に NIM_ADD で自己修復すること
                perf.PerformanceInfo.CpuUsage = 42;
                failNextModify = true;
                int addBeforeSelfHeal = addAttempts;
                manager.UpdateAllIcons();
                Assert.True(addAttempts > addBeforeSelfHeal, "NIM_MODIFY 失敗時の NIM_ADD 自己修復が実行されませんでした");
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
}
