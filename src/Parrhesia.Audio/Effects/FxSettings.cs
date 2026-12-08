namespace Parrhesia.Audio.Effects;

/// <summary>
/// Готовые к работе настройки цепочки эффекторов узла: коэффициенты EQ-полос
/// и настройки динамики. Неизменяемый снимок: собирается вне RT
/// (<see cref="FxSettingsBuilder"/>), читается RT один раз на блок.
/// </summary>
public sealed record FxSettings(
    BiquadCoefficients[] EqBands,
    CompressorSettings? Compressor,
    GateSettings? Gate)
{
    /// <summary>Пустая цепочка: обработки нет (passthrough).</summary>
    public static readonly FxSettings Empty = new([], null, null);

    /// <summary>Ничего не включено — цепочку узла можно не публиковать.</summary>
    public bool IsEmpty => EqBands.Length == 0 && Compressor is null && Gate is null;
}
