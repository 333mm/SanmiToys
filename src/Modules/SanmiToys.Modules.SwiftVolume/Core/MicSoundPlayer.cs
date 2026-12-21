using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace SanmiToys.Modules.SwiftVolume.Core;

/// <summary>
/// マイクのミュート／ミュート解除時の確認通知音を再生する軽量サウンドプレイヤー (winmm PlaySound 使用)。
/// ミュート解除は明るく澄んだ中高音域の3音上昇アルペジオ、ミュートは低く落ち着いた2音下降とすることで、
/// 耳馴染みの良さを保ちながら ON / OFF を一聴で明確に判別できるモダンな UI サウンドを提供する。
/// </summary>
public static class MicSoundPlayer
{
    [DllImport("winmm.dll", SetLastError = true)]
    private static extern bool PlaySound(byte[] ptrToSound, IntPtr hmod, uint fdwSound);

    private const uint SND_ASYNC = 0x0001;
    private const uint SND_NODEFAULT = 0x0002;
    private const uint SND_MEMORY = 0x0004;

    private const int SampleRate = 44100;

    // ミュート時 (Mic OFF): A4 (440.00Hz) -> E4 (329.63Hz) の低く丸い2音下降（短く静かに閉じるフェルト質感・200ms）
    private static readonly byte[] _muteWav = GenerateChimeWav(
        new[] { 440.00, 329.63 },
        noteIntervalMs: 56,
        totalDurationMs: 200,
        volume: 0.30,
        isUnmute: false);

    // ミュート解除時 (Mic ON): D5 (587.33Hz) -> F#5 (739.99Hz) -> A5 (880.00Hz) の明るく開く3音上昇アルペジオ（310ms）
    private static readonly byte[] _unmuteWav = GenerateChimeWav(
        new[] { 587.33, 739.99, 880.00 },
        noteIntervalMs: 46,
        totalDurationMs: 310,
        volume: 0.29,
        isUnmute: true);

    private static long _lastPlayTicks = 0;

    /// <summary>
    /// マイクミュート状態に応じた効果音を再生します。
    /// </summary>
    /// <param name="isMuted">ミュート状態の場合は true、解除状態の場合は false</param>
    public static void PlayMuteStateSound(bool isMuted)
    {
        if (isMuted)
        {
            PlayMuteSound();
        }
        else
        {
            PlayUnmuteSound();
        }
    }

    /// <summary>
    /// ミュート時の低く落ち着いた2音下降サウンドを再生します。
    /// </summary>
    public static void PlayMuteSound()
    {
        PlaySoundInternal(_muteWav);
    }

    /// <summary>
    /// ミュート解除時の明るく開放的な3音上昇アルペジオを再生します。
    /// </summary>
    public static void PlayUnmuteSound()
    {
        PlaySoundInternal(_unmuteWav);
    }

    /// <summary>
    /// ミュート時 WAV バイト配列を取得します（テスト検証用）。
    /// </summary>
    internal static byte[] GetMuteWavBytes() => _muteWav;

    /// <summary>
    /// ミュート解除時 WAV バイト配列を取得します（テスト検証用）。
    /// </summary>
    internal static byte[] GetUnmuteWavBytes() => _unmuteWav;

