using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using SanmiToys.Modules.OmniGlance.Models;

namespace SanmiToys.Modules.OmniGlance.Core;

/// <summary>
/// OmniGlance の警告音と充電通知音を再生します。
/// 耳障りな電子ビープではなく、澄んだソフトグラスベル調の2連アテンションチャイムをインメモリ WAV 合成で再生する。
/// 明確な無音ブレスを挟む2連パルス構造により、マイクミュート音との混同を防ぎつつ直感的な注意喚起を実現する。
/// </summary>
public static class OmniGlanceSoundPlayer
{
    [DllImport("winmm.dll", SetLastError = true)]
    private static extern bool PlaySound(IntPtr ptrToSound, IntPtr hmod, uint fdwSound);

    private const uint SND_ASYNC = 0x0001;
    private const uint SND_NODEFAULT = 0x0002;
    private const uint SND_MEMORY = 0x0004;

    private const int SampleRate = 44100;

    // 警告用2連ソフトグラスチャイム (F5 698.46Hz 基調 + 繊細な完全5度クリスタル倍音, 1打目 90ms, 無音ブレス 35ms, 2打目 215ms)
    private static readonly byte[] _alertChimeWav = GenerateAlertChimeWav(698.46, 90, 35, 215, 0.28);
    private static readonly byte[] _chargingStartedWav = GenerateChargingWav((0, 69, 230), (120, 76, 330));
    private static readonly byte[] _chargingCompletedWav = GenerateChargingWav((0, 72, 450), (35, 76, 420), (70, 79, 470));

    private static long _lastPlayTicks = 0;

    /// <summary>
    /// 警告表示時の効果音（モダンな2連ソフトチャイム）を再生します。
    /// </summary>
    public static void PlayAlertSound() => PlayWav(_alertChimeWav);

    internal static void PlayNotificationSound(IslandAlertType type)
    {
        if (GetNotificationWav(type) is { } wav) PlayWav(wav);
    }

    internal static byte[]? GetNotificationWav(IslandAlertType type) => type switch
    {
        IslandAlertType.ChargingStarted => _chargingStartedWav,
        IslandAlertType.ChargingCompleted => _chargingCompletedWav,
        IslandAlertType.ChargingStopped => null,
        _ => _alertChimeWav
    };

