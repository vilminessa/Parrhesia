using Parrhesia.App.Views.Effects;
using Parrhesia.Audio.Effects;

namespace Parrhesia.App.Tests.Views;

/// <summary>
/// Мост «дескриптор каталога ↔ ползунок»: лог-шкала частот, клампы диапазона
/// и человеческие подписи значений.
/// </summary>
public class FxValueFormatTests
{
    private static FxParamDescriptor Descriptor(string key) =>
        Assert.Single(FxParamCatalog.All, d => d.Key == key);

    [Theory]
    [InlineData(100f)]
    [InlineData(1000f)]
    [InlineData(8000f)]
    public void ToSlider_FromSlider_RoundTrip_ForLogFrequency(float hz)
    {
        var d = Descriptor(FxParamCatalog.EqFreq(0));
        Assert.True(d.Logarithmic);

        var position = FxValueFormat.ToSlider(d, hz);
        var back = FxValueFormat.FromSlider(d, position);

        Assert.InRange(back, hz * 0.999f, hz * 1.001f);
    }

    [Fact]
    public void LogScale_ToSlider_IsLog10_AndClamps()
    {
        var d = Descriptor(FxParamCatalog.EqFreq(0)); // 20 Гц..20 кГц
        Assert.Equal(Math.Log10(20), FxValueFormat.ToSlider(d, 1f), 6);
        Assert.Equal(Math.Log10(1000), FxValueFormat.ToSlider(d, 1000f), 6);
        Assert.Equal(Math.Log10(20000), FxValueFormat.ToSlider(d, 50000f), 6);
    }

    [Fact]
    public void LogScale_FromSlider_ClampsToDescriptorRange()
    {
        var d = Descriptor(FxParamCatalog.EqFreq(0));
        Assert.Equal(20f, FxValueFormat.FromSlider(d, -2), 3);
        Assert.Equal(20000f, FxValueFormat.FromSlider(d, 9), 3);
        Assert.Equal(1000f, FxValueFormat.FromSlider(d, 3), 3);
    }

    [Fact]
    public void LinearScale_ForCompThreshold_RoundTripsAndClamps()
    {
        var d = Descriptor(FxParamCatalog.CompThreshold); // -60..0 дБ
        Assert.False(d.Logarithmic);

        Assert.Equal(-18, FxValueFormat.ToSlider(d, -18f), 6);
        Assert.Equal(-18f, FxValueFormat.FromSlider(d, -18), 6);

        Assert.Equal(-60, FxValueFormat.ToSlider(d, -100f), 6);
        Assert.Equal(0, FxValueFormat.ToSlider(d, 5f), 6);
        Assert.Equal(-60f, FxValueFormat.FromSlider(d, -100), 6);
        Assert.Equal(0f, FxValueFormat.FromSlider(d, 100), 6);
    }

    [Fact]
    public void Value_FormatsFrequencyAsHzOrKHz()
    {
        var d = Descriptor(FxParamCatalog.EqFreq(0));
        Assert.Equal("123 Гц", FxValueFormat.Value(d, 123f));
        Assert.Equal("1.2 кГц", FxValueFormat.Value(d, 1200f));
        Assert.Equal("20.0 кГц", FxValueFormat.Value(d, 20000f));
    }

    [Fact]
    public void Value_FormatsDbWithSign()
    {
        var d = Descriptor(FxParamCatalog.CompMakeup); // дБ
        Assert.Equal("+3.0 дБ", FxValueFormat.Value(d, 3f));
        Assert.Equal("-3.0 дБ", FxValueFormat.Value(d, -3f));
        Assert.Equal("+0.0 дБ", FxValueFormat.Value(d, 0f));
    }

    [Fact]
    public void Value_FormatsMilliseconds()
    {
        var d = Descriptor(FxParamCatalog.CompAttack); // мс
        Assert.Equal("10 мс", FxValueFormat.Value(d, 10f));
        Assert.Equal("0.1 мс", FxValueFormat.Value(d, 0.1f));
        Assert.Equal("120 мс", FxValueFormat.Value(d, 120f));
    }

    [Fact]
    public void Value_FormatsRatioQAndPercent()
    {
        Assert.Equal("4.0:1", FxValueFormat.Value(Descriptor(FxParamCatalog.CompRatio), 4f));
        Assert.Equal("0.70", FxValueFormat.Value(Descriptor(FxParamCatalog.EqQ(0)), 0.7f));

        // Strength денойзера: проценты (каталог пополнит DSP под-волна).
        var strength = new FxParamDescriptor("denoise", "denoise.strength", "Сила", 0f, 100f, 50f, "%");
        Assert.Equal("50%", FxValueFormat.Value(strength, 50f));
    }

    [Fact]
    public void UnknownAndDefaultDescriptors_DoNotThrow()
    {
        var unknown = new FxParamDescriptor("mystery", "mystery.key", "Загадка", 0f, 1f, 0.5f);
        Assert.Equal("0.5", FxValueFormat.Value(unknown, 0.5f));
        Assert.Equal(0.5, FxValueFormat.ToSlider(unknown, 0.5f), 6);
        Assert.Equal(0.5, FxValueFormat.FromSlider(unknown, 0.5), 6);

        // Лог-дескриптор с нулевой нижней границей не должен падать на log10(0).
        var degenerate = new FxParamDescriptor(
            "mystery", "mystery.log", "Лог", 0f, 100f, 10f, "Гц", Logarithmic: true);
        Assert.Equal(0, FxValueFormat.ToSlider(degenerate, 0f), 6);
        Assert.Equal(50, FxValueFormat.FromSlider(degenerate, 50), 6);
        Assert.Equal("10 Гц", FxValueFormat.Value(degenerate, 10f));
    }
}
