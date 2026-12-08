using System.Globalization;
using Parrhesia.Audio.Effects;

namespace Parrhesia.App.Views.Effects;

/// <summary>
/// Мост между дескриптором каталога и ползунком окна настроек: логарифмическая
/// шкала для частот и человеческие подписи значений (Гц/кГц, дБ со знаком, мс,
/// ratio, Q, проценты). Чистые функции без WPF — тестируются отдельно от окна.
/// </summary>
internal static class FxValueFormat
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>
    /// Значение параметра → позиция ползунка. Для <see cref="FxParamDescriptor.Logarithmic"/>
    /// шкала логарифмическая (позиция = log10), иначе прямая. Кламп в [Min, Max].
    /// </summary>
    public static double ToSlider(FxParamDescriptor d, float value)
    {
        var clamped = Math.Clamp(value, d.Min, d.Max);
        if (!CanLog(d))
        {
            return clamped;
        }

        return Math.Log10(clamped);
    }

    /// <summary>
    /// Позиция ползунка → значение параметра (обратная к <see cref="ToSlider"/>).
    /// Кламп в [Min, Max]; NaN-позиция даёт дефолт каталога.
    /// </summary>
    public static float FromSlider(FxParamDescriptor d, double position)
    {
        if (double.IsNaN(position))
        {
            return d.Default;
        }

        if (!CanLog(d))
        {
            return (float)Math.Clamp(position, d.Min, d.Max);
        }

        return (float)Math.Clamp(Math.Pow(10d, position), d.Min, d.Max);
    }

    /// <summary>Человеческая подпись значения: «1.2 кГц», «+3.0 дБ», «4.0:1», «0.70», «50%».</summary>
    public static string Value(FxParamDescriptor d, float value)
    {
        if (!float.IsFinite(value))
        {
            value = d.Default;
        }

        return d.Unit switch
        {
            "Гц" => value >= 1000f
                ? (value / 1000f).ToString("0.0", Inv) + " кГц"
                : value.ToString("0", Inv) + " Гц",
            "дБ" => value.ToString("+0.0;-0.0;+0.0", Inv) + " дБ",
            "мс" => value.ToString("0.#", Inv) + " мс",
            "%" => value.ToString("0", Inv) + "%",
            _ => Unitless(d, value),
        };
    }

    /// <summary>Лог-шкала осмысленна только при положительном диапазоне.</summary>
    private static bool CanLog(FxParamDescriptor d) =>
        d.Logarithmic && d.Min > 0f && d.Max > 0f;

    /// <summary>Параметры без единицы: ratio и Q узнаются по ключу каталога.</summary>
    private static string Unitless(FxParamDescriptor d, float value)
    {
        if (d.Key.EndsWith(".ratio", StringComparison.Ordinal))
        {
            return value.ToString("0.0", Inv) + ":1";
        }

        if (d.Key.EndsWith(".q", StringComparison.Ordinal))
        {
            return value.ToString("0.00", Inv);
        }

        var text = value.ToString("0.##", Inv);
        return d.Unit.Length == 0 ? text : text + " " + d.Unit;
    }
}
