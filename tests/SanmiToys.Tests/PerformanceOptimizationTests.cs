using System;
using System.Buffers.Binary;
using NAudio.Wave;
using SanmiToys.Core.Helpers;
using SanmiToys.Core.Services;
using SanmiToys.Modules.FocusDimmer.Models;
using SanmiToys.Modules.SwiftVolume.Core;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// アイドル負荷削減・アプリ軽量化（案A・案D）およびマイクモニタリング途切れ防止に関する単体テスト。
/// </summary>
public class PerformanceOptimizationTests
{
    [Theory]
    [InlineData(0f, 0.8f)]
    [InlineData(1f, 0.2f)]
    public void SwiftVolume_MeterResponseDependsOnElapsedTimeRatherThanFrameCount(float start, float target)
    {
        var frame = new MeterEnvelope(1000f / 60f);
        float level = start;
        for (int i = 0; i < 6; i++)
        {
            float next = frame.Advance(level, target);
            Assert.InRange(next, Math.Min(level, target), Math.Max(level, target));
            level = next;
        }

        Assert.Equal(new MeterEnvelope(100f).Advance(start, target), level, 5);
    }

    [Fact]
    public void SwiftVolume_MeterSettlesAtConstantLevelAndReachesZeroInSilence()
    {
        var frame = new MeterEnvelope(1000f / 60f);
        float target = MeterEnvelope.Target(0.4f);
        float level = 0f;
        for (int i = 0; i < 30; i++) level = frame.Advance(level, target);
        Assert.Equal(target, level);
        Assert.Equal(target, frame.Advance(level, target));

        for (int i = 0; i < 60; i++) level = frame.Advance(level, 0f);
        Assert.Equal(0f, level);
        Assert.Equal(0f, MeterEnvelope.Target(float.NaN));
        Assert.Equal(1f, MeterEnvelope.Target(1f));
    }

    [Fact]
    public void GlobalMouseHookService_RegisterAndUnregister_Succeeds()
    {
        var hookService = GlobalMouseHookService.Instance;
        bool called = false;
        bool Handler(int msg, NativeMethods.POINT pt, uint data)
        {
            called = true;
            return false;
        }

        // 登録
        hookService.RegisterHandler(Handler);

        // 重複登録してもエラーにならない
        hookService.RegisterHandler(Handler);

        // 解除
        hookService.UnregisterHandler(Handler);

        // 未登録のハンドラーを解除しても安全
        hookService.UnregisterHandler(Handler);

        Assert.False(called);
    }

    [Fact]
    public void GlobalMouseHookService_RegisterNullHandler_ThrowsArgumentNullException()
    {
        var hookService = GlobalMouseHookService.Instance;
        Assert.Throws<ArgumentNullException>(() => hookService.RegisterHandler(null!));
    }

    [Fact]
    public void MemoryTrimHelper_TrimWorkingSet_DoesNotThrow()
    {
        // メモリトリムが例外なく安全に完了することを確認
        var exception = Record.Exception(() =>
        {
            MemoryTrimHelper.TrimWorkingSet();
        });

        Assert.Null(exception);
    }

    [Fact]
    public void MemoryTrimHelper_WhenRealtimeAudioActive_SkipsTrimSafely()
    {
        bool prev = MemoryTrimHelper.IsRealtimeAudioActive;
        try
        {
            MemoryTrimHelper.IsRealtimeAudioActive = true;
            Assert.True(MemoryTrimHelper.IsRealtimeAudioActive);

            var exception = Record.Exception(() =>
            {
                MemoryTrimHelper.TrimWorkingSet();
                MemoryTrimHelper.TrimWorkingSetDelayed(10);
            });
            Assert.Null(exception);
        }
        finally
        {
            MemoryTrimHelper.IsRealtimeAudioActive = prev;
        }
    }

    [Fact]
    public void MemoryTrimHelper_TrimWorkingSetDelayed_DoesNotThrow()
    {
        // 非同期遅延トリムの呼び出しが安全に行えることを確認
        var exception = Record.Exception(() =>
        {
            MemoryTrimHelper.TrimWorkingSetDelayed(50);
        });

        Assert.Null(exception);
    }

