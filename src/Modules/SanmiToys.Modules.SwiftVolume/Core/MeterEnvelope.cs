namespace SanmiToys.Modules.SwiftVolume.Core;

internal readonly struct MeterEnvelope
{
    private readonly float _attack;
    private readonly float _release;

    public MeterEnvelope(float elapsedMs)
    {
        // 係数はフレームごとに一度だけ計算し、すべてのメーターで共有する。
        _attack = 1f - MathF.Exp(-elapsedMs / 32f);
        _release = 1f - MathF.Exp(-elapsedMs / 140f);
    }

    public static float Target(float rawPeak)
    {
        if (!float.IsFinite(rawPeak) || rawPeak < 0.001f) return 0f;
        return Math.Min(rawPeak * 1.5f, 1f);
    }

    public float Advance(float previous, float target)
    {
        float delta = target - previous;
        if (MathF.Abs(delta) < 0.002f) return target;

        return previous + delta * (delta > 0 ? _attack : _release);
    }
}
