namespace Parrhesia.Audio.Effects;

/// <summary>
/// Готовые к работе настройки цепочки эффекторов узла: коэффициенты EQ-полос
/// и настройки динамики/денойзера. Неизменяемый снимок: собирается вне RT
/// (<see cref="FxSettingsBuilder"/>), читается RT один раз на блок.
/// Порядок обработки в FxProcessor: Denoise → EQ → Compressor → Gate
/// (Denoise первым: подавляем шум до динамической обработки).
/// </summary>
public sealed record FxSettings(
    BiquadCoefficients[] EqBands,
    CompressorSettings? Compressor,
    GateSettings? Gate,
    DenoiseSettings? Denoise = null)
{
    /// <summary>Пустая цепочка: обработки нет (passthrough).</summary>
    public static readonly FxSettings Empty = new([], null, null);

    /// <summary>Ничего не включено — цепочку узла можно не публиковать.</summary>
    public bool IsEmpty => EqBands.Length == 0 && Compressor is null && Gate is null && Denoise is null;
}
