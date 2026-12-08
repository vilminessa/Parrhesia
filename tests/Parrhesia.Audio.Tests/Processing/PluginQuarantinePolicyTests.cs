using Parrhesia.Audio.Processing;

namespace Parrhesia.Audio.Tests.Processing;

/// <summary>Х-волна: чистая политика карантина ядовитых модулей (зависания, таймауты, крэши).</summary>
public class PluginQuarantinePolicyTests
{
    private const string Sig = @"1|C:\plugins\freq.vst3|com.example.freq";
    private const int AccessViolation = unchecked((int)0xC0000005);

    [Fact]
    public void ThreeHangs_Quarantine()
    {
        var policy = new PluginQuarantinePolicy();

        for (var i = 1; i < PluginQuarantinePolicy.FailureThreshold; i++)
        {
            Assert.False(
                policy.RegisterFailure(Sig, PluginFailureKind.Hang),
                $"зависание {i} не должно карантинить");
            Assert.False(policy.IsQuarantined(Sig));
        }

        Assert.True(policy.RegisterFailure(Sig, PluginFailureKind.Hang));
        Assert.True(policy.IsQuarantined(Sig));
        Assert.Equal(PluginQuarantinePolicy.FailureThreshold, policy.FailureCount(Sig));
        Assert.Equal(PluginFailureKind.Hang, policy.LastFailureKind(Sig));
    }

    [Fact]
    public void ThreeCrashes_Quarantine_KeepsExitCode()
    {
        // Крэш при спавне (AV) копится тем же счётчиком, что и зависания;
        // код выхода последнего отказа сохраняется для текста ошибки.
        var policy = new PluginQuarantinePolicy();

        Assert.False(policy.RegisterFailure(Sig, PluginFailureKind.Crash, AccessViolation));
        Assert.False(policy.RegisterFailure(Sig, PluginFailureKind.Crash, AccessViolation));
        Assert.False(policy.IsQuarantined(Sig));

        Assert.True(policy.RegisterFailure(Sig, PluginFailureKind.Crash, AccessViolation));
        Assert.True(policy.IsQuarantined(Sig));
        Assert.Equal(PluginFailureKind.Crash, policy.LastFailureKind(Sig));
        Assert.Equal(AccessViolation, policy.LastExitCode(Sig));

        // Сброс (успех/ручной рестарт): и счётчик, и причина очищены.
        policy.RegisterSuccess(Sig);
        Assert.False(policy.IsQuarantined(Sig));
        Assert.Equal(0, policy.FailureCount(Sig));
        Assert.Null(policy.LastFailureKind(Sig));
        Assert.Equal(0, policy.LastExitCode(Sig));
    }

    [Fact]
    public void TimeoutAndHang_ShareThreshold()
    {
        // Порог общий: 2 зависания + таймаут =3 отказа подряд → карантин.
        var policy = new PluginQuarantinePolicy();
        policy.RegisterFailure(Sig, PluginFailureKind.Hang);
        policy.RegisterFailure(Sig, PluginFailureKind.Hang);

        Assert.True(policy.RegisterFailure(Sig, PluginFailureKind.Timeout));
        Assert.True(policy.IsQuarantined(Sig));
        Assert.Equal(PluginFailureKind.Timeout, policy.LastFailureKind(Sig));
    }

    [Fact]
    public void Success_ResetsFailures()
    {
        var policy = new PluginQuarantinePolicy();
        policy.RegisterFailure(Sig, PluginFailureKind.Crash, AccessViolation);
        policy.RegisterFailure(Sig, PluginFailureKind.Crash, AccessViolation);
        policy.RegisterSuccess(Sig);

        Assert.Equal(0, policy.FailureCount(Sig));
        Assert.False(policy.IsQuarantined(Sig));

        // После сброса порог копится заново.
        policy.RegisterFailure(Sig, PluginFailureKind.Crash, AccessViolation);
        Assert.False(policy.IsQuarantined(Sig));
    }

    [Fact]
    public void ManualReset_LiftsQuarantine()
    {
        var policy = new PluginQuarantinePolicy();
        for (var i = 0; i < PluginQuarantinePolicy.FailureThreshold; i++)
        {
            policy.RegisterFailure(Sig, PluginFailureKind.Hang);
        }

        Assert.True(policy.IsQuarantined(Sig));

        policy.RegisterManualReset(Sig);

        Assert.False(policy.IsQuarantined(Sig));
        Assert.Equal(0, policy.FailureCount(Sig));
    }

    [Fact]
    public void Signatures_AreIndependent()
    {
        const string other = @"1|C:\plugins\other.vst3|com.example.other";
        var policy = new PluginQuarantinePolicy();
        for (var i = 0; i < PluginQuarantinePolicy.FailureThreshold; i++)
        {
            policy.RegisterFailure(Sig, PluginFailureKind.Hang);
        }

        Assert.True(policy.IsQuarantined(Sig));
        Assert.False(policy.IsQuarantined(other));
        Assert.Equal(0, policy.FailureCount(other));

        policy.RegisterManualReset(other); // сброс чужой сигнатуры эту не трогает
        Assert.True(policy.IsQuarantined(Sig));
    }
}
