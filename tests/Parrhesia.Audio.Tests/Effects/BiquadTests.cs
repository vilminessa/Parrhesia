using Parrhesia.Audio.Effects;

namespace Parrhesia.Audio.Tests.Effects;

/// <summary>Биквад (EQ-полоса): усиление на частоте, прозрачность при 0 дБ, робастность крайних параметров.</summary>
public class BiquadTests
{
    private const int SampleRate = 48000;

    [Fact]
    public void PeakBoost_OnCenterFrequency_GainsAboutTwelveDb()
    {
        const float frequency = 1000f;
        var coefficients = BiquadCoefficients.Peak(SampleRate, frequency, gainDb: 12f, q: 1f);
        var state = new BiquadState();

        const int warmup = 4800;
        const int measured = 48000;
        double inputEnergy = 0;
        double outputEnergy = 0;
        for (var i = 0; i < warmup + measured; i++)
        {
            var input = MathF.Sin(2f * MathF.PI * frequency * i / SampleRate) * 0.5f;
            var output = coefficients.Process(input, ref state);
            if (i < warmup)
            {
                continue;
            }

            inputEnergy += input * input;
            outputEnergy += output * output;
        }

        var gainDb = 10 * Math.Log10(outputEnergy / inputEnergy);
        Assert.InRange(gainDb, 11.5, 12.5);
    }

    [Fact]
    public void ZeroGain_IsIdentity()
    {
        var coefficients = BiquadCoefficients.Peak(SampleRate, 500f, gainDb: 0f, q: 0.7f);
        var state = new BiquadState();

        foreach (var sample in new[] { 0f, 0.25f, -0.5f, 1f, -1f, 0.123f })
        {
            Assert.Equal(sample, coefficients.Process(sample, ref state), 6);
        }
    }

    [Fact]
    public void ExtremeParameters_StayFinite()
    {
        (float Frequency, float GainDb, float Q)[] configurations =
        [
            (-100f, 120f, 0f),
            (0f, -120f, 1000f),
            (float.MaxValue, float.MaxValue, float.MaxValue),
            (1e6f, 60f, 0.001f),
            (20f, 12f, 0.05f),
        ];

        foreach (var (frequency, gainDb, q) in configurations)
        {
            var coefficients = BiquadCoefficients.Peak(SampleRate, frequency, gainDb, q);
            var state = new BiquadState();
            for (var i = 0; i < 2048; i++)
            {
                var input = i == 0 ? 1f : MathF.Sin(i * 0.31f) * 0.9f;
                var output = coefficients.Process(input, ref state);
                Assert.True(float.IsFinite(output), $"{frequency}/{gainDb}/{q} @ {i}: {output}");
            }
        }
    }
}
