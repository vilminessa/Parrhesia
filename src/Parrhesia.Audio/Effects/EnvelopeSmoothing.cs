namespace Parrhesia.Audio.Effects;

/// <summary>
/// Общий расчёт коэффициента однополюсного сглаживания огибающей для
/// компрессора и гейта: чем больше время, тем ближе коэффициент к 1.
/// </summary>
public static class EnvelopeSmoothing
{
    /// <summary>
    /// exp(−1/(0.001·мс·частота)); мс ≤ 0 (или нечисловое) → 0 — мгновенно.
    /// Невалидная частота дискретизации трактуется как 48 кГц.
    /// </summary>
    public static float Coefficient(float sampleRate, float milliseconds)
    {
        if (!(sampleRate > 0f) || !float.IsFinite(sampleRate))
        {
            sampleRate = 48000f;
        }

        return milliseconds <= 0f || !float.IsFinite(milliseconds)
            ? 0f
            : MathF.Exp(-1f / (0.001f * milliseconds * sampleRate));
    }
}
