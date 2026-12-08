namespace Parrhesia.Audio.Effects;

/// <summary>
/// Итеративный radix-2 FFT с планом на размер: bit-reversal и twiddle-таблицы
/// считаются один раз в <see cref="Create"/>; <see cref="Forward"/> и
/// <see cref="Inverse"/> работают in-place на переданных буферах и после
/// создания плана не аллоцируют. <see cref="Inverse"/> масштабирует на 1/N.
/// </summary>
public sealed class FftPlan
{
    private readonly int[] _reverse;
    private readonly float[] _cos;
    private readonly float[] _sin;

    private FftPlan(int size)
    {
        Size = size;

        var bits = 0;
        while ((1 << bits) < size)
        {
            bits++;
        }

        _reverse = new int[size];
        for (var i = 0; i < size; i++)
        {
            var reversed = 0;
            for (var bit = 0; bit < bits; bit++)
            {
                reversed = (reversed << 1) | ((i >> bit) & 1);
            }

            _reverse[i] = reversed;
        }

        // Одна таблица на полпериода: стадия length берёт её с шагом size/length.
        _cos = new float[size / 2];
        _sin = new float[size / 2];
        for (var i = 0; i < size / 2; i++)
        {
            var angle = -2.0 * Math.PI * i / size;
            _cos[i] = (float)Math.Cos(angle);
            _sin[i] = (float)Math.Sin(angle);
        }
    }

    /// <summary>Размер преобразования (степень двойки).</summary>
    public int Size { get; }

    /// <summary>Создаёт план для размера-степени двойки (таблицы аллоцируются здесь).</summary>
    public static FftPlan Create(int size)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 2);
        if ((size & (size - 1)) != 0)
        {
            throw new ArgumentException("Размер FFT должен быть степенью двойки.", nameof(size));
        }

        return new FftPlan(size);
    }

    /// <summary>Прямое преобразование in-place (знак − в экспоненте).</summary>
    public void Forward(Span<float> real, Span<float> imag) => Transform(real, imag, inverse: false);

    /// <summary>Обратное преобразование in-place с масштабом 1/N.</summary>
    public void Inverse(Span<float> real, Span<float> imag) => Transform(real, imag, inverse: true);

    private void Transform(Span<float> real, Span<float> imag, bool inverse)
    {
        if (real.Length < Size || imag.Length < Size)
        {
            throw new ArgumentException($"Буферы короче размера плана ({Size}).");
        }

        // Bit-reversal перестановка.
        for (var i = 0; i < Size; i++)
        {
            var j = _reverse[i];
            if (j <= i)
            {
                continue;
            }

            (real[i], real[j]) = (real[j], real[i]);
            (imag[i], imag[j]) = (imag[j], imag[i]);
        }

        // Бабочки: length = 2, 4, ..., N.
        for (var length = 2; length <= Size; length <<= 1)
        {
            var half = length >> 1;
            var stride = Size / length;
            for (var start = 0; start < Size; start += length)
            {
                for (var k = 0; k < half; k++)
                {
                    var twiddle = k * stride;
                    var wr = _cos[twiddle];
                    var wi = inverse ? -_sin[twiddle] : _sin[twiddle];
                    var a = start + k;
                    var b = a + half;
                    var vr = (real[b] * wr) - (imag[b] * wi);
                    var vi = (real[b] * wi) + (imag[b] * wr);
                    real[b] = real[a] - vr;
                    imag[b] = imag[a] - vi;
                    real[a] += vr;
                    imag[a] += vi;
                }
            }
        }

        if (!inverse)
        {
            return;
        }

        var scale = 1f / Size;
        for (var i = 0; i < Size; i++)
        {
            real[i] *= scale;
            imag[i] *= scale;
        }
    }
}
