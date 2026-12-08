namespace Parrhesia.Audio.Engine;

/// <summary>
/// Д-волна: бэкофф авто-повтора старта движка, когда назначения есть, но ни
/// одно не открылось (устройство занято/переподключается/появилось позже).
/// Без повтора движок залипал «не запущен» до следующего события устройств.
/// Чистая логика без таймеров — тестируется отдельно от WASAPI.
/// </summary>
public sealed class SinkRetryPolicy
{
    /// <summary>Первый интервал повтора.</summary>
    public const int FirstDelayMs = 2_000;

    /// <summary>Потолок интервала (устройство может вернуться через минуты).</summary>
    public const int MaxDelayMs = 60_000;

    /// <summary>Текущий интервал до следующей попытки (0 — лестница в начале).</summary>
    public int DelayMs { get; private set; }

    /// <summary>Есть ли смысл повторять: нечего открывать — ждём событие, не таймер.</summary>
    public bool ShouldRetry(int planCount) => planCount > 0;

    /// <summary>Попытка не удалась: следующий интервал вдвое больше (с потолком).</summary>
    public void OnFailure() =>
        DelayMs = DelayMs == 0 ? FirstDelayMs : Math.Min(DelayMs * 2, MaxDelayMs);

    /// <summary>Движок стартовал: лестница сбрасывается.</summary>
    public void OnSuccess() => DelayMs = 0;

    /// <summary>Смена обстоятельств (устройства/граф): начинаем лестницу заново.</summary>
    public void Reset() => DelayMs = 0;
}
