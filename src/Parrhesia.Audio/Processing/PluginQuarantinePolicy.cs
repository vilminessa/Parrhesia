namespace Parrhesia.Audio.Processing;

/// <summary>
/// Карантин модулей (Х-волна): модуль, который несколько раз завис ВНУТРИ
/// process() (heartbeat молчит, процесс жив), больше не спавнится — иначе
/// хост бесконечно перезапускает «живого зависшего», сжигая CPU. Ключ —
/// сигнатура слота (<c>формат|путь|pluginId</c>): карантин общий для всех
/// слотов с тем же модулем. Снимается успешной загрузкой (модуль ожил после
/// смены версии/условий) или вручную («Перезапустить», смена слота).
/// Поток: фоновый синк и UI-рестарт; внутри — lock.
/// </summary>
public sealed class PluginQuarantinePolicy
{
    /// <summary>Сколько зависаний подряд отправляют модуль в карантин.</summary>
    public const int HangThreshold = 3;

    private readonly object _gate = new();
    private readonly Dictionary<string, int> _hangs = [];

    /// <summary>Учесть зависание; true — модуль теперь в карантине.</summary>
    public bool RegisterHang(string signature)
    {
        lock (_gate)
        {
            var count = _hangs.GetValueOrDefault(signature) + 1;
            _hangs[signature] = count;
            return count >= HangThreshold;
        }
    }

    /// <summary>Успешная загрузка/работа модуля: счётчик зависаний сброшен.</summary>
    public void RegisterSuccess(string signature)
    {
        lock (_gate)
        {
            _hangs.Remove(signature);
        }
    }

    /// <summary>Ручной сброс (кнопка «Перезапустить», смена слота) — снимает карантин.</summary>
    public void RegisterManualReset(string signature)
    {
        lock (_gate)
        {
            _hangs.Remove(signature);
        }
    }

    /// <summary>Модуль в карантине (спавнить бессмысленно — снова зависнет).</summary>
    public bool IsQuarantined(string signature)
    {
        lock (_gate)
        {
            return _hangs.GetValueOrDefault(signature) >= HangThreshold;
        }
    }

    /// <summary>Накопленное число зависаний сигнатуры (диагностика/сообщение).</summary>
    public int HangCount(string signature)
    {
        lock (_gate)
        {
            return _hangs.GetValueOrDefault(signature);
        }
    }
}
