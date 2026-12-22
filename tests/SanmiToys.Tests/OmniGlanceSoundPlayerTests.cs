using System;
using System.IO;
using System.Text;
using SanmiToys.Modules.OmniGlance.Core;
using SanmiToys.Modules.OmniGlance.Models;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// OmniGlanceSoundPlayer のモダンな2連ソフトグラスベル調警告チャイムの生成および再生テスト
/// </summary>
public class OmniGlanceSoundPlayerTests
{
    [Fact]
    public void ChargingEventsSelectDifferentSoundsFromWarnings()
    {
        var warning = OmniGlanceSoundPlayer.GetNotificationWav(IslandAlertType.LowBattery);
        var start = OmniGlanceSoundPlayer.GetNotificationWav(IslandAlertType.ChargingStarted);
        var complete = OmniGlanceSoundPlayer.GetNotificationWav(IslandAlertType.ChargingCompleted);

        Assert.Same(OmniGlanceSoundPlayer.GetAlertWavBytes(), warning);
        Assert.NotNull(start);
        Assert.NotNull(complete);
        Assert.Equal(44 + 44100 * 450 / 1000 * 2, start.Length);
        Assert.Equal(44 + 44100 * 540 / 1000 * 2, complete.Length);
        Assert.Null(OmniGlanceSoundPlayer.GetNotificationWav(IslandAlertType.ChargingStopped));
    }

    [Fact]
    public void GenerateAlertChimeWav_ProducesValidRiffWaveHeader()
    {
        byte[] wav = OmniGlanceSoundPlayer.GenerateAlertChimeWav(698.46, 90, 35, 215, 0.28);

        Assert.NotNull(wav);
        Assert.True(wav.Length > 44, "WAV data must be larger than the 44-byte standard header");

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
    public void GenerateAlertChimeWav_ContainsTwoSmoothPulsesAndSilentBreathGap()
    {
        const int sampleRate = 44100;
        const int pulse1Ms = 90;
        const int gapMs = 35;
        const int pulse2Ms = 215;

        int pulse1Samples = (sampleRate * pulse1Ms) / 1000;
        int gapSamples = (sampleRate * gapMs) / 1000;
        int pulse2Samples = (sampleRate * pulse2Ms) / 1000;
        int totalExpectedSamples = pulse1Samples + gapSamples + pulse2Samples;

        byte[] wav = OmniGlanceSoundPlayer.GenerateAlertChimeWav(698.46, pulse1Ms, gapMs, pulse2Ms, 0.28);
        Assert.Equal(44 + (totalExpectedSamples * 2), wav.Length);

        short[] samples = new short[totalExpectedSamples];
        for (int i = 0; i < totalExpectedSamples; i++)
        {
            samples[i] = BitConverter.ToInt16(wav, 44 + (i * 2));
        }

        // 先頭・末尾のクリックノイズ防止チェック
        Assert.True(Math.Abs(samples[0]) <= 10, "Pulse 1 must start smoothly near zero");
        Assert.True(Math.Abs(samples[pulse1Samples - 1]) <= 10, "Pulse 1 must fade smoothly to zero before gap");
        Assert.True(Math.Abs(samples[^1]) <= 10, "Pulse 2 must fade smoothly to zero at end");

        // 1打目に十分な可聴エネルギーがあり、クリッピングしないこと
        int peak1 = 0;
        for (int i = 0; i < pulse1Samples; i++)
        {
            int abs = Math.Abs(samples[i]);
            if (abs > peak1) peak1 = abs;
        }
        Assert.True(peak1 > 2000, "Pulse 1 segment must be clearly audible");
        Assert.True(peak1 < 32000, "Pulse 1 segment must not clip");

        // 無音ブレス区間が完全な無音であること
        int gapStart = pulse1Samples;
        for (int i = 0; i < gapSamples; i++)
        {
            Assert.Equal(0, samples[gapStart + i]);
        }

        // 2打目に十分な可聴エネルギーがあり、クリッピングしないこと
        int pulse2Start = pulse1Samples + gapSamples;
        int peak2 = 0;
        for (int i = 0; i < pulse2Samples; i++)
        {
            int abs = Math.Abs(samples[pulse2Start + i]);
            if (abs > peak2) peak2 = abs;
        }
        Assert.True(peak2 > 2000, "Pulse 2 segment must be clearly audible");
        Assert.True(peak2 < 32000, "Pulse 2 segment must not clip");
    }

    [Fact]
    public void PlayAlertSound_ExecutesWithoutException()
    {
        var exception = Record.Exception(() => OmniGlanceSoundPlayer.PlayAlertSound());
        Assert.Null(exception);
    }
}
