using Parrhesia.Audio.Effects;
using Parrhesia.Audio.Processing;
using Parrhesia.Core.Graph;

namespace Parrhesia.Audio.Tests.Effects;

/// <summary>
/// Синхронизация модели эффекторов с трактом на настоящих AudioGraph +
/// GraphProcessor (без устройств): включение меняет выход, выключение
/// возвращает исходный, правка одного узла не пересоздаёт цепочку соседа.
/// </summary>
public class FxChainManagerTests
{
    [Fact]
    public void EnablingCompressor_ChangesOutput_DisablingRestores()
    {
        var graph = new AudioGraph();
        var source = graph.AddNode("Вход", NodeKind.Source);
        var sink = graph.AddNode("Выход", NodeKind.Sink);
        graph.AddRoute(source.Id, sink.Id, out _);

        using var processor = new GraphProcessor(graph);
        processor.SetInput(source.Id, new ConstantInput(0.1f));
        using var manager = new FxChainManager(graph, processor);
        manager.SetSampleRate(48000);

        Assert.All(Process(processor, sink.Id), sample => Assert.Equal(0.1f, sample, 6));

        // Порог 0 дБ выше уровня -20 дБ: только makeup +6 дБ.
        graph.SetNodeFx(source.Id, FxIds.Comp, true);
        graph.SetNodeFxParam(source.Id, "comp.threshold", 0f);
        graph.SetNodeFxParam(source.Id, "comp.makeup", 6f);

        var boosted = 0.1f * MathF.Pow(10f, 6f / 20f);
        Assert.All(Process(processor, sink.Id), sample => Assert.Equal(boosted, sample, 4));

        graph.SetNodeFx(source.Id, FxIds.Comp, false);
        Assert.All(Process(processor, sink.Id), sample => Assert.Equal(0.1f, sample, 6));
    }

    [Fact]
    public void EditingOneNode_KeepsOtherNodesChainAndState()
    {
        var graph = new AudioGraph();
        var a = graph.AddNode("A", NodeKind.Source);
        var b = graph.AddNode("B", NodeKind.Source);
        var sinkA = graph.AddNode("AOut", NodeKind.Sink);
        var sinkB = graph.AddNode("BOut", NodeKind.Sink);
        graph.AddRoute(a.Id, sinkA.Id, out _);
        graph.AddRoute(b.Id, sinkB.Id, out _);

        using var processor = new GraphProcessor(graph);
        processor.SetInput(a.Id, new ConstantInput(0.1f));
        processor.SetInput(b.Id, new ConstantInput(0.1f));
        using var manager = new FxChainManager(graph, processor);
        manager.SetSampleRate(48000);

        graph.SetNodeFx(a.Id, FxIds.Eq, true);
        graph.SetNodeFx(b.Id, FxIds.Eq, true);
        graph.SetNodeFxParam(b.Id, "eq.0.freq", 100f);
        graph.SetNodeFxParam(b.Id, "eq.0.gain", 6f);
        graph.SetNodeFxParam(b.Id, "eq.0.q", 1f);

        // Прогрев B до установившегося состояния фильтра.
        var chainB = manager.GetChain(b.Id);
        Assert.NotNull(chainB);
        float[] before = [];
        for (var i = 0; i < 200; i++)
        {
            before = Process(processor, sinkB.Id);
        }

        // Правка параметра A: цепочка B обязана остаться тем же экземпляром
        // (состояние фильтра сохранено) и звучать так же.
        graph.SetNodeFxParam(a.Id, "eq.0.gain", -6f);

        Assert.Same(chainB, manager.GetChain(b.Id));
        var after = Process(processor, sinkB.Id);
        Assert.Equal(before[0], after[0], 6);
    }

    [Fact]
    public void EnablingDenoise_PublishesChainWithLatency_DisablingClears()
    {
        var graph = new AudioGraph();
        var source = graph.AddNode("Вход", NodeKind.Source);
        var sink = graph.AddNode("Выход", NodeKind.Sink);
        graph.AddRoute(source.Id, sink.Id, out _);

        using var processor = new GraphProcessor(graph);
        processor.SetInput(source.Id, new ConstantInput(0.1f));
        using var manager = new FxChainManager(graph, processor);
        manager.SetSampleRate(48000);

        Assert.Equal(0, processor.ChainLatency(source.Id));
        Assert.Null(manager.GetChain(source.Id));

        graph.SetNodeFx(source.Id, FxIds.Denoise, true);
        Assert.NotNull(manager.GetChain(source.Id));
        Assert.Equal(DenoiseSettings.Latency, processor.ChainLatency(source.Id));

        graph.SetNodeFx(source.Id, FxIds.Denoise, false);
        Assert.Null(manager.GetChain(source.Id));
        Assert.Equal(0, processor.ChainLatency(source.Id));
    }

    private static float[] Process(GraphProcessor processor, Guid sinkId, int frames = 16)
    {
        processor.Invalidate();
        var output = new float[frames * 2];
        processor.ProcessBlock(sinkId, output, frames);
        return output;
    }

    private sealed class ConstantInput(float value) : ISampleInput
    {
        public long UnderrunSamples => 0;

        public int Read(Span<float> destination)
        {
            destination.Fill(value);
            return destination.Length;
        }
    }
}
