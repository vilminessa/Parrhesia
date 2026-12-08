using Parrhesia.Audio.Processing;

namespace Parrhesia.Audio.Tests.Processing;

/// <summary>Х-волна: чистая политика карантина зависших в process() модулей.</summary>
public class PluginQuarantinePolicyTests
{
    private const string Sig = @"1|C:\plugins\freq.vst3|com.example.freq";

    [Fact]
    public void ThreeHangs_Quarantine()
    {
        var policy = new PluginQuarantinePolicy();

        for (var i = 1; i < PluginQuarantinePolicy.HangThreshold; i++)
        {
            Assert.False(policy.RegisterHang(Sig), $"зависание {i} не должно карантинить");
            Assert.False(policy.IsQuarantined(Sig));
        }

        Assert.True(policy.RegisterHang(Sig));
        Assert.True(policy.IsQuarantined(Sig));
        Assert.Equal(PluginQuarantinePolicy.HangThreshold, policy.HangCount(Sig));
    }

    [Fact]
    public void Success_ResetsHangs()
    {
        var policy = new PluginQuarantinePolicy();
        policy.RegisterHang(Sig);
        policy.RegisterHang(Sig);
        policy.RegisterSuccess(Sig);

        Assert.Equal(0, policy.HangCount(Sig));
        Assert.False(policy.IsQuarantined(Sig));

        // После сброса порог копится заново.
        policy.RegisterHang(Sig);
        Assert.False(policy.IsQuarantined(Sig));
    }

    [Fact]
    public void ManualReset_LiftsQuarantine()
    {
        var policy = new PluginQuarantinePolicy();
        for (var i = 0; i < PluginQuarantinePolicy.HangThreshold; i++)
        {
            policy.RegisterHang(Sig);
        }

        Assert.True(policy.IsQuarantined(Sig));

        policy.RegisterManualReset(Sig);

        Assert.False(policy.IsQuarantined(Sig));
        Assert.Equal(0, policy.HangCount(Sig));
    }

    [Fact]
    public void Signatures_AreIndependent()
    {
        const string other = @"1|C:\plugins\other.vst3|com.example.other";
        var policy = new PluginQuarantinePolicy();
        for (var i = 0; i < PluginQuarantinePolicy.HangThreshold; i++)
        {
            policy.RegisterHang(Sig);
        }

        Assert.True(policy.IsQuarantined(Sig));
        Assert.False(policy.IsQuarantined(other));
        Assert.Equal(0, policy.HangCount(other));

        policy.RegisterManualReset(other); // сброс чужой сигнатуры эту не трогает
        Assert.True(policy.IsQuarantined(Sig));
    }
}
