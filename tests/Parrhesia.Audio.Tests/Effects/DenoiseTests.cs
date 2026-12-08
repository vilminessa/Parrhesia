using Parrhesia.Audio.Effects;

namespace Parrhesia.Audio.Tests.Effects;

/// <summary>
/// STFT-денойзер: тишина, bypass при strength=0, подавление шума (SNR),
/// чанк-инвариантность, латентность импульса и устойчивость к NaN/Inf.
/// </summary>
public class DenoiseTests
{
    private const int SampleRate = 48000;
    private const float ToneHz = 1000f;

    [Fact]
    public void Silence_In_Silence_Out()
    {
        var state = new DenoiseState(1);
        var settings = DenoiseSettings.From(0.5f);
        var buffer = new float[4800];

        ProcessInPlace(state, settings, buffer, chunk: 480);

        Assert.All(buffer, sample => Assert.Equal(0f, sample));
    }

    [Fact]
    public void ZeroStrength_IsBypass_WithoutLatency()
    {
        var settings = FxSettingsBuilder.Build(
            new Dictionary<string, bool> { [FxIds.Denoise] = true },
            new Dictionary<string, float> { [FxParamCatalog.DenoiseStrength] = 0f },
            SampleRate);

        Assert.True(settings.IsEmpty);
        Assert.Null(settings.Denoise);

        var processor = new FxProcessor(2, settings);
        Assert.Equal(0, processor.LatencySamples);

        var buffer = new float[] { 0.25f, -0.5f, 0.75f, -1f };
        processor.Process(buffer, frames: 2);
        Assert.Equal([0.25f, -0.5f, 0.75f, -1f], buffer);
    }

    [Fact]
    public void NoisySine_SnrImprovesByAtLeast6Db()
    {
        const float amplitude = 0.3f;
        const float noiseRms = 0.1f;
        var total = SampleRate * 3;
        var random = new Random(1234);
        var input = new float[total];
        var scale = noiseRms * MathF.Sqrt(3f); // равномерное [−1,1]: RMS = 1/√3
        for (var i = 0; i < total; i++)
        {
            var noise = ((float)((random.NextDouble() * 2.0) - 1.0)) * scale;
            input[i] = (amplitude * MathF.Sin(2f * MathF.PI * ToneHz * i / SampleRate)) + noise;
        }

        var output = Process(input, strength: 0.7f);

        const int warmup = SampleRate / 2;
        var latency = DenoiseSettings.Latency;
        var inputSnr = EstimateSnr(input, warmup, total - latency);
        var outputSnr = EstimateSnr(output, warmup + latency, total);

        Assert.True(
            outputSnr - inputSnr >= 6.0,
            $"SNR: вход {inputSnr:F1} дБ, выход {outputSnr:F1} дБ (нужно +6)");
    }

    [Fact]
    public void Chunking_DoesNotChangeOutput()
    {
        var input = NoisySine(frames: 4800, seed: 7);

        var oneBlock = Process(input, strength: 0.5f, chunk: 4800);
        var manyBlocks = Process(input, strength: 0.5f, chunk: 480);

        for (var i = 0; i < input.Length; i++)
        {
            Assert.Equal(oneBlock[i], manyBlocks[i], 4);
        }
    }

    [Fact]
    public void Impulse_FirstNonZeroOutput_AtLatency()
    {
        var input = new float[8192];
        input[0] = 1f;

        var output = Process(input, strength: 0.5f);

        var first = Array.FindIndex(output, sample => MathF.Abs(sample) > 1e-3f);
        Assert.InRange(
            first,
            DenoiseSettings.Latency - DenoiseSettings.HopSize,
            DenoiseSettings.Latency + DenoiseSettings.HopSize);
    }

    [Fact]
    public void NonFiniteInput_DoesNotPoisonOutput()
    {
        var state = new DenoiseState(2);
        var settings = DenoiseSettings.From(0.5f);

        var dirty = new float[960];
        Array.Fill(dirty, float.NaN);
        dirty[1] = float.PositiveInfinity;
        dirty[2] = float.NegativeInfinity;
        state.Process(dirty, frames: 480, settings);
        Assert.All(dirty, sample => Assert.True(float.IsFinite(sample)));

        // Следующие чистые блоки обязаны остаться конечными и живыми.
        var clean = new float[960];
        for (var block = 0; block < 10; block++)
        {
            for (var i = 0; i < clean.Length; i++)
            {
                clean[i] = 0.1f * MathF.Sin(0.05f * (i + (block * clean.Length)));
            }

            state.Process(clean, frames: 480, settings);
            Assert.All(clean, sample => Assert.True(float.IsFinite(sample)));
        }

        Assert.Contains(clean, sample => MathF.Abs(sample) > 1e-3f);
    }

    private static float[] Process(float[] input, float strength, int chunk = 480)
    {
        var state = new DenoiseState(1);
        return Process(state, DenoiseSettings.From(strength), input, chunk);
    }

    private static float[] Process(
        DenoiseState state,
        DenoiseSettings settings,
        float[] input,
        int chunk)
    {
        var output = new float[input.Length];
        var block = new float[chunk];
        for (var offset = 0; offset < input.Length; offset += chunk)
        {
            var frames = Math.Min(chunk, input.Length - offset);
            Array.Copy(input, offset, block, 0, frames);
            state.Process(block.AsSpan(0, frames), frames, settings);
            Array.Copy(block, 0, output, offset, frames);
        }

        return output;
    }

    private static void ProcessInPlace(
        DenoiseState state,
        DenoiseSettings settings,
        float[] buffer,
        int chunk)
    {
        for (var offset = 0; offset < buffer.Length; offset += chunk)
        {
            var frames = Math.Min(chunk, buffer.Length - offset);
            state.Process(buffer.AsSpan(offset, frames), frames, settings);
        }
    }

    private static float[] NoisySine(int frames, int seed)
    {
        var random = new Random(seed);
        var signal = new float[frames];
        for (var i = 0; i < frames; i++)
        {
            signal[i] = (0.3f * MathF.Sin(2f * MathF.PI * ToneHz * i / SampleRate))
                + (0.1f * ((float)((random.NextDouble() * 2.0) - 1.0)));
        }

        return signal;
    }

    /// <summary>
    /// SNR сегмента: проекция на sin/cos тона даёт мощность сигнала,
    /// остаток средней мощности — шум. Абсолютный индекс сохраняет фазу.
    /// </summary>
    private static double EstimateSnr(float[] signal, int from, int to)
    {
        to = Math.Min(to, signal.Length);
        double sumSin = 0;
        double sumCos = 0;
        double sumSquares = 0;
        var count = to - from;
        for (var i = from; i < to; i++)
        {
            var phase = 2.0 * Math.PI * ToneHz * i / SampleRate;
            sumSin += signal[i] * Math.Sin(phase);
            sumCos += signal[i] * Math.Cos(phase);
            sumSquares += signal[i] * signal[i];
        }

        var amplitude = 2.0 * Math.Sqrt((sumSin * sumSin) + (sumCos * sumCos)) / count;
        var signalPower = amplitude * amplitude / 2.0;
        var noisePower = Math.Max(1e-12, (sumSquares / count) - signalPower);
        return 10.0 * Math.Log10(signalPower / noisePower);
    }
}
