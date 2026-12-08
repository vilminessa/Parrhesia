namespace Parrhesia.Audio.Effects;

/// <summary>
/// RT-сторона цепочки эффекторов узла: состояние фильтров/динамики и
/// атомарно-свопаемые настройки. <see cref="Configure"/> вызывается с UI-потока
/// и только подменяет ссылку на снимок настроек — состояние НЕ трогается
/// (без кликов и гонок). <see cref="Process"/> читает снимок один раз на блок.
/// </summary>
public sealed class FxProcessor
{
    private readonly int _channels;

    /// <summary>Состояние EQ: [полоса][канал] (полосы × каналы аллоцируются здесь).</summary>
    private readonly BiquadState[][] _eqStates;

    private readonly CompressorState _compressorState = new();
    private readonly GateState _gateState = new();
    private readonly DenoiseState _denoiseState;
    private FxSettings _settings;

    public FxProcessor(int channels, FxSettings settings)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);
        ArgumentNullException.ThrowIfNull(settings);

        _channels = channels;
        _settings = settings;
        _denoiseState = new DenoiseState(channels);
        _eqStates = new BiquadState[FxParamCatalog.EqBandCount][];
        for (var band = 0; band < _eqStates.Length; band++)
        {
            _eqStates[band] = new BiquadState[channels];
        }
    }

    /// <summary>
    /// Латентность текущей цепочки в сэмплах (для компенсации рёбер):
    /// volatile-чтение снимка, 0 если денойзера в цепочке нет.
    /// </summary>
    public int LatencySamples =>
        Volatile.Read(ref _settings).Denoise?.LatencySamples ?? 0;

    /// <summary>
    /// Подменяет настройки (UI-поток). Снимок неизменяем, состояния фильтров
    /// сохраняются: следующая обработка пойдёт с новыми коэффициентами.
    /// </summary>
    public void Configure(FxSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Volatile.Write(ref _settings, settings);
    }

    /// <summary>Обрабатывает interleaved-блок (frames × channels) на месте, RT-safe.</summary>
    public void Process(Span<float> buffer, int frames)
    {
        var settings = Volatile.Read(ref _settings);
        if (settings.IsEmpty || frames <= 0)
        {
            return;
        }

        var usable = Math.Min(frames, buffer.Length / _channels);
        if (usable <= 0)
        {
            return;
        }

        // 1. Денойзер (STFT) первым: чистит вход до EQ и динамики.
        if (settings.Denoise is { } denoise)
        {
            _denoiseState.Process(buffer, usable, denoise);
        }

        // 2. EQ: каждая полоса по своему состоянию на канал.
        var bands = Math.Min(settings.EqBands.Length, _eqStates.Length);
        for (var band = 0; band < bands; band++)
        {
            var coefficients = settings.EqBands[band];
            var states = _eqStates[band];
            for (var frame = 0; frame < usable; frame++)
            {
                var index = frame * _channels;
                for (var channel = 0; channel < _channels; channel++)
                {
                    buffer[index + channel] = coefficients.Process(buffer[index + channel], ref states[channel]);
                }
            }
        }

        // 3. Компрессор, затем 4. гейт.
        settings.Compressor?.Process(buffer, usable, _channels, _compressorState);
        settings.Gate?.Process(buffer, usable, _channels, _gateState);
    }
}
