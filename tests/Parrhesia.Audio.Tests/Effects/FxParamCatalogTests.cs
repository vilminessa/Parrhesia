using Parrhesia.Audio.Effects;

namespace Parrhesia.Audio.Tests.Effects;

/// <summary>Каталог параметров: ключи из одного источника, дефолты, границы FxParamCatalog.Get.</summary>
public class FxParamCatalogTests
{
    [Fact]
    public void BuilderKeys_ExistInCatalog_WithDefaultValues()
    {
        var empty = new Dictionary<string, float>();
        foreach (var key in AllBuilderKeys())
        {
            var descriptor = Assert.Single(FxParamCatalog.All, d => d.Key == key);
            Assert.Equal(descriptor.Default, FxParamCatalog.Get(empty, key));
        }
    }

    [Fact]
    public void Catalog_HasExpectedShape()
    {
        Assert.Equal(FxParamCatalog.EqBandCount * 3, FxParamCatalog.ForFx(FxIds.Eq).Count());
        Assert.Equal(6, FxParamCatalog.ForFx(FxIds.Comp).Count());
        Assert.Equal(4, FxParamCatalog.ForFx(FxIds.Gate).Count());
        Assert.Equal(
            FxParamCatalog.All.Count,
            FxParamCatalog.All.Select(d => d.Key).Distinct().Count());
    }

    [Fact]
    public void Denoise_HasNoParameters_UntilDspSubWave()
    {
        // Чип и окно есть, но DSP денойзера — отдельная под-волна.
        Assert.Empty(FxParamCatalog.ForFx(FxIds.Denoise));
    }

    [Fact]
    public void Get_KnownKey_FallsBackToDefault_ForMissingAndNonFinite()
    {
        Assert.Equal(-18f, FxParamCatalog.Get(null, FxParamCatalog.CompThreshold));

        var parameters = new Dictionary<string, float>
        {
            [FxParamCatalog.CompThreshold] = float.NaN,
            [FxParamCatalog.CompRatio] = float.PositiveInfinity,
        };
        Assert.Equal(-18f, FxParamCatalog.Get(parameters, FxParamCatalog.CompThreshold));
        Assert.Equal(4f, FxParamCatalog.Get(parameters, FxParamCatalog.CompRatio));
    }

    [Fact]
    public void Get_UnknownKey_ReturnsValueOrZero()
    {
        Assert.Equal(0f, FxParamCatalog.Get(null, "nope"));

        var parameters = new Dictionary<string, float> { ["nope"] = 5f };
        Assert.Equal(5f, FxParamCatalog.Get(parameters, "nope"));
    }

    /// <summary>Все ключи, которые читает FxSettingsBuilder.</summary>
    private static List<string> AllBuilderKeys()
    {
        var keys = new List<string>();
        for (var band = 0; band < FxParamCatalog.EqBandCount; band++)
        {
            keys.Add(FxParamCatalog.EqFreq(band));
            keys.Add(FxParamCatalog.EqGain(band));
            keys.Add(FxParamCatalog.EqQ(band));
        }

        keys.AddRange(
        [
            FxParamCatalog.CompThreshold,
            FxParamCatalog.CompRatio,
            FxParamCatalog.CompAttack,
            FxParamCatalog.CompRelease,
            FxParamCatalog.CompKnee,
            FxParamCatalog.CompMakeup,
            FxParamCatalog.GateThreshold,
            FxParamCatalog.GateAttack,
            FxParamCatalog.GateHold,
            FxParamCatalog.GateRelease,
        ]);

        return keys;
    }
}
