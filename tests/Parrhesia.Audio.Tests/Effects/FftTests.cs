using Parrhesia.Audio.Effects;

namespace Parrhesia.Audio.Tests.Effects;

/// <summary>
/// Radix-2 FFT: forward→inverse восстанавливает сигнал, спектр импульса
/// плоский, синус даёт пик в своём бине; после создания плана нет аллокаций.
/// </summary>
public class FftTests
{
    private const int Size = 1024;

    [Fact]
    public void ForwardThenInverse_RestoresSignal()
    {
        var plan = FftPlan.Create(Size);
        var random = new Random(42);
        var original = new float[Size];
        for (var i = 0; i < Size; i++)
        {
            original[i] = (float)((random.NextDouble() * 2.0) - 1.0);
        }

        var real = (float[])original.Clone();
        var imag = new float[Size];

        plan.Forward(real, imag);
        plan.Inverse(real, imag);

        for (var i = 0; i < Size; i++)
        {
            Assert.Equal(original[i], real[i], 4);
            Assert.Equal(0f, imag[i], 4);
        }
    }

    [Fact]
    public void Impulse_HasFlatSpectrum()
    {
        var plan = FftPlan.Create(Size);
        var real = new float[Size];
        var imag = new float[Size];
        real[0] = 1f;

        plan.Forward(real, imag);

        for (var i = 0; i < Size; i++)
        {
            Assert.Equal(1f, real[i], 4);
            Assert.Equal(0f, imag[i], 4);
        }
    }

    [Fact]
    public void Sine_PeaksInItsBin()
    {
        const int bin = 64;
        var plan = FftPlan.Create(Size);
        var real = new float[Size];
        var imag = new float[Size];
        for (var i = 0; i < Size; i++)
        {
            real[i] = MathF.Sin(2f * MathF.PI * bin * i / Size);
        }

        plan.Forward(real, imag);

        var peak = MathF.Sqrt((real[bin] * real[bin]) + (imag[bin] * imag[bin]));
        var neighbour = MathF.Sqrt(
            (real[bin + 1] * real[bin + 1]) + (imag[bin + 1] * imag[bin + 1]));

        Assert.Equal(Size / 2f, peak, 1);
        Assert.True(peak > neighbour * 100f, $"пик {peak} против соседа {neighbour}");
    }

    [Fact]
    public void ForwardAndInverse_DoNotAllocate()
    {
        var plan = FftPlan.Create(Size);
        var real = new float[Size];
        var imag = new float[Size];
        real[0] = 1f;

        // Прогрев (JIT) до замера.
        plan.Forward(real, imag);
        plan.Inverse(real, imag);

        var before = GC.GetAllocatedBytesForCurrentThread();
        plan.Forward(real, imag);
        plan.Inverse(real, imag);
        var after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, after - before);
    }

    [Fact]
    public void Create_RejectsNonPowerOfTwo()
    {
        Assert.Throws<ArgumentException>(() => FftPlan.Create(1000));
    }
}
