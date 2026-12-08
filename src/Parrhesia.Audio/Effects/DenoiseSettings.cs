namespace Parrhesia.Audio.Effects;

/// <summary>
/// Настройки денойзера (спектральная субтракция в STFT-домене): сила
/// подавления 0..1. Геометрия кадра фиксирована (<see cref="FftSize"/>,
/// <see cref="HopSize"/>), поэтому латентность алгоритма от силы не зависит.
/// Неизменяемый снимок: собирается вне RT, читается RT один раз на блок.
/// </summary>
public sealed record DenoiseSettings(float Strength)
{
    /// <summary>Размер кадра STFT (степень двойки).</summary>
    public const int FftSize = 1024;

    /// <summary>Шаг кадра: 75% перекрытия (окно Ханна COLA при N/4).</summary>
    public const int HopSize = 256;

    /// <summary>
    /// Латентность тракта в сэмплах. Точная задержка STFT-пути: кадр k
    /// выдаёт область перекрытия только после себя, и позиция m восстанавливает
    /// вход m − (N − hop), т.е. 768 сэмплов; плюс hop предзаполнения выходного
    /// FIFO на старте = N. Наружу отдаём консервативно N = 1024.
    /// </summary>
    public const int Latency = FftSize;

    /// <summary>Латентность в сэмплах (0 — денойзер выключен, см. FxSettings).</summary>
    public int LatencySamples => Latency;

    /// <summary>Коэффициент over-subtraction: 1 + 4·strength (классика Berouti).</summary>
    public float Alpha => 1f + (4f * Clamped);

    /// <summary>Пол усиления: 1 − strength (остаток не ниже него).</summary>
    public float Floor => 1f - Clamped;

    private float Clamped => float.IsFinite(Strength) ? Math.Clamp(Strength, 0f, 1f) : 0f;

    /// <summary>Кламп силы в 0..1; нечисло трактуется как 0 (полный bypass).</summary>
    public static DenoiseSettings From(float strength) =>
        new(float.IsFinite(strength) ? Math.Clamp(strength, 0f, 1f) : 0f);
}

/// <summary>
/// RT-состояние денойзера: на канал — кольцевая история входа (N), буфер
/// перекрытия синтеза (2N), выходной FIFO задержки, спектральные re/im,
/// сглаженная магнитуда, оценка шума и сглаженное усиление по бинам. Все
/// массивы аллоцируются в конструкторе; <see cref="Process"/> не аллоцирует.
/// </summary>
public sealed class DenoiseState
{
    private const int N = DenoiseSettings.FftSize;
    private const int Hop = DenoiseSettings.HopSize;
    private const int Bins = (N / 2) + 1;
    private const int OlaSize = 2 * N;
    private const int FifoSize = 4 * Hop;
    private const int FifoMask = FifoSize - 1;
    private const int OlaMask = OlaSize - 1;
    private const int Mask = N - 1;

    // План, окно и нормировка общие для всех состояний и неизменяемы.
    private static readonly FftPlan Plan = FftPlan.Create(N);
    private static readonly float[] Window = BuildWindow();
    private static readonly float Cola = ComputeCola();

    private readonly int _channels;
    private readonly float[][] _history;
    private readonly float[][] _ola;
    private readonly float[][] _fifo;
    private readonly float[][] _real;
    private readonly float[][] _imag;
    private readonly float[][] _smooth;
    private readonly float[][] _noise;
    private readonly float[][] _gain;
    private readonly int[] _historyPos;
    private readonly int[] _olaPos;
    private readonly int[] _fifoPos;
    private readonly int[] _fifoCount;
    private int _pending;

