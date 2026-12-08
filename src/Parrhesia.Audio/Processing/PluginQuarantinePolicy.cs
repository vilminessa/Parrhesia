namespace Parrhesia.Audio.Processing;

/// <summary>Природа «ядовитого» отказа модуля (карантин): процесс-исполнитель
/// завис или умер аномально. Обычные ошибки окружения (нет модуля, битые
/// данные, занятое устройство) сюда НЕ попадают.</summary>
public enum PluginFailureKind
{
    /// <summary>Завис ВНУТРИ process(): процесс жив, heartbeat молчит.</summary>
    Hang,

    /// <summary>Не уложился в spawn-timeout (завис при загрузке).</summary>
    Timeout,

    /// <summary>Ребёнок-исполнитель аномально умер при загрузке (AV, CLR abort и т.п.).</summary>
    Crash,
}

/// <summary>
/// Карантин модулей (Х-волна): модуль, который несколько раз подряд отказал
/// «ядовито» (завис ВНУТРИ process() с живым процессом; завис при загрузке
/// до spawn-timeout; аномально умер при загрузке с ненулевым кодом выхода),
/// больше не спавнится — иначе хост бесконечно перезапускает сломанный модуль,
/// сжигая CPU и засоряя лог. Ключ — сигнатура слота
/// (<c>формат|путь|pluginId</c>): карантин общий для всех слотов с тем же
/// модулем. Снимается успешной загрузкой (модуль ожил после смены
/// версии/условий) или вручную («Перезапустить», смена слота).
/// Поток: фоновый синк и UI-рестарт; внутри — lock.
/// </summary>
public sealed class PluginQuarantinePolicy
{
    /// <summary>Сколько ядовитых отказов подряд отправляют модуль в карантин.</summary>
    public const int FailureThreshold = 3;

    private readonly object _gate = new();
    private readonly Dictionary<string, Failure> _failures = [];

    /// <summary>Учёт отказа: сколько подряд и чем закончился последний (для сообщения).</summary>
    private readonly record struct Failure(int Count, PluginFailureKind Kind, int ExitCode);

    /// <summary>Учесть ядовитый отказ; true — модуль теперь в карантине.</summary>
    /// <param name="exitCode">Код выхода умершего ребёнка (0 — неизвестно/зависание).</param>
    public bool RegisterFailure(string signature, PluginFailureKind kind, int exitCode = 0)
    {
        lock (_gate)
        {
            var count = (_failures.TryGetValue(signature, out var previous) ? previous.Count : 0) + 1;
            _failures[signature] = new Failure(count, kind, exitCode);
            return count >= FailureThreshold;
        }
    }

    /// <summary>Успешная загрузка/работа модуля: счётчик отказов сброшен.</summary>
    public void RegisterSuccess(string signature)
    {
        lock (_gate)
        {
            _failures.Remove(signature);
        }
    }

    /// <summary>Ручной сброс (кнопка «Перезапустить», смена слота) — снимает карантин.</summary>
    public void RegisterManualReset(string signature)
    {
        lock (_gate)
        {
            _failures.Remove(signature);
        }
    }

    /// <summary>Модуль в карантине (спавнить бессмысленно — снова откажет).</summary>
    public bool IsQuarantined(string signature)
    {
        lock (_gate)
        {
            return _failures.GetValueOrDefault(signature).Count >= FailureThreshold;
        }
    }

    /// <summary>Накопленное число отказов подряд (диагностика/сообщение).</summary>
    public int FailureCount(string signature)
    {
        lock (_gate)
        {
            return _failures.GetValueOrDefault(signature).Count;
        }
    }

    /// <summary>Природа последнего отказа (null — отказов не было; для текста ошибки).</summary>
    public PluginFailureKind? LastFailureKind(string signature)
    {
        lock (_gate)
        {
            return _failures.TryGetValue(signature, out var failure) ? failure.Kind : null;
        }
    }

    /// <summary>Код выхода последнего аномально умершего ребёнка (0 — неизвестно; для текста ошибки).</summary>
    public int LastExitCode(string signature)
    {
        lock (_gate)
        {
            return _failures.TryGetValue(signature, out var failure) ? failure.ExitCode : 0;
        }
    }
}