    [Fact]
    public void FocusDimmerSettings_DefaultValues_AreConsistent()
    {
        var settings = new FocusDimmerSettings();
        Assert.NotNull(settings.Profiles);
        Assert.True(settings.AreMonitorsLinked);
    }

    [Fact]
    public void LowLatencyMonitorWaveProvider_Prebuffering_PreventsPrematureDrainAndStarvationCascade()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        var provider = new LowLatencyMonitorWaveProvider(format, format);

        Assert.True(provider.IsPrebuffering);
        Assert.Equal(960, provider.PrebufferTargetFrames);

        int frameBytes = 8; // 32bit float * 2ch
        int halfCushionFrames = 800;
        byte[] inputChunk = new byte[halfCushionFrames * frameBytes];
        for (int i = 0; i < halfCushionFrames; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(inputChunk.AsSpan(i * 8), 0.5f);
            BinaryPrimitives.WriteSingleLittleEndian(inputChunk.AsSpan(i * 8 + 4), 0.5f);
        }

        // 1. プリバッファ目標未満のデータを投入
        provider.AddRecordedBytes(inputChunk, 0, inputChunk.Length);
        Assert.True(provider.IsPrebuffering);
        Assert.Equal(800, provider.AvailableFrames);
        Assert.True(provider.CurrentPeakLevel >= 0.49f);

        // 20ms の再生要求に対して、再生1回分と予備が揃うまでデータを消費しない。
        byte[] outBuf = new byte[960 * frameBytes];
        int bytesRead = provider.Read(outBuf, 0, outBuf.Length);
        Assert.Equal(outBuf.Length, bytesRead);
        Assert.Equal(800, provider.AvailableFrames);
        Assert.True(provider.IsPrebuffering);

        byte[] secondChunk = new byte[200 * frameBytes];
        for (int i = 0; i < 200; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(secondChunk.AsSpan(i * 8), 0.5f);
            BinaryPrimitives.WriteSingleLittleEndian(secondChunk.AsSpan(i * 8 + 4), 0.5f);
        }
        provider.AddRecordedBytes(secondChunk, 0, secondChunk.Length);
        provider.Read(outBuf, 0, outBuf.Length);
        Assert.True(provider.IsPrebuffering);
        Assert.Equal(1000, provider.AvailableFrames);

        provider.AddRecordedBytes(inputChunk, 0, inputChunk.Length);
        provider.Read(outBuf, 0, outBuf.Length);
        Assert.False(provider.IsPrebuffering);
        Assert.Equal(840, provider.AvailableFrames);

        // 5. 万一の大規模遅延で全フレームを超える読み出し（アンダーラン）が起きた場合、再びプリバッファ待機に戻る
        byte[] hugeOutBuf = new byte[1000 * frameBytes];
        provider.Read(hugeOutBuf, 0, hugeOutBuf.Length);
        Assert.Equal(0, provider.AvailableFrames);
        Assert.True(provider.IsPrebuffering);
    }

    [Fact]
    public void LowLatencyMonitorWaveProvider_LatencyCaps_TrimDriftInSilenceAndHardCapSpeech()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        var provider = new LowLatencyMonitorWaveProvider(format, format);
        int frameBytes = 8;

        // 発話中はソフト閾値で音声を捨てない。
        byte[] speechChunk = new byte[1900 * frameBytes];
        for (int i = 0; i < 1900; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(speechChunk.AsSpan(i * 8), 0.35f);
            BinaryPrimitives.WriteSingleLittleEndian(speechChunk.AsSpan(i * 8 + 4), 0.35f);
        }
        provider.AddRecordedBytes(speechChunk, 0, speechChunk.Length);
        byte[] playback = new byte[120 * frameBytes];
        provider.Read(playback, 0, playback.Length);
        Assert.False(provider.IsPrebuffering);
        Assert.Equal(1780, provider.AvailableFrames);

        byte[] silentChunk = new byte[48 * frameBytes]; // 全 0
        provider.AddRecordedBytes(silentChunk, 0, silentChunk.Length);
        Assert.Equal(1152, provider.AvailableFrames);

        provider.AddRecordedBytes(speechChunk, 0, speechChunk.Length);
        Assert.Equal(1536, provider.AvailableFrames);
    }
}
