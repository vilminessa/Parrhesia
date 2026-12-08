namespace Parrhesia.Plugins.Tests;

/// <summary>
/// EditorSize: пересчёт размера GUI плагина (пиксели) в DIP окна WPF,
/// кламп минимального размера и устойчивость к битому масштабу DPI.
/// </summary>
public class EditorSizeTests
{
    [Fact]
    public void ToDip_ScaleOne_KeepsSize()
    {
        Assert.Equal((950, 570), EditorSize.ToDip(950, 570, 1.0, 1.0));
    }

    [Fact]
    public void ToDip_Scale15_Rounds()
    {
        // 950 / 1.5 = 633.33… → 633; 570 / 1.5 = 380.
        Assert.Equal((633, 380), EditorSize.ToDip(950, 570, 1.5, 1.5));
    }

    [Fact]
    public void ToDip_Scale2_HalvesSize()
    {
        Assert.Equal((475, 285), EditorSize.ToDip(950, 570, 2.0, 2.0));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void ToDip_BrokenScale_TreatedAsOne(double scale)
    {
        Assert.Equal((950, 570), EditorSize.ToDip(950, 570, scale, scale));
    }

    [Fact]
    public void ToDip_TinyContent_ClampsToMin()
    {
        Assert.Equal((EditorSize.MinDip, EditorSize.MinDip), EditorSize.ToDip(10, 10, 1.0, 1.0));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-100, -50)]
    public void ToDip_NonPositiveSize_ReturnsMin(int width, int height)
    {
        Assert.Equal((EditorSize.MinDip, EditorSize.MinDip), EditorSize.ToDip(width, height, 1.0, 1.0));
    }
}
