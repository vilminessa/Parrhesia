using Parrhesia.Plugins;

namespace Parrhesia.Plugins.Tests;

/// <summary>
/// Х-волна: сторож process(). Проверяется чистая часть по инъекции времени
/// (тесты не спят и не зависят от системных часов); поток-монитор в тестовых
/// экземплярах получает no-op fatal и не может уронить тестовый процесс.
/// </summary>
public class ProcessWatchdogTests
{
    private static ProcessWatchdog Create(Func<long> clock) =>
        new("тест", clock, log: static _ => { }, fatal: static _ => { });

    [Fact]
    public void IsStuck_AfterArmAndThreshold_True()
    {
        var now = 1_000L;
        var watchdog = Create(() => now);
        watchdog.Arm();

        Assert.False(watchdog.IsStuck(now));
        Assert.False(watchdog.IsStuck(now + ProcessWatchdog.TimeoutTicks - 1));
        Assert.True(watchdog.IsStuck(now + ProcessWatchdog.TimeoutTicks));

        watchdog.Disarm();
    }

    [Fact]
    public void IsStuck_AfterDisarm_False()
    {
        var now = 1_000L;
        var watchdog = Create(() => now);
        watchdog.Arm();
        watchdog.Disarm();

        Assert.False(watchdog.IsStuck(now + ProcessWatchdog.TimeoutTicks * 10));
    }

    [Fact]
    public void IsStuck_WithoutArm_False()
    {
        var watchdog = Create(() => 1_000L);

        Assert.False(watchdog.IsStuck(1_000L + ProcessWatchdog.TimeoutTicks * 10));
    }

    [Fact]
    public void Arm_Again_ResetsCountdown()
    {
        var now = 1_000L;
        var watchdog = Create(() => now);
        watchdog.Arm();

        now += ProcessWatchdog.TimeoutTicks - 1;
        Assert.False(watchdog.IsStuck(now));

        // Повторный взвод (следующий блок) начинает отсчёт заново.
        watchdog.Arm();
        Assert.False(watchdog.IsStuck(now + ProcessWatchdog.TimeoutTicks - 1));
        Assert.True(watchdog.IsStuck(now + ProcessWatchdog.TimeoutTicks));

        watchdog.Disarm();
    }
}
