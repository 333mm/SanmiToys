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

        // 初期状態はプリバッファ待機中 (48kHz * 6ms = 288 frames)
        Assert.True(provider.IsPrebuffering);
        Assert.Equal(288, provider.PrebufferTargetFrames);
        Assert.Equal(1152, provider.MaxLatencyFrames); // 24ms ハードキャップ

        int frameBytes = 8; // 32bit float * 2ch
        int halfCushionFrames = 160; // < 288 frames
        byte[] inputChunk = new byte[halfCushionFrames * frameBytes];
        for (int i = 0; i < halfCushionFrames; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(inputChunk.AsSpan(i * 8), 0.5f);
            BinaryPrimitives.WriteSingleLittleEndian(inputChunk.AsSpan(i * 8 + 4), 0.5f);
        }

        // 1. プリバッファ目標未満のデータを投入
        provider.AddRecordedBytes(inputChunk, 0, inputChunk.Length);
        Assert.True(provider.IsPrebuffering);
        Assert.Equal(160, provider.AvailableFrames);
        Assert.True(provider.CurrentPeakLevel >= 0.49f);

        // 2. プリバッファ完了前に Read が呼ばれても、蓄積中の 160 フレームは消費されず保持される
        byte[] outBuf = new byte[120 * frameBytes];
        int bytesRead = provider.Read(outBuf, 0, outBuf.Length);
        Assert.Equal(outBuf.Length, bytesRead);
        Assert.Equal(160, provider.AvailableFrames);
        Assert.True(provider.IsPrebuffering);

        // 3. 追加で 200 フレーム投入（合計 360 >= 288）するとプリバッファ完了となり再生開始
        byte[] secondChunk = new byte[200 * frameBytes];
        for (int i = 0; i < 200; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(secondChunk.AsSpan(i * 8), 0.5f);
            BinaryPrimitives.WriteSingleLittleEndian(secondChunk.AsSpan(i * 8 + 4), 0.5f);
        }
        provider.AddRecordedBytes(secondChunk, 0, secondChunk.Length);
        Assert.False(provider.IsPrebuffering);
        Assert.Equal(360, provider.AvailableFrames);

        // 4. 通常再生で 120 フレーム読み出すと、残りの 240 フレーム（5ms）が安全クッションとして残る
        provider.Read(outBuf, 0, outBuf.Length);
        Assert.False(provider.IsPrebuffering);
        Assert.Equal(240, provider.AvailableFrames);

        // 5. 万一の大規模遅延で全フレームを超える読み出し（アンダーラン）が起きた場合、再びプリバッファ待機に戻る
        byte[] hugeOutBuf = new byte[600 * frameBytes];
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

        // 1. 発話中データ 800 フレーム（約 16.7ms: ソフト閾値 14ms 超・ハード上限 24ms 未満）を投入
        byte[] speechChunk = new byte[800 * frameBytes];
        for (int i = 0; i < 800; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(speechChunk.AsSpan(i * 8), 0.35f);
            BinaryPrimitives.WriteSingleLittleEndian(speechChunk.AsSpan(i * 8 + 4), 0.35f);
        }
        provider.AddRecordedBytes(speechChunk, 0, speechChunk.Length);
        Assert.False(provider.IsPrebuffering);
        // 発話中なので 14ms 超でも切られずそのまま保持される（ブツ切れ防止）
        Assert.Equal(800, provider.AvailableFrames);

        // 2. 無音チャンク（息継ぎ）が来ると、ソフト収束が発動し 8ms (384 frames) へ静かに短縮される
        byte[] silentChunk = new byte[48 * frameBytes]; // 全 0
        provider.AddRecordedBytes(silentChunk, 0, silentChunk.Length);
        Assert.Equal(384, provider.AvailableFrames);

        // 3. 発話中でもハード上限 24ms (1152 frames) を超える蓄積は即 10ms (480 frames) へ強制収束される
        byte[] burstSpeech = new byte[900 * frameBytes];
        for (int i = 0; i < 900; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(burstSpeech.AsSpan(i * 8), 0.4f);
            BinaryPrimitives.WriteSingleLittleEndian(burstSpeech.AsSpan(i * 8 + 4), 0.4f);
        }
        provider.AddRecordedBytes(burstSpeech, 0, burstSpeech.Length);
        Assert.Equal(480, provider.AvailableFrames);
    }
}
