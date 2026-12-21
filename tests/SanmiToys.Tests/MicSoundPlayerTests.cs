using System;
using System.IO;
using System.Text;
using SanmiToys.Modules.SwiftVolume;
using SanmiToys.Modules.SwiftVolume.Core;
using SanmiToys.Modules.SwiftVolume.Models;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// MicSoundPlayer のマイクミュート（低音2音下降）／ミュート解除（明朗3音上昇）効果音の生成および再生テスト
/// </summary>
public class MicSoundPlayerTests
{
    [Fact]
    public void GenerateChimeWav_ProducesValidRiffWaveHeader()
    {
        byte[] wav = MicSoundPlayer.GenerateChimeWav(new[] { 587.33, 739.99, 880.00 }, 46, 310, 0.29, isUnmute: true);

        Assert.NotNull(wav);
        Assert.True(wav.Length > 44);

        using var ms = new MemoryStream(wav);
        using var br = new BinaryReader(ms);

        Assert.Equal("RIFF", Encoding.ASCII.GetString(br.ReadBytes(4)));
        Assert.Equal(wav.Length - 8, br.ReadInt32());
        Assert.Equal("WAVE", Encoding.ASCII.GetString(br.ReadBytes(4)));
        Assert.Equal("fmt ", Encoding.ASCII.GetString(br.ReadBytes(4)));
        Assert.Equal(16, br.ReadInt32());
        Assert.Equal(1, br.ReadInt16());          // PCM
        Assert.Equal(1, br.ReadInt16());          // Mono
        Assert.Equal(44100, br.ReadInt32());      // SampleRate
        Assert.Equal(44100 * 2, br.ReadInt32());  // ByteRate
        Assert.Equal(2, br.ReadInt16());          // BlockAlign
        Assert.Equal(16, br.ReadInt16());         // BitsPerSample
        Assert.Equal("data", Encoding.ASCII.GetString(br.ReadBytes(4)));
        Assert.Equal(wav.Length - 44, br.ReadInt32());
    }

    [Fact]
    public void BuiltInMuteAndUnmuteSounds_HaveClearContrastAndNoClipping()
    {
        byte[] unmuteWav = MicSoundPlayer.GetUnmuteWavBytes();
        byte[] muteWav = MicSoundPlayer.GetMuteWavBytes();

        Assert.NotNull(unmuteWav);
        Assert.NotNull(muteWav);
        Assert.NotEqual(unmuteWav, muteWav);

        // Unmute (310ms 3音上昇) は Mute (200ms 2音下降) より明確に長く開放的
        Assert.True(unmuteWav.Length > muteWav.Length + 8000,
            "Unmute 3-note arpeggio should be distinctly longer than compact 2-note mute sound");

        // ゼロ交差率（おおよその主周波数帯域）で Unmute が Mute より明確に高い音域であることを検証
        double unmuteZcr = MeasureZeroCrossingRate(unmuteWav);
        double muteZcr = MeasureZeroCrossingRate(muteWav);
        Assert.True(unmuteZcr > muteZcr * 1.4,
            $"Unmute register (ZCR={unmuteZcr:F1}) should be clearly higher than Mute register (ZCR={muteZcr:F1})");

        VerifySmoothAndAudible(unmuteWav, "Unmute");
        VerifySmoothAndAudible(muteWav, "Mute");
    }

    [Fact]
    public void PlayMuteSounds_ExecuteWithoutException()
    {
        Assert.Null(Record.Exception(() => MicSoundPlayer.PlayMuteSound()));
        Assert.Null(Record.Exception(() => MicSoundPlayer.PlayUnmuteSound()));
        Assert.Null(Record.Exception(() => MicSoundPlayer.PlayMuteStateSound(true)));
        Assert.Null(Record.Exception(() => MicSoundPlayer.PlayMuteStateSound(false)));
    }

