namespace Parrhesia.Audio.Effects;

/// <summary>
/// Стабильные id собственных эффекторов пульта. Контракт с моделью
/// (<c>AudioNode.FxEnabled</c>/<c>FxParams</c>), сериализацией профиля и UI
/// (FxInfo ссылается на эти константы).
/// </summary>
public static class FxIds
{
    public const string Eq = "eq";
    public const string Comp = "comp";
    public const string Gate = "gate";
    public const string Denoise = "denoise";
}
