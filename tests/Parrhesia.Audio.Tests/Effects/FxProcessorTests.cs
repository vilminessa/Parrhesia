using Parrhesia.Audio.Effects;

namespace Parrhesia.Audio.Tests.Effects;

/// <summary>RT-цепочка узла: passthrough пустых настроек, живой Configure, сохранение состояния.</summary>
public class FxProcessorTests
{
    [Fact]
    public void EmptySettings_IsPassThrough()
    {
        var processor = new FxProcessor(2, FxSettings.Empty);
        var buffer = new float[] { 0.25f, -0.5f, 0.75f, -1f };

        processor.Process(buffer, frames: 2);

        Assert.Equal([0.25f, -0.5f, 0.75f, -1f], buffer);
    }

    [Fact]
    public void Configure_AppliesNewSettingsOnNextProcess()
    {
        var processor = new FxProcessor(1, FxSettings.Empty);
        var buffer = new float[] { 0.1f };
        processor.Process(buffer, frames: 1);
        Assert.Equal(0.1f, buffer[0], 6);

        // Тот же объект процессора, новые настройки: makeup 6 дБ = ×1.995.
        processor.Configure(new FxSettings(
            [],
            CompressorSettings.From(48000, thresholdDb: 0f, ratio: 1f, attackMs: 0f, releaseMs: 0f, kneeDb: 0f, makeupDb: 6f),
            null));

        var next = new float[] { 0.1f };
        processor.Process(next, frames: 1);
        Assert.Equal(0.1f * MathF.Pow(10f, 6f / 20f), next[0], 5);
    }

    [Fact]
    public void Configure_KeepsFilterState()
    {
        var boost = new FxSettings([BiquadCoefficients.Peak(48000, 1000f, 12f, 1f)], null, null);
        var processor = new FxProcessor(1, boost);

        var impulse = new float[64];
        impulse[0] = 1f;
        processor.Process(impulse, frames: 64);

        // Подмена на прозрачные коэффициенты: состояние полосы НЕ сброшено,
        // хвост импульса продолжает звучать (если бы сброс был — нули).
        processor.Configure(new FxSettings([BiquadCoefficients.Peak(48000, 1000f, 0f, 1f)], null, null));

        var tail = new float[16];
        processor.Process(tail, frames: 16);
        Assert.Contains(tail, sample => MathF.Abs(sample) > 1e-6f);
    }

    [Fact]
    public void EqBoost_ChangesSignal()
    {
        var settings = new FxSettings([BiquadCoefficients.Peak(48000, 1000f, 12f, 1f)], null, null);
        var processor = new FxProcessor(1, settings);

        const int warmup = 4800;
        const int measured = 4800;
        double inputEnergy = 0;
        double outputEnergy = 0;
        var buffer = new float[1];
        for (var i = 0; i < warmup + measured; i++)
        {
            var input = MathF.Sin(2f * MathF.PI * 1000f * i / 48000);
            buffer[0] = input;
            processor.Process(buffer, frames: 1);
            if (i < warmup)
            {
                continue;
            }

            inputEnergy += input * input;
            outputEnergy += buffer[0] * buffer[0];
        }

        Assert.True(outputEnergy > inputEnergy * 4, $"EQ-буст должен усиливать: {outputEnergy / inputEnergy}");
    }
}