    public DenoiseState(int channels)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);
        _channels = channels;
        _history = Allocate(channels, N);
        _ola = Allocate(channels, OlaSize);
        _fifo = Allocate(channels, FifoSize);
        _real = Allocate(channels, N);
        _imag = Allocate(channels, N);
        _smooth = Allocate(channels, Bins);
        _noise = Allocate(channels, Bins);
        _gain = Allocate(channels, Bins);
        _historyPos = new int[channels];
        _olaPos = new int[channels];
        _fifoPos = new int[channels];
        _fifoCount = new int[channels];

        // Предзаполнение FIFO на hop: выход стартует не раньше, чем готов
        // первый кадр, и суммарная задержка ровно N (см. Latency).
        Array.Fill(_fifoCount, Hop);
        for (var channel = 0; channel < channels; channel++)
        {
            Array.Fill(_gain[channel], 1f);
        }
    }

    /// <summary>
    /// Обрабатывает interleaved-блок на месте, RT-safe: входной FIFO копит
    /// кадры, STFT-кадр считается каждые hop сэмплов, выход дренируется по
    /// одному сэмплу (при неполном кадре отдаёт задержанное/ноль).
    /// NaN/Inf на входе санитизируются в 0 и не отравляют состояние.
    /// </summary>
    public void Process(Span<float> buffer, int frames, DenoiseSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var usable = Math.Min(frames, buffer.Length / _channels);
        if (usable <= 0)
        {
            return;
        }

        var alpha = settings.Alpha;
        var floor = settings.Floor;
        for (var frame = 0; frame < usable; frame++)
        {
            var index = frame * _channels;
            for (var channel = 0; channel < _channels; channel++)
            {
                var sample = buffer[index + channel];
                if (!float.IsFinite(sample))
                {
                    sample = 0f;
                }

                _history[channel][_historyPos[channel]] = sample;
                _historyPos[channel] = (_historyPos[channel] + 1) & Mask;
            }

            _pending++;
            if (_pending == Hop)
            {
                _pending = 0;
                for (var channel = 0; channel < _channels; channel++)
                {
                    ProcessFrame(channel, alpha, floor);
                }
            }

            for (var channel = 0; channel < _channels; channel++)
            {
                var count = _fifoCount[channel];
                var pos = _fifoPos[channel];
                if (count > 0)
                {
                    buffer[index + channel] = _fifo[channel][pos];
                    _fifoPos[channel] = (pos + 1) & FifoMask;
                    _fifoCount[channel] = count - 1;
                }
                else
                {
                    buffer[index + channel] = 0f;
                }
            }
        }
    }

    private void ProcessFrame(int channel, float alpha, float floor)
    {
        var real = _real[channel];
        var imag = _imag[channel];
        var history = _history[channel];
        var historyPos = _historyPos[channel];
        for (var j = 0; j < N; j++)
        {
            real[j] = history[(historyPos + j) & Mask] * Window[j];
            imag[j] = 0f;
        }

        Plan.Forward(real, imag);

        // Средний уровень кадра: база для прайминга оценки шума (не даёт
        // нулевой оценке застрять навсегда после тишины).
        var mean = 0f;
        for (var bin = 0; bin < Bins; bin++)
        {
            mean += MathF.Sqrt((real[bin] * real[bin]) + (imag[bin] * imag[bin]));
        }

        mean /= Bins;

        var noise = _noise[channel];
        var gains = _gain[channel];
        var smooth = _smooth[channel];
        for (var bin = 0; bin < Bins; bin++)
        {
            var re = real[bin];
            var im = imag[bin];
            var magnitude = MathF.Sqrt((re * re) + (im * im));

            // Трекинг минимума шума: медленно вверх (не выше сигнала),
            // быстро вниз к тишине. Нулевая оценка не растёт
            // мультипликативно — праймим от среднего уровня кадра.
            var estimate = noise[bin];
            if (estimate < 1e-4f && mean > 0f)
            {
                estimate = 0.5f * mean;
            }

            estimate = magnitude < estimate
                ? (0.99f * estimate) + (0.01f * magnitude)
                : MathF.Min(magnitude, estimate * 1.002f);
            estimate = MathF.Max(estimate, 1e-9f); // без денормалов в RT
            if (!float.IsFinite(estimate))
            {
                estimate = 0f;
            }

            noise[bin] = estimate;

            // Усиление по сглаженной магнитуде: одиночные всплески шума не
            // открывают бин (иначе остаток шума проходит в «музыкальных» пиках).
            var smoothed = (smooth[bin] * 0.5f) + (magnitude * 0.5f);
            smooth[bin] = smoothed;
            var target = Math.Clamp(
                (smoothed - (alpha * estimate)) / MathF.Max(smoothed, 1e-9f),
                floor,
                1f);
            if (!float.IsFinite(target))
            {
                target = 1f;
            }

            // Симметричное сглаживание усиления по времени.
            var gain = (gains[bin] * 0.5f) + (target * 0.5f);
            gains[bin] = gain;

            real[bin] = re * gain;
            imag[bin] = im * gain;
            if (bin is > 0 and < N / 2)
            {
                // Сопряжённая симметрия: зеркальный бин получает ту же амплитуду.
                real[N - bin] = re * gain;
                imag[N - bin] = -im * gain;
            }
        }

        Plan.Inverse(real, imag);

        var ola = _ola[channel];
        var basePos = _olaPos[channel];
        for (var j = 0; j < N; j++)
        {
            ola[(basePos + j) & OlaMask] += Window[j] * real[j];
        }

        var fifo = _fifo[channel];
        var count = _fifoCount[channel];
        var writePos = (_fifoPos[channel] + count) & FifoMask;
        for (var j = 0; j < Hop; j++)
        {
            var index = (basePos + j) & OlaMask;
            fifo[(writePos + j) & FifoMask] = ola[index] * Cola;
            ola[index] = 0f;
        }

        _fifoCount[channel] = count + Hop;
        _olaPos[channel] = (basePos + Hop) & OlaMask;
    }

    private static float[][] Allocate(int channels, int length)
    {
        var arrays = new float[channels][];
        for (var channel = 0; channel < channels; channel++)
        {
            arrays[channel] = new float[length];
        }

        return arrays;
    }

    /// <summary>Периодическое окно Ханна (для COLA с шагом N/4).</summary>
    private static float[] BuildWindow()
    {
        var window = new float[N];
        for (var j = 0; j < N; j++)
        {
            window[j] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * j / N));
        }

        return window;
    }

    /// <summary>
    /// Нормировка анализа/синтеза: Σ w² через hop сэмплов (COLA при N/4,
    /// для Ханна = 1.5). Обратная величина возвращает сигнал к единичному.
    /// </summary>
    private static float ComputeCola()
    {
        var sum = 0f;
        for (var k = 0; k < N; k += Hop)
        {
            sum += Window[k] * Window[k];
        }

        return 1f / sum;
    }
}