    private static void PlayWav(byte[] wav)
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastPlayTicks);
        if (now - last < 200) return; // 200ms以内の連打・二重発音を抑制
        Interlocked.Exchange(ref _lastPlayTicks, now);

        try
        {
            PlaySound(Marshal.UnsafeAddrOfPinnedArrayElement(wav, 0), IntPtr.Zero, SND_ASYNC | SND_MEMORY | SND_NODEFAULT);
        }
        catch { }
    }

    /// <summary>
    /// 警告通知 WAV バイト配列を取得します（テスト検証用）。
    /// </summary>
    internal static byte[] GetAlertWavBytes() => _alertChimeWav;

    // 試聴 B のベル。開始は A4 → E5、満充電は C5–E5–G5。
    private static byte[] GenerateChargingWav(params (int OnsetMs, int Midi, int DurationMs)[] notes)
    {
        var buffer = new double[SampleRate * (notes[^1].OnsetMs + notes[^1].DurationMs) / 1000];
        foreach (var (onset, midi, duration) in notes)
        {
            int start = SampleRate * onset / 1000;
            int length = SampleRate * duration / 1000;
            double seconds = duration / 1000.0;
            double angularFrequency = 2 * Math.PI * 440 * Math.Pow(2, (midi - 69) / 12.0);

            for (int i = 0; i < length; i++)
            {
                double time = i / (double)SampleRate;
                double attack = 0.5 - 0.5 * Math.Cos(Math.PI * Math.Min(1, time / 0.003));
                double release = 0.5 - 0.5 * Math.Cos(Math.PI * Math.Min(1, (seconds - time) / 0.035));
                double phase = angularFrequency * time;
                double body = Math.Sin(phase) * Math.Exp(-time / (seconds * 0.37));
                double overtones = (0.32 * Math.Sin(2.01 * phase) + 0.12 * Math.Sin(2.76 * phase))
                    * Math.Exp(-time / (seconds * 0.15));
                buffer[start + i] += 0.105 * (body + overtones) * attack * release;
            }
        }
        return EncodeMonoPcm16Wav(buffer);
    }

    /// <summary>
    /// モダンな2連ソフトグラスベル調チャイムの WAV バイト配列を生成します。
    /// 1打目（軽快な注意ノック）→ 明確な無音ブレス → 2打目（澄んだ余韻の着地）の構成により、
    /// 耳に刺さらず、かつ一聴で警告通知と分かる明瞭なサウンドを実現します。
    /// </summary>
    /// <param name="baseFreq">基音周波数 (Hz)</param>
    /// <param name="pulse1Ms">1打目の再生時間 (ミリ秒)</param>
    /// <param name="gapMs">1打目と2打目の間の無音ブレス時間 (ミリ秒)</param>
    /// <param name="pulse2Ms">2打目の再生時間 (ミリ秒)</param>
    /// <param name="volume">基準音量 (0.0〜1.0)</param>
    /// <returns>生成された WAV 形式のバイト配列 (44.1kHz / 16-bit / Mono PCM)</returns>
    internal static byte[] GenerateAlertChimeWav(
        double baseFreq,
        int pulse1Ms,
        int gapMs,
        int pulse2Ms,
        double volume)
    {
        int pulse1Samples = (SampleRate * pulse1Ms) / 1000;
        int gapSamples = (SampleRate * gapMs) / 1000;
        int pulse2Samples = (SampleRate * pulse2Ms) / 1000;
        int totalSamples = pulse1Samples + gapSamples + pulse2Samples;

        double[] mixBuffer = new double[totalSamples];

        // 1打目: 歯切れよく澄んだソフトチャイム（末尾を滑らかにゼロ収束して明確なブレスを作る）
        RenderGlassChimePulse(
            mixBuffer,
            startSample: 0,
            lengthSamples: pulse1Samples,
            baseFreq: baseFreq,
            amplitude: volume * 0.90,
            attackMs: 3.5,
            fundamentalTauMs: 24.0,
            tailFadeMs: 14.0);

        // gapSamples 区間は初期値 0.0 のまま完全無音（2連アラートとしての明瞭な区切り）

        // 2打目: 少し豊かな余韻を持たせた澄んだソフトチャイム
        int pulse2Start = pulse1Samples + gapSamples;
        RenderGlassChimePulse(
            mixBuffer,
            startSample: pulse2Start,
            lengthSamples: pulse2Samples,
            baseFreq: baseFreq,
            amplitude: volume,
            attackMs: 3.5,
            fundamentalTauMs: 58.0,
            tailFadeMs: 22.0);

        return EncodeMonoPcm16Wav(mixBuffer);
    }

    private static void RenderGlassChimePulse(
        double[] buffer,
        int startSample,
        int lengthSamples,
        double baseFreq,
        double amplitude,
        double attackMs,
        double fundamentalTauMs,
        double tailFadeMs)
    {
        if (lengthSamples <= 0 || startSample >= buffer.Length) return;

        double attackSec = attackMs / 1000.0;
        double tauFundamental = fundamentalTauMs / 1000.0;
        double tauFifth = tauFundamental * 0.55;      // 完全5度 (1.5x) の繊細な透明感レイヤー
        double tauOctave = tauFundamental * 0.35;     // 第2倍音 (2.0x) の柔らかな煌めき
        double tauBellShimmer = tauFundamental * 0.14; // ベル打鍵の極短アクセント (2.756x)

        int fadeSamples = Math.Min(lengthSamples, (int)((SampleRate * tailFadeMs) / 1000.0));
        int fadeStartOffset = lengthSamples - fadeSamples;

        int endSample = Math.Min(buffer.Length, startSample + lengthSamples);
        for (int idx = startSample; idx < endSample; idx++)
        {
            int local = idx - startSample;
            double t = local / (double)SampleRate;

            // 滑らかなコサインアタック
            double attackEnv = t < attackSec
                ? 0.5 * (1.0 - Math.Cos(Math.PI * t / attackSec))
                : 1.0;

            // 末尾の滑らかなコサインフェードアウト（完全ゼロ収束）
            double tailEnv = 1.0;
            if (fadeSamples > 1 && local >= fadeStartOffset)
            {
                double ratio = (local - fadeStartOffset) / (double)(fadeSamples - 1);
                tailEnv = 0.5 * (1.0 + Math.Cos(Math.PI * ratio));
            }

            double w = 2.0 * Math.PI * baseFreq * t;

            // 基音 + 繊細な完全5度ハーモニー + 速減衰するクリスタルベル倍音
            double sample =
                (1.00 * Math.Sin(w) * Math.Exp(-t / tauFundamental)) +
                (0.18 * Math.Sin(1.5 * w) * Math.Exp(-t / tauFifth)) +
                (0.14 * Math.Sin(2.0 * w) * Math.Exp(-t / tauOctave)) +
                (0.04 * Math.Sin(2.756 * w) * Math.Exp(-t / tauBellShimmer));

            buffer[idx] += sample * attackEnv * tailEnv * amplitude;
        }
    }

    private static byte[] EncodeMonoPcm16Wav(double[] mixBuffer)
    {
        int totalSamples = mixBuffer.Length;
        using var ms = new MemoryStream(44 + (totalSamples * 2));
        using var bw = new BinaryWriter(ms);

        bw.Write(new[] { 'R', 'I', 'F', 'F' });
        bw.Write(36 + (totalSamples * 2));
        bw.Write(new[] { 'W', 'A', 'V', 'E' });
        bw.Write(new[] { 'f', 'm', 't', ' ' });
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // Mono
        bw.Write(SampleRate);
        bw.Write(SampleRate * 2);
        bw.Write((short)2); // BlockAlign
        bw.Write((short)16); // BitsPerSample
        bw.Write(new[] { 'd', 'a', 't', 'a' });
        bw.Write(totalSamples * 2);

        for (int i = 0; i < totalSamples; i++)
        {
            double safe = Math.Tanh(mixBuffer[i]);
            short pcm = (short)Math.Clamp(Math.Round(safe * 32767.0), short.MinValue, short.MaxValue);
            bw.Write(pcm);
        }

        // PlaySound が非同期再生中も参照するため、固定した配列を使う。
        var wav = GC.AllocateUninitializedArray<byte>((int)ms.Length, pinned: true);
        ms.GetBuffer().AsSpan(0, wav.Length).CopyTo(wav);
        return wav;
    }
}
