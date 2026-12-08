using Parrhesia.Audio.Effects;

namespace Parrhesia.Audio.Tests.Effects;

/// <summary>Гейт: открытие по громкому, hold перед закрытием, короткая тишина не закрывает.</summary>
public class GateTests
{
    private const float ThresholdDb = -40f; // 0.01

    [Fact]
    public void From_HugeHold_ClampsInsteadOfOverflowing()
    {
        var settings = GateSettings.From(48000, -40f, 1f, float.MaxValue, 100f);
        Assert.Equal(480_000, settings.HoldSamples); // 10 с при 48 кГц
    }

    [Fact]
    public void OpensOnLoud_AfterBeingClosed()
    {
        var settings = new GateSettings(ThresholdDb, 0f, 0f, HoldSamples: 4);
        var state = new GateState { Envelope = 0f }; // старт закрытым

        var silence = new float[8];
        settings.Process(silence, frames: 8, channels: 1, state);
        Assert.Equal(0f, state.Envelope);

        var loud = new float[] { 0.5f };
        settings.Process(loud, frames: 1, channels: 1, state);

        Assert.Equal(1f, state.Envelope);
        Assert.Equal(0.5f, loud[0]);
    }

    [Fact]
    public void ClosesOnSilence_AfterHoldAndRelease()
    {
        var settings = new GateSettings(ThresholdDb, 0f, 0f, HoldSamples: 4);
        var state = new GateState();

        settings.Process(new float[] { 0.5f }, frames: 1, channels: 1, state); // открыт, hold=4
        Assert.Equal(1f, state.Envelope);
        Assert.Equal(4, state.Hold);

        // 4 кадра удержания, затем закрытие (release=0 — мгновенно).
        var silence = new float[8];
        settings.Process(silence, frames: 8, channels: 1, state);

        Assert.Equal(0f, state.Envelope);
        Assert.Equal(0, state.Hold);
    }

    [Fact]
    public void ShortSilence_WithinHold_StaysOpen()
    {
        var settings = new GateSettings(ThresholdDb, 0f, 0f, HoldSamples: 4);
        var state = new GateState();

        settings.Process(new float[] { 0.5f }, frames: 1, channels: 1, state); // hold=4
        settings.Process(new float[3], frames: 3, channels: 1, state);         // тишина < hold

        Assert.Equal(1f, state.Envelope);
        Assert.True(state.Hold > 0);
    }
}
