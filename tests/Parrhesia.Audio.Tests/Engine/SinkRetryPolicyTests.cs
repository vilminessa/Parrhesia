using Parrhesia.Audio.Engine;

namespace Parrhesia.Audio.Tests.Engine;

/// <summary>
/// Д-волна: бэкофф авто-повтора старта движка, когда ни одно назначение не
/// открылось (устройство занято/переподключается) — без повтора движок
/// залипал до следующего события устройств.
/// </summary>
public class SinkRetryPolicyTests
{
    [Fact]
    public void FirstFailure_TwoSeconds()
    {
        var policy = new SinkRetryPolicy();

        policy.OnFailure();

        Assert.Equal(2_000, policy.DelayMs);
    }

    [Fact]
    public void RepeatedFailures_DoubleUpToCap()
    {
        var policy = new SinkRetryPolicy();

        var delays = new List<int>();
        for (var i = 0; i < 8; i++)
        {
            policy.OnFailure();
            delays.Add(policy.DelayMs);
        }

        Assert.Equal([2_000, 4_000, 8_000, 16_000, 32_000, 60_000, 60_000, 60_000], delays);
    }

    [Fact]
    public void Success_ResetsToFirstDelay()
    {
        var policy = new SinkRetryPolicy();
        policy.OnFailure();
        policy.OnFailure();
        Assert.Equal(4_000, policy.DelayMs);

        policy.OnSuccess();
        Assert.Equal(0, policy.DelayMs);

        policy.OnFailure();
        Assert.Equal(2_000, policy.DelayMs); // после успеха лестница с начала
    }

    [Fact]
    public void NoPlans_NoRetry()
    {
        var policy = new SinkRetryPolicy();

        // Нечего открывать (нет назначений с привязкой) — крутить таймер
        // бессмысленно: ждём событие устройств/графа.
        Assert.False(policy.ShouldRetry(planCount: 0));
        Assert.True(policy.ShouldRetry(planCount: 1));
    }
}
