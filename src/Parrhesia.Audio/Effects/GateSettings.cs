namespace Parrhesia.Audio.Effects;

/// <summary>Состояние гейта между блоками: огибающая открытия и счётчик удержания.</summary>
public sealed class GateState
{
    /// <summary>Огибающая 0..1 (1 = открыт), общая на все каналы.</summary>
    public float Envelope = 1f;

    /// <summary>Оставшиеся сэмплы удержания после падения ниже порога.</summary>
    public int Hold;
}

/// <summary>
/// Настройки нойз-гейта: открытие по пику выше порога, удержание hold
/// сэмплов, затем закрытие; огибающая 0..1 с attack при открытии и release
/// при закрытии. Коэффициенты считаются в <see cref="From"/>, Process RT-safe.
/// </summary>
public sealed record GateSettings(
    float ThresholdDb,
    float AttackCoefficient,
    float ReleaseCoefficient,
    int HoldSamples)
{
    /// <summary>Коэффициенты сглаживания: exp(−1/(0.001·ms·sampleRate)); ms ≤ 0 → 0 (мгновенно).</summary>
    public static GateSettings From(
        float sampleRate,
        float thresholdDb,
        float attackMs,
        float holdMs,
        float releaseMs)
    {
        var rate = sampleRate > 0f && float.IsFinite(sampleRate) ? sampleRate : 48000f;

        // Кламп времени удержания: огромное holdMs переполнило бы int при касте.
        var holdMsClamped = float.IsFinite(holdMs) ? Math.Clamp(holdMs, 0f, 10_000f) : 0f;
        var hold = (int)MathF.Round(holdMsClamped * 0.001f * rate);

        return new GateSettings(
            ThresholdDb: float.IsFinite(thresholdDb) ? Math.Clamp(thresholdDb, -120f, 0f) : 0f,
            AttackCoefficient: EnvelopeSmoothing.Coefficient(sampleRate, attackMs),
            ReleaseCoefficient: EnvelopeSmoothing.Coefficient(sampleRate, releaseMs),
            HoldSamples: hold);
    }

    /// <summary>Обрабатывает interleaved-блок (frames × channels) на месте, RT-safe.</summary>
    public void Process(Span<float> buffer, int frames, int channels, GateState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (channels < 1)
        {
            return;
        }

        var usable = Math.Min(frames, buffer.Length / channels);
        var threshold = MathF.Pow(10f, ThresholdDb / 20f);
        var attack = AttackCoefficient;
        var release = ReleaseCoefficient;
        var holdMax = HoldSamples;
        var envelope = state.Envelope;
        var hold = state.Hold;

        for (var frame = 0; frame < usable; frame++)
        {
            var index = frame * channels;

            var peak = 0f;
            for (var channel = 0; channel < channels; channel++)
            {
                var absolute = MathF.Abs(buffer[index + channel]);
                if (absolute > peak)
                {
                    peak = absolute;
                }
            }

            float target;
            if (peak > threshold)
            {
                hold = holdMax; // сигнал выше порога сбрасывает удержание
                target = 1f;
            }
            else if (hold > 0)
            {
                hold--;
                target = 1f;
            }
            else
            {
                target = 0f;
            }

            var coefficient = target > envelope ? attack : release;
            envelope = target + (coefficient * (envelope - target));

            for (var channel = 0; channel < channels; channel++)
            {
                buffer[index + channel] *= envelope;
            }
        }

        state.Envelope = envelope;
        state.Hold = hold;
    }
}
