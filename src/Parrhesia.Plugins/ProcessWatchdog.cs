using System.Diagnostics;

namespace Parrhesia.Plugins;

/// <summary>
/// Сторож аудио-вызова process() (Х-волна): плагин может зависнуть ВНУТРИ
/// нативного process() — поток ребёнка застревает в вызове, heartbeat моста
/// молчит, но процесс жив и жжёт CPU. Хост видит «живого зависшего» и
/// перезапускает ребёнка по кругу (новый снова зависает). Сторож взводится
/// ВОКРУГ Process: по превышении порога пишет в лог и аварийно завершает
/// процесс (<see cref="Environment.FailFast(string)"/>) — хост видит смерть
/// ребёнка и пересоздаёт его штатным путём, а не ждёт мёртвого heartbeat.
/// Порог фиксирован: настройка в UI не нужна, зависание5 с — уже авария.
/// </summary>
public sealed class ProcessWatchdog
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>Порог зависания в тиках <see cref="Stopwatch.GetTimestamp"/>.</summary>
    public static long TimeoutTicks { get; } = (long)(Stopwatch.Frequency * Timeout.TotalSeconds);

    /// <summary>«Не взведён»: любое реальное время больше этого значения.</summary>
    private const long Disarmed = long.MinValue;

    private readonly string _pluginName;
    private readonly Func<long> _clock;
    private readonly Action<string> _log;
    private readonly Action<string> _fatal;

    private long _armedAt = Disarmed;

    /// <param name="pluginName">Имя плагина для сообщения (в лог и FailFast).</param>
    /// <param name="clock">Источник времени в тиках (тесты подменяют, чтобы не спать).</param>
    /// <param name="log">Куда писать сообщение о зависании (по умолчанию Trace).</param>
    /// <param name="fatal">Действие при зависании (по умолчанию FailFast; тесты подменяют).</param>
    public ProcessWatchdog(
        string pluginName,
        Func<long>? clock = null,
        Action<string>? log = null,
        Action<string>? fatal = null)
    {
        _pluginName = pluginName;
        _clock = clock ?? Stopwatch.GetTimestamp;
        _log = log ?? (static m => Trace.WriteLine(m));
        _fatal = fatal ?? Environment.FailFast;

        // Один фоновый поток на экземпляр: спит в ожидании взвода. Фоновый —
        // не держит процесс при штатном выходе.
        var monitor = new Thread(MonitorLoop)
        {
            IsBackground = true,
            Name = $"Parrhesia.Watchdog ({pluginName})",
        };
        monitor.Start();
    }

    /// <summary>Взводит сторож на время вызова process() (сбрасывает отсчёт).</summary>
    public void Arm() => Interlocked.Exchange(ref _armedAt, _clock());

    /// <summary>Снимает сторож: process() вернулся (в т.ч. исключением).</summary>
    public void Disarm() => Interlocked.Exchange(ref _armedAt, Disarmed);

    /// <summary>
    /// process() висит дольше порога с момента взвода. nowTicks — тики
    /// <see cref="Stopwatch.GetTimestamp"/>; тесты передают своё время.
    /// </summary>
    public bool IsStuck(long nowTicks)
    {
        var armedAt = Interlocked.Read(ref _armedAt);
        return armedAt != Disarmed && nowTicks - armedAt >= TimeoutTicks;
    }

    private void MonitorLoop()
    {
        while (true)
        {
            Thread.Sleep(100);
            if (!IsStuck(_clock()))
            {
                continue;
            }

            var message =
                $"[watchdog] process() висит >{Timeout.TotalSeconds:0} с " +
                $"(плагин «{_pluginName}») — аварийное завершение";
            _log(message);
            _fatal(message);
            return;
        }
    }
}
