namespace Parrhesia.Audio.Effects;

/// <summary>Состояние компрессора между блоками: текущее усиление в дБ.</summary>
public sealed class CompressorState
{
    /// <summary>Сглаженное усиление (отрицательное = сжатие), дБ.</summary>
    public float GainDb;
}

/// <summary>
/// Настройки feed-forward компрессора со стерео-связанной огибающей:
/// пик по всем каналам кадра → усиление в дБ сглаживается attack/release.
/// Коэффициенты считаются один раз (<see cref="From"/>), Process RT-safe.
/// </summary>
public sealed record CompressorSettings(
    float ThresholdDb,
    float Ratio,
    float AttackCoefficient,
    float ReleaseCoefficient,
    float KneeDb,
    float MakeupDb)
{
    /// <summary>Огибающая ниже этого уровня считается тишиной (лог не уходит в −∞).</summary>
    private const float SilenceDb = -180f;

    /// <summary>ln(10)/20 — перевод дБ в натуральный логарифм для exp.</summary>
    private const float Ln10Over20 = 0.11512925f;

    /// <summary>
    /// Коэффициенты сглаживания: exp(−1/(0.001·ms·sampleRate)); ms ≤ 0 → 0
    /// (мгновенно). ratio ≥ 1, knee ≥ 0, порог и gain клампятся в разумное.
    /// </summary>
    public static CompressorSettings From(
        float sampleRate,
        float thresholdDb,
        float ratio,
        float attackMs,
        float releaseMs,
        float kneeDb,
        float makeupDb)
    {
        return new CompressorSettings(
            ThresholdDb: float.IsFinite(thresholdDb) ? Math.Clamp(thresholdDb, -120f, 0f) : 0f,
            Ratio: float.IsFinite(ratio) ? Math.Clamp(ratio, 1f, 100f) : 1f,
            AttackCoefficient: EnvelopeSmoothing.Coefficient(sampleRate, attackMs),
            ReleaseCoefficient: EnvelopeSmoothing.Coefficient(sampleRate, releaseMs),
            KneeDb: float.IsFinite(kneeDb) ? Math.Clamp(kneeDb, 0f, 48f) : 0f,
            MakeupDb: float.IsFinite(makeupDb) ? Math.Clamp(makeupDb, -60f, 60f) : 0f);
    }

    /// <summary>Обрабатывает interleaved-блок (frames × channels) на месте, RT-safe.</summary>
    public void Process(Span<float> buffer, int frames, int channels, CompressorState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (channels < 1)
        {
            return;
        }

        var usable = Math.Min(frames, buffer.Length / channels);
        var slope = 1f - (1f / Ratio);
        var knee = KneeDb;
        var halfKnee = knee * 0.5f;
        var threshold = ThresholdDb;
        var attack = AttackCoefficient;
        var release = ReleaseCoefficient;
        var makeup = MakeupDb;
        var gainDb = state.GainDb;

        for (var frame = 0; frame < usable; frame++)
        {
            var index = frame * channels;

            // Стерео-связь: огибающая по пику всех каналов кадра.
            var peak = 0f;
            var finite = true;
            for (var channel = 0; channel < channels; channel++)
            {
                var sample = buffer[index + channel];
                if (!float.IsFinite(sample))
                {
                    finite = false;
                    continue;
                }

                var absolute = MathF.Abs(sample);
                if (absolute > peak)
                {
                    peak = absolute;
                }
            }

            if (!finite)
            {
                // Нечисловой вход не должен навсегда отравить огибающую:
                // состояние сбрасываем, кадр не трогаем.
                gainDb = 0f;
                continue;
            }

            var levelDb = peak > 1e-9f ? 20f * MathF.Log10(peak) : SilenceDb;

            // Кламп в конечный диапазон: огромный пик не даёт −∞/∞ → NaN в сглаживании.
            var over = Math.Clamp(levelDb - threshold, -200f, 200f);

            // Цель усиления (дБ) с мягким коленом: парабола между unity и наклоном.
            float target;
            if (knee <= 0f)
            {
                target = over > 0f ? -over * slope : 0f;
            }
            else if (over <= -halfKnee)
            {
                target = 0f;
            }
            else if (over >= halfKnee)
            {
                target = -over * slope;
            }
            else
            {
                var x = over + halfKnee;
                target = -slope * x * x / (2f * knee);
            }

            // Больше сжатия → attack, меньше → release (однополюсное сглаживание).
            var coefficient = target < gainDb ? attack : release;
            gainDb = target + (coefficient * (gainDb - target));
            if (!float.IsFinite(gainDb))
            {
                gainDb = 0f; // страховка: огибающая всегда конечна
            }

            // ln(10)/20: exp дешевле pow на сэмпл.
            var gain = MathF.Exp((gainDb + makeup) * Ln10Over20);
            for (var channel = 0; channel < channels; channel++)
            {
                buffer[index + channel] *= gain;
            }
        }

        state.GainDb = gainDb;
    }
}
