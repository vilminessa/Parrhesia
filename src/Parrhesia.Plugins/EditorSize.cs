namespace Parrhesia.Plugins;

/// <summary>Пересчёт размера GUI плагина (пиксели) в DIP-размер окна WPF.</summary>
public static class EditorSize
{
    /// <summary>Минимальный DIP-размер окна (рамка и заголовок не должны схлопнуться).</summary>
    public const int MinDip = 120;

    /// <summary>
    /// Пиксели контента → DIP окна: делим на масштаб DPI (1.0 при недоступном/битом
    /// масштабе — NaN, 0, отрицательное), клампим снизу MinDip, округляем.
    /// </summary>
    public static (int Width, int Height) ToDip(int pixelWidth, int pixelHeight, double dpiScaleX, double dpiScaleY) =>
        (AxisToDip(pixelWidth, dpiScaleX), AxisToDip(pixelHeight, dpiScaleY));

    private static int AxisToDip(int pixels, double dpiScale)
    {
        if (pixels <= 0)
        {
            return MinDip;
        }

        var scale = dpiScale is > 0 and < double.PositiveInfinity ? dpiScale : 1.0;
        return Math.Max(MinDip, (int)Math.Round(pixels / scale));
    }
}
