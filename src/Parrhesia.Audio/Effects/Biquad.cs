namespace Parrhesia.Audio.Effects;

/// <summary>Состояние биквадратного фильтра (одна полоса × один канал).</summary>
public struct BiquadState
{
    public float Z1;
    public float Z2;
}

/// <summary>
/// Нормализованные коэффициенты биквадра (a0 = 1): y[n] = b0·x[n] + b1·x[n−1] +
/// b2·x[n−2] − a1·y[n−1] − a2·y[n−2]. Неизменяемая структура: коэффициенты
/// считаются вне RT, в RT только <see cref="Process"/>.
/// </summary>
public readonly record struct BiquadCoefficients(float B0, float B1, float B2, float A1, float A2)
{
    /// <summary>
    /// RBJ peaking EQ: подъём/спад на <paramref name="gainDb"/> в центре
    /// <paramref name="frequency"/> с добротностью <paramref name="q"/>.
    /// Частота клампится (10..0.98·Найквиста), q ≥ 0.05, gain ±120 дБ.
    /// </summary>
    public static BiquadCoefficients Peak(float sampleRate, float frequency, float gainDb, float q)
    {
        // Вырожденный формат: фильтровать нечего — прозрачные коэффициенты.
        if (!(sampleRate > 0f) || !float.IsFinite(sampleRate))
        {
            return new BiquadCoefficients(1f, 0f, 0f, 0f, 0f);
        }

        // Клампы: выше Найквиста фильтр разваливается, q=0 делит на ноль,
        // экстремальный gain переполняет float.
        var maxFrequency = MathF.Max(10f, sampleRate * 0.49f);
        var f = float.IsFinite(frequency) ? Math.Clamp(frequency, 10f, maxFrequency) : 1000f;
        var qq = float.IsFinite(q) ? MathF.Max(q, 0.05f) : 0.7f;
        var db = float.IsFinite(gainDb) ? Math.Clamp(gainDb, -120f, 120f) : 0f;

        var a = Math.Pow(10, db / 40);
        var omega = 2 * Math.PI * f / sampleRate;
        var sin = Math.Sin(omega);
        var cos = Math.Cos(omega);
        var alpha = sin / (2 * qq);

        var b0 = 1 + (alpha * a);
        var b1 = -2 * cos;
        var b2 = 1 - (alpha * a);
        var a0 = 1 + (alpha / a);
        var a1 = -2 * cos;
        var a2 = 1 - (alpha / a);

        return new BiquadCoefficients(
            (float)(b0 / a0),
            (float)(b1 / a0),
            (float)(b2 / a0),
            (float)(a1 / a0),
            (float)(a2 / a0));
    }

    /// <summary>Обрабатывает один сэмпл (транспонированная прямая форма II, RT-safe).</summary>
    public float Process(float sample, ref BiquadState state)
    {
        var output = (B0 * sample) + state.Z1;
        state.Z1 = (B1 * sample) - (A1 * output) + state.Z2;
        state.Z2 = (B2 * sample) - (A2 * output);
        return output;
    }
}