    private static void PlaySoundInternal(byte[] wavBytes)
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastPlayTicks);
        if (now - last < 100) return; // 100ms以内の連打・二重発音を抑制
        Interlocked.Exchange(ref _lastPlayTicks, now);

        try
        {
            PlaySound(wavBytes, IntPtr.Zero, SND_ASYNC | SND_MEMORY | SND_NODEFAULT);
        }
        catch { }
    }

    /// <summary>
    /// モダンなソフトマリンバ／フェルト調のマルチノートレガート WAV バイト配列を生成します。
    /// 滑らかなコサインアタック、倍音ごとの指数減衰、微細なピッチ収束により耳障りな電子音を排除します。
    /// </summary>
    /// <param name="frequencies">順に鳴らす各音の周波数配列 (Hz)</param>
    /// <param name="noteIntervalMs">各音の開始間隔 (ミリ秒)</param>
    /// <param name="totalDurationMs">全体の再生時間 (ミリ秒)</param>
    /// <param name="volume">基準音量 (0.0〜1.0)</param>
    /// <param name="isUnmute">ミュート解除（明るく開放的）かミュート（低く穏やかに閉じる）か</param>
    /// <returns>生成された WAV 形式のバイト配列 (44.1kHz / 16-bit / Mono PCM)</returns>
    internal static byte[] GenerateChimeWav(
        double[] frequencies,
        int noteIntervalMs,
        int totalDurationMs,
        double volume,
        bool isUnmute)
    {
        int totalSamples = (SampleRate * totalDurationMs) / 1000;
        double[] mixBuffer = new double[totalSamples];

        for (int n = 0; n < frequencies.Length; n++)
        {
            int startSample = (SampleRate * noteIntervalMs * n) / 1000;
            int lengthSamples = Math.Max(0, totalSamples - startSample);
            bool isLast = (n == frequencies.Length - 1);

            if (isUnmute)
            {
                // ON: 軽やかに駆け上がり、最終音に透明感のある心地よい余韻を残す
                double ampScale = n switch
                {
                    0 => 0.78,
                    1 => 0.88,
                    _ => 1.00
                };
                RenderSoftMalletNote(
                    mixBuffer,
                    startSample: startSample,
                    lengthSamples: lengthSamples,
                    baseFreq: frequencies[n],
                    amplitude: volume * ampScale,
                    attackMs: 3.5,
                    fundamentalTauMs: isLast ? 92.0 : 48.0,
                    harmonic2Gain: isLast ? 0.28 : 0.22,
                    harmonic3Gain: isLast ? 0.10 : 0.06,
                    pitchGlideRatio: -0.010);
            }
            else
            {
                // OFF: 低めの中音域で柔らかくダンプし、2音目でスッと閉じて収束する
                // ノートPC内蔵スピーカーでも聞き取りやすいよう第2倍音で温かな芯を補う
                RenderSoftMalletNote(
                    mixBuffer,
                    startSample: startSample,
                    lengthSamples: lengthSamples,
                    baseFreq: frequencies[n],
                    amplitude: volume * (isLast ? 0.90 : 1.00),
                    attackMs: isLast ? 6.5 : 5.5,
                    fundamentalTauMs: isLast ? 42.0 : 38.0,
                    harmonic2Gain: isLast ? 0.18 : 0.16,
                    harmonic3Gain: 0.0,
                    pitchGlideRatio: 0.012);
            }
        }

        // 末尾の滑らかなフェードアウトでクリックノイズを完全防止
        ApplyTailFadeOut(mixBuffer, fadeMs: isUnmute ? 20.0 : 16.0);

        return EncodeMonoPcm16Wav(mixBuffer);
    }

    private static void RenderSoftMalletNote(
        double[] buffer,
        int startSample,
        int lengthSamples,
        double baseFreq,
        double amplitude,
        double attackMs,
        double fundamentalTauMs,
        double harmonic2Gain,
        double harmonic3Gain,
        double pitchGlideRatio)
    {
        if (lengthSamples <= 0 || startSample >= buffer.Length) return;

        double attackSec = attackMs / 1000.0;
        double tau1 = fundamentalTauMs / 1000.0;
        double tau2 = tau1 * 0.42; // 第2倍音は基音より速く減衰（温かみ）
        double tau3 = tau1 * 0.18; // 第3倍音は打鍵直後の輪郭のみ添えて素早く消える
        const double pitchGlideTau = 0.012; // 12msで基音に収束

        double phase = 0.0;
        int endSample = Math.Min(buffer.Length, startSample + lengthSamples);

        for (int idx = startSample; idx < endSample; idx++)
        {
            double t = (idx - startSample) / (double)SampleRate;

            // 滑らかなコサインアタック（クリックノイズゼロ）
            double attackEnv = t < attackSec
                ? 0.5 * (1.0 - Math.Cos(Math.PI * t / attackSec))
                : 1.0;

            // 微細なピッチ収束による有機的なアタック感
            double instFreq = baseFreq * (1.0 + (pitchGlideRatio * Math.Exp(-t / pitchGlideTau)));
            phase += (2.0 * Math.PI * instFreq) / SampleRate;

            double env1 = Math.Exp(-t / tau1);
            double env2 = Math.Exp(-t / tau2);
            double env3 = Math.Exp(-t / tau3);

            double sample =
                (Math.Sin(phase) * env1) +
                (harmonic2Gain * Math.Sin(2.0 * phase) * env2) +
                (harmonic3Gain * Math.Sin(3.0 * phase) * env3);

            buffer[idx] += sample * attackEnv * amplitude;
        }
    }

    private static void ApplyTailFadeOut(double[] buffer, double fadeMs)
    {
        int fadeSamples = Math.Min(buffer.Length, (int)((SampleRate * fadeMs) / 1000.0));
        if (fadeSamples <= 1) return;

        int fadeStart = buffer.Length - fadeSamples;
        for (int i = 0; i < fadeSamples; i++)
        {
            double ratio = i / (double)(fadeSamples - 1);
            double fade = 0.5 * (1.0 + Math.Cos(Math.PI * ratio));
            buffer[fadeStart + i] *= fade;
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
            // ソフトサチュレーションでデジタルクリッピングを完全に防止
            double safe = Math.Tanh(mixBuffer[i]);
            short pcm = (short)Math.Clamp(Math.Round(safe * 32767.0), short.MinValue, short.MaxValue);
            bw.Write(pcm);
        }

        return ms.ToArray();
    }
}
