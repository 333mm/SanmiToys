using System;
using SanmiToys.Modules.OmniGlance.Core;
using SanmiToys.Modules.SwiftVolume.Core;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// OmniGlanceの警告チャイムとSwiftVolumeのマイク効果音の差別化検証テスト
/// </summary>
public class SoundComparisonTests
{
    [Fact]
    public void OmniGlanceAndSwiftVolumeSounds_AreAcousticallyDistinct()
    {
        byte[] omniAlert = OmniGlanceSoundPlayer.GetAlertWavBytes();
        byte[] micMute = MicSoundPlayer.GetMuteWavBytes();
        byte[] micUnmute = MicSoundPlayer.GetUnmuteWavBytes();

        // 再生時間・構造が異なるためサイズも明確に異なる
        Assert.NotEqual(omniAlert.Length, micMute.Length);
        Assert.NotEqual(omniAlert.Length, micUnmute.Length);
        Assert.NotEqual(micMute.Length, micUnmute.Length);

        const int sampleRate = 44100;

        // OmniGlance 警告音は 90ms〜125ms に明確な無音ブレス（2連パルス構造）を持つ
        int pulse1Samples = (sampleRate * 90) / 1000;
        int gapSamples = (sampleRate * 35) / 1000;
        for (int i = 0; i < gapSamples; i++)
        {
            short omniSample = BitConverter.ToInt16(omniAlert, 44 + ((pulse1Samples + i) * 2));
            Assert.Equal(0, omniSample);
        }

        // SwiftVolume マイク音は各音の接続点でも無音にならず滑らかにレガート接続する
        AssertHasContinuousEnergyAround(micMute, (sampleRate * 56) / 1000, "Mic mute");
        AssertHasContinuousEnergyAround(micUnmute, (sampleRate * 46) / 1000, "Mic unmute");
        AssertHasContinuousEnergyAround(micUnmute, (sampleRate * 92) / 1000, "Mic unmute note 3");
    }

    private static void AssertHasContinuousEnergyAround(byte[] wav, int centerSample, string label)
    {
        bool hasEnergy = false;
        for (int offset = -80; offset < 80; offset++)
        {
            int idx = centerSample + offset;
            if (idx >= 0 && 44 + (idx * 2) + 1 < wav.Length)
            {
                short sample = BitConverter.ToInt16(wav, 44 + (idx * 2));
                if (Math.Abs(sample) > 100)
                {
                    hasEnergy = true;
                    break;
                }
            }
        }
        Assert.True(hasEnergy, $"{label} sound should be a continuous legato transition without a silent gap");
    }
}
