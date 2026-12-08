namespace Parrhesia.Audio.Effects;

/// <summary>
/// Сборка <see cref="FxSettings"/> из модели узла (включённые эффекторы +
/// значения параметров каталога). Вызывается вне RT: UI-поток или старт движка.
/// </summary>
public static class FxSettingsBuilder
{
    public static FxSettings Build(
        IReadOnlyDictionary<string, bool> enabled,
        IReadOnlyDictionary<string, float> parameters,
        int sampleRate)
    {
        ArgumentNullException.ThrowIfNull(enabled);

        // До старта движка частоты нет: коэффициенты не посчитать.
        if (sampleRate <= 0)
        {
            return FxSettings.Empty;
        }

        var eqOn = IsOn(enabled, FxIds.Eq);
        var compOn = IsOn(enabled, FxIds.Comp);
        var gateOn = IsOn(enabled, FxIds.Gate);

        // Strength 0 — полный bypass денойзера (без латентности).
        var denoiseStrength = FxParamCatalog.Get(parameters, FxParamCatalog.DenoiseStrength);
        var denoise = IsOn(enabled, FxIds.Denoise) && denoiseStrength > 0f
            ? DenoiseSettings.From(denoiseStrength)
            : null;

        if (!eqOn && !compOn && !gateOn && denoise is null)
        {
            return FxSettings.Empty;
        }

        BiquadCoefficients[] eq = [];
        if (eqOn)
        {
            eq = new BiquadCoefficients[FxParamCatalog.EqBandCount];
            for (var band = 0; band < eq.Length; band++)
            {
                eq[band] = BiquadCoefficients.Peak(
                    sampleRate,
                    FxParamCatalog.Get(parameters, FxParamCatalog.EqFreq(band)),
                    FxParamCatalog.Get(parameters, FxParamCatalog.EqGain(band)),
                    FxParamCatalog.Get(parameters, FxParamCatalog.EqQ(band)));
            }
        }

        var compressor = compOn
            ? CompressorSettings.From(
                sampleRate,
                FxParamCatalog.Get(parameters, FxParamCatalog.CompThreshold),
                FxParamCatalog.Get(parameters, FxParamCatalog.CompRatio),
                FxParamCatalog.Get(parameters, FxParamCatalog.CompAttack),
                FxParamCatalog.Get(parameters, FxParamCatalog.CompRelease),
                FxParamCatalog.Get(parameters, FxParamCatalog.CompKnee),
                FxParamCatalog.Get(parameters, FxParamCatalog.CompMakeup))
            : null;

        var gate = gateOn
            ? GateSettings.From(
                sampleRate,
                FxParamCatalog.Get(parameters, FxParamCatalog.GateThreshold),
                FxParamCatalog.Get(parameters, FxParamCatalog.GateAttack),
                FxParamCatalog.Get(parameters, FxParamCatalog.GateHold),
                FxParamCatalog.Get(parameters, FxParamCatalog.GateRelease))
            : null;

        return new FxSettings(eq, compressor, gate, denoise);
    }

    private static bool IsOn(IReadOnlyDictionary<string, bool> enabled, string fxId) =>
        enabled.TryGetValue(fxId, out var on) && on;
}
