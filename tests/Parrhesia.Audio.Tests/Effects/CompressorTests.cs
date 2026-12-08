using Parrhesia.Audio.Effects;

namespace Parrhesia.Audio.Tests.Effects;

/// <summary>
/// Компрессор: unity ниже порога, наклон ratio выше, мягкое колено,
/// makeup. Attack/release = 0 в алгоритмических тестах (детерминизм).
/// </summary>
public class CompressorTests
{
    [Fact]
    public void BelowThreshold_IsUnity()
    {
        // -40 дБ вход при пороге -20 дБ: сжатия нет, усиление ровно 1.
        var settings = new CompressorSettings(-20f, 4f, 0f, 0f, 0f, 0f);
        var state = new CompressorState();
        var buffer = new float[64];
        Array.Fill(buffer, 0.01f);

        settings.Process(buffer, frames: 32, channels: 2, state);

        Assert.All(buffer, sample => Assert.Equal(0.01f, sample, 6));
        Assert.Equal(0f, state.GainDb);
    }

    [Fact]
    public void AboveThreshold_AppliesRatioSlope()
    {
        // Вход 0.5 (-6.02 дБ), порог -20, ratio 4: over 13.98 дБ * (1-1/4) = -10.48 дБ.
        var settings = new CompressorSettings(-20f, 4f, 0f, 0f, 0f, 0f);
        var state = new CompressorState();
        var buffer = new float[2];
        Array.Fill(buffer, 0.5f);

        settings.Process(buffer, frames: 1, channels: 2, state);

        const float expectedGainDb = -10.48455f;
        Assert.Equal(expectedGainDb, state.GainDb, 3);

        var expectedSample = 0.5f * MathF.Pow(10f, expectedGainDb / 20f);
        Assert.All(buffer, sample => Assert.Equal(expectedSample, sample, 4));
    }

    [Fact]
    public void Makeup_AboveLevel_IsExactMultiplier()
    {
        // Порог 0 дБ выше уровня -20 дБ: только makeup, множитель 10^(6/20).
        var settings = new CompressorSettings(0f, 4f, 0f, 0f, 6f, 6f);
        var state = new CompressorState();
        var buffer = new float[8];
        Array.Fill(buffer, 0.1f);

        settings.Process(buffer, frames: 4, channels: 2, state);

        var expected = 0.1f * MathF.Pow(10f, 6f / 20f);
        Assert.All(buffer, sample => Assert.Equal(expected, sample, 5));
        Assert.Equal(0f, state.GainDb);
    }

    [Fact]
    public void NonFiniteInput_DoesNotPoisonEnvelope()
    {
        var settings = new CompressorSettings(-20f, 4f, 0f, 0f, 0f, 0f);
        var state = new CompressorState { GainDb = -6f };

        var poisoned = new float[] { float.PositiveInfinity };
        settings.Process(poisoned, frames: 1, channels: 1, state);
        Assert.Equal(0f, state.GainDb);

        var normal = new float[] { 0.5f };
        settings.Process(normal, frames: 1, channels: 1, state);
        Assert.True(float.IsFinite(state.GainDb));
        Assert.True(float.IsFinite(normal[0]));
    }

    [Fact]
    public void Knee_SoftensNearThreshold_BetweenUnityAndFullyEngagedGain()
    {
        // Вход ровно на пороге: мягкое колено уже чуть сжимает (< unity),
        // но слабее, чем полностью включённый наклон на краю колена.
        const float knee = 12f;
        const float ratio = 4f;
        var soft = new CompressorSettings(-20f, ratio, 0f, 0f, knee, 0f);
        var state = new CompressorState();
        var buffer = new float[] { 0.1f };

        soft.Process(buffer, frames: 1, channels: 1, state);

        var softGain = MathF.Pow(10f, state.GainDb / 20f);
        var fullyEngagedGain = MathF.Pow(10f, -(1f - (1f / ratio)) * (knee / 2f) / 20f);
        Assert.True(softGain < 1f, $"мягкий гейн {softGain} должен быть < unity");
        Assert.True(
            softGain > fullyEngagedGain,
            $"мягкий гейн {softGain} должен быть > полностью сжатого {fullyEngagedGain}");
        Assert.Equal(-1.125f, state.GainDb, 3); // -slope·(knee/2)²/(2·knee)
    }
}
