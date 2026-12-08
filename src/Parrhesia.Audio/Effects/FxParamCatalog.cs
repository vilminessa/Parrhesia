namespace Parrhesia.Audio.Effects;

/// <summary>
/// Описание одного параметра эффектора: плоский ключ каталога, подпись,
/// диапазон и дефолт. Единый источник для DSP (значения) и UI (ползунки).
/// </summary>
public sealed record FxParamDescriptor(
    string FxId,
    string Key,
    string Label,
    float Min,
    float Max,
    float Default,
    string Unit = "",
    bool Logarithmic = false);

/// <summary>
/// Каталог параметров собственных эффекторов: ключи, дефолты и диапазоны.
/// Параметры узла лежат в <c>AudioNode.FxParams</c> плоскими ключами
/// ("eq.0.freq"); отсутствие ключа = дефолт каталога.
/// </summary>
public static class FxParamCatalog
{
    /// <summary>Число полос EQ (фиксировано каталогом; то же у DSP и UI).</summary>
    public const int EqBandCount = 4;

    // ── Ключи параметров: единственный источник строк ──────────────────

    /// <summary>Ключ частоты полосы EQ (band с нуля).</summary>
    public static string EqFreq(int band) => $"eq.{band}.freq";

    /// <summary>Ключ усиления полосы EQ (band с нуля).</summary>
    public static string EqGain(int band) => $"eq.{band}.gain";

    /// <summary>Ключ добротности полосы EQ (band с нуля).</summary>
    public static string EqQ(int band) => $"eq.{band}.q";

    public const string CompThreshold = "comp.threshold";
    public const string CompRatio = "comp.ratio";
    public const string CompAttack = "comp.attack";
    public const string CompRelease = "comp.release";
    public const string CompKnee = "comp.knee";
    public const string CompMakeup = "comp.makeup";

    public const string GateThreshold = "gate.threshold";
    public const string GateAttack = "gate.attack";
    public const string GateHold = "gate.hold";
    public const string GateRelease = "gate.release";

    /// <summary>Сила подавления денойзера 0..1 (0 — полный bypass).</summary>
    public const string DenoiseStrength = "denoise.strength";

    // ── Каталог ────────────────────────────────────────────────────────

    /// <summary>Дефолты EQ-полос (частота в Гц): полосы 1..4.</summary>
    private static readonly float[] EqFrequencies = [100f, 500f, 2000f, 8000f];

    private static readonly FxParamDescriptor[] Descriptors = Build();

    private static readonly Dictionary<string, FxParamDescriptor> ByKey =
        Descriptors.ToDictionary(static d => d.Key);

    /// <summary>Все параметры всех эффекторов в порядке отображения.</summary>
    public static readonly IReadOnlyList<FxParamDescriptor> All = Descriptors;

    /// <summary>
    /// Значение параметра из словаря узла либо дефолт каталога.
    /// Известный ключ: конечное значение, иначе (ключа нет, NaN/±∞) — Default.
    /// Неизвестный ключ: конечное значение, иначе 0 (дефолта нет).
    /// </summary>
    public static float Get(IReadOnlyDictionary<string, float>? parameters, string key)
    {
        if (parameters is not null &&
            parameters.TryGetValue(key, out var value) &&
            float.IsFinite(value))
        {
            return value;
        }

        return ByKey.TryGetValue(key, out var descriptor) ? descriptor.Default : 0f;
    }

    /// <summary>Параметры одного эффектора (для окна настроек).</summary>
    public static IEnumerable<FxParamDescriptor> ForFx(string fxId) =>
        Descriptors.Where(d => d.FxId == fxId);

    private static FxParamDescriptor[] Build()
    {
        var list = new List<FxParamDescriptor>();
        for (var band = 0; band < EqBandCount; band++)
        {
            var number = band + 1;
            list.Add(new FxParamDescriptor(FxIds.Eq, EqFreq(band), $"Полоса {number}: частота", 20f, 20000f, EqFrequencies[band], "Гц", Logarithmic: true));
            list.Add(new FxParamDescriptor(FxIds.Eq, EqGain(band), $"Полоса {number}: усиление", -24f, 24f, 0f, "дБ"));
            list.Add(new FxParamDescriptor(FxIds.Eq, EqQ(band), $"Полоса {number}: добротность", 0.1f, 10f, 0.7f));
        }

        list.Add(new FxParamDescriptor(FxIds.Comp, CompThreshold, "Порог", -60f, 0f, -18f, "дБ"));
        list.Add(new FxParamDescriptor(FxIds.Comp, CompRatio, "Сжатие", 1f, 20f, 4f));
        list.Add(new FxParamDescriptor(FxIds.Comp, CompAttack, "Атака", 0.1f, 200f, 10f, "мс"));
        list.Add(new FxParamDescriptor(FxIds.Comp, CompRelease, "Восстановление", 10f, 1000f, 120f, "мс"));
        list.Add(new FxParamDescriptor(FxIds.Comp, CompKnee, "Колено", 0f, 24f, 6f, "дБ"));
        list.Add(new FxParamDescriptor(FxIds.Comp, CompMakeup, "Компенсация", -12f, 12f, 0f, "дБ"));

        list.Add(new FxParamDescriptor(FxIds.Gate, GateThreshold, "Порог", -90f, 0f, -50f, "дБ"));
        list.Add(new FxParamDescriptor(FxIds.Gate, GateAttack, "Атака", 0.1f, 50f, 2f, "мс"));
        list.Add(new FxParamDescriptor(FxIds.Gate, GateHold, "Удержание", 0f, 500f, 60f, "мс"));
        list.Add(new FxParamDescriptor(FxIds.Gate, GateRelease, "Восстановление", 10f, 1000f, 120f, "мс"));

        list.Add(new FxParamDescriptor(FxIds.Denoise, DenoiseStrength, "Сила подавления", 0f, 1f, 0.5f, "%"));

        return [.. list];
    }
}
