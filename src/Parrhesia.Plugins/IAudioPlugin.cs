using Parrhesia.Core.Graph;

namespace Parrhesia.Plugins;

/// <summary>
/// Экземпляр аудио-плагина (CLAP/VST3) в обобщённом виде хоста.
/// Реализации живут в этом проекте; граф и движок видят только интерфейс.
/// Контракт потоков: Prepare/SetState/GetState/Dispose — вне аудио-потока;
/// Process вызывается только из аудио-потока и не должен блокироваться/аллоцировать.
/// </summary>
public interface IAudioPlugin : IDisposable
{
    /// <summary>Отображаемое имя плагина.</summary>
    string Name { get; }

    /// <summary>Задержка, которую плагин вносит (в кадрах — для компенсации в графе).</summary>
    int LatencySamples { get; }

    /// <summary>
    /// Подготовить/переподготовить экземпляр под формат движка.
    /// Вызывается вне аудио-потока; после — Process может работать с blocks до maxBlockFrames.
    /// </summary>
    void Prepare(int sampleRate, int maxBlockFrames, int channels);

    /// <summary>
    /// Обработать блок interleaved in-place (frames × channels сэмплов).
    /// Аудио-поток; аллокации и блокировки запрещены.
    /// </summary>
    void Process(Span<float> interleaved, int frames);

    /// <summary>Снять состояние плагина (null — плагин не умеет state).</summary>
    byte[]? GetState();

    /// <summary>Восстановить состояние (null — сброс к дефолту).</summary>
    void SetState(byte[]? state);
}

/// <summary>Описание плагина, найденное сканером.</summary>
public sealed record PluginDescriptor(
    PluginFormat Format,
    string Path,
    string PluginId,
    string Name);

/// <summary>Ошибка загрузки/инициализации плагина (плагин битой, нет модуля и т.п.).</summary>
public class PluginLoadException : Exception // не запечатан: T1-подклассы классификации отказов
{
    public PluginLoadException(string message)
        : base(message)
    {
    }

    public PluginLoadException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>
    /// Отказ вызван смертью/зависанием процесса-исполнителя (модуль ядовит:
    /// карантин после нескольких повторов), а не ошибкой окружения (нет
    /// модуля, битые данные, занятое устройство) — те ретраятся как раньше.
    /// </summary>
    public virtual bool IsProcessFailure => false;
}

/// <summary>
/// S T1: исполнитель НЕ ПОДГОТОВИЛСЯ за таймаут (модуль завис при загрузке —
/// класс Clear). Ретраи по такой ошибке идут терпеливо (раз в минуты),
/// в отличие от быстрых падений; повторные таймауты ведут в карантин.
/// </summary>
public sealed class PluginSpawnTimeoutException : PluginLoadException
{
    public PluginSpawnTimeoutException(string message)
        : base(message)
    {
    }

    public override bool IsProcessFailure => true;
}

/// <summary>
/// Ребёнок-исполнитель аномально умер при загрузке (access violation, CLR
/// abort и т.п. — ненулевой код выхода). В отличие от штатной ошибки
/// загрузки (<see cref="PluginHostExitCodes.LoadFailed"/>), это яд: повторные
/// смерти одного модуля отправляют его в карантин.
/// </summary>
public sealed class PluginProcessCrashException : PluginLoadException
{
    public PluginProcessCrashException(string message, int exitCode)
        : base(message)
    {
        ExitCode = exitCode;
    }

    /// <summary>Код выхода умершего процесса (как int Windows, напр. 0xC0000005).</summary>
    public int ExitCode { get; }

    public override bool IsProcessFailure => true;
}

/// <summary>
/// Коды выхода процесса-исполнителя (контракт хост↔ребёнок): хост отличает
/// штатную ошибку загрузки от крэша процесса по коду.
/// </summary>
public static class PluginHostExitCodes
{
    /// <summary>
    /// Загрузка/подготовка плагина завершилась штатной ошибкой (исключение
    /// поймано в исполнителе, stderr содержит причину): это НЕ смерть
    /// процесса — карантин не включается, ретрай обычный.
    /// </summary>
    public const int LoadFailed = 3;
}