    [Fact]
    public void ShouldSuppressDuplicateMicMuteNotification_BlocksSameStateWithinWindow_AllowsStateChanges()
    {
        int lastState = -1;
        long lastTicks = 0;

        // 1回目: ミュート通知 -> 許可
        Assert.False(SwiftVolumeModule.ShouldSuppressDuplicateMicMuteNotification(true, 1000, ref lastState, ref lastTicks));

        // 300ms後 / 1000ms後にポーリング等で同じミュート状態が再通知されても抑止（二重SE防止）
        Assert.True(SwiftVolumeModule.ShouldSuppressDuplicateMicMuteNotification(true, 1300, ref lastState, ref lastTicks));
        Assert.True(SwiftVolumeModule.ShouldSuppressDuplicateMicMuteNotification(true, 2000, ref lastState, ref lastTicks));

        // 1200ms時点で状態がミュート解除(false)へ反転 -> 抑止せず即許可
        Assert.False(SwiftVolumeModule.ShouldSuppressDuplicateMicMuteNotification(false, 2200, ref lastState, ref lastTicks));

        // ミュート解除の重複通知も抑止
        Assert.True(SwiftVolumeModule.ShouldSuppressDuplicateMicMuteNotification(false, 2800, ref lastState, ref lastTicks));

        // 抑止ウィンドウ(1500ms)経過後は再通知を許可
        Assert.False(SwiftVolumeModule.ShouldSuppressDuplicateMicMuteNotification(false, 4000, ref lastState, ref lastTicks));
    }

    [Fact]
    public void TrayManager_SyncExplicitMicMuteState_PreventsSubsequentPollFromFiringDuplicateCallback()
    {
        var settings = new SwiftVolumeSettings { ShowMicTrayIcon = false };
        int callbackCount = 0;
        var tray = new SwiftVolumeTrayManager(
            () => settings,
            () => { },
            onMicMuteChanged: _ => callbackCount++);

        // UIから直接マイクミュート操作 -> 明示同期
        tray.SyncExplicitMicMuteState(true);

        // 直後にバックグラウンドポーリングが同じ状態または遅延した変化を通知してもコールバックは発火しない
        tray.UpdateMicIcon(explicitMuted: true, explicitActive: false, force: false);
        tray.UpdateMicIcon(explicitMuted: false, explicitActive: false, force: false);
        tray.UpdateMicIcon(explicitMuted: true, explicitActive: false, force: false);

        Assert.Equal(0, callbackCount);
    }

    private static double MeasureZeroCrossingRate(byte[] wav)
    {
        int sampleCount = (wav.Length - 44) / 2;
        int crossings = 0;
        short prev = BitConverter.ToInt16(wav, 44);
        for (int i = 1; i < sampleCount; i++)
        {
            short cur = BitConverter.ToInt16(wav, 44 + (i * 2));
            if ((prev < 0 && cur >= 0) || (prev >= 0 && cur < 0))
            {
                crossings++;
            }
            prev = cur;
        }
        return crossings / (sampleCount / 44100.0);
    }

    private static void VerifySmoothAndAudible(byte[] wav, string label)
    {
        int sampleCount = (wav.Length - 44) / 2;
        Assert.True(sampleCount > 4410, $"{label} sound should be at least 100ms for pleasant decay");

        short first = BitConverter.ToInt16(wav, 44);
        short last = BitConverter.ToInt16(wav, wav.Length - 2);
        Assert.True(Math.Abs(first) <= 10, $"{label} sound must start smoothly near zero to avoid click noise");
        Assert.True(Math.Abs(last) <= 10, $"{label} sound must fade out smoothly near zero to avoid click noise");

        int maxAbs = 0;
        for (int i = 0; i < sampleCount; i++)
        {
            int abs = Math.Abs(BitConverter.ToInt16(wav, 44 + (i * 2)));
            if (abs > maxAbs) maxAbs = abs;
        }

        Assert.True(maxAbs > 2000, $"{label} sound must be clearly audible");
        Assert.True(maxAbs < 32000, $"{label} sound must not clip");
    }
}
