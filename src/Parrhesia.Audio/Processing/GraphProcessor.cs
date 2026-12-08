using System.Collections.Concurrent;
using System.Diagnostics;
using Parrhesia.Audio.Effects;
using Parrhesia.Core.Graph;
using Parrhesia.Plugins;

namespace Parrhesia.Audio.Processing;

/// <summary>Метрики микшера для отчёта задержки (M-волна).</summary>
public sealed record MixerStats(double CpuUsPerBlock, double BlocksPerSec, int LastFrames);

/// <summary>
/// Микширующее ядро: обход графа за один аудиоблок.
/// Источники читают свои входы, шины суммируют входящие маршруты,
/// назначение отдаётся на вывод. Гейн узла применяется к его сигналу,
/// метр снимается после гейна, но до мьюта (видно сигнал и при mute).
/// Структурные изменения публикуются неизменяемым снимком — рендер-поток
/// не блокируется и не видит мутирующихся коллекций.
/// </summary>
public sealed class GraphProcessor : IDisposable
{
    /// <summary>Стерео-диагональ для быстрого пути (сплошное сложение буферов).</summary>
    private static readonly ChannelMap StraightStereo = ChannelMap.Diagonal(2, 2);

    private readonly AudioGraph _graph;
    private readonly int _channels;
    private readonly Dictionary<Guid, ISampleInput> _inputs = [];
    private readonly Dictionary<Guid, float[]> _buffers = [];
    private readonly ConcurrentDictionary<Guid, float> _peaks = [];

    /// <summary>Активные цепочки плагинов по узлам (см. SetSlotChain).</summary>
    private readonly ConcurrentDictionary<Guid, SlotChainHolder> _slotChains = [];

    /// <summary>Собственные эффекторы пульта по узлам (см. SetFxChain).</summary>
    private readonly ConcurrentDictionary<Guid, FxProcessor> _fxChains = [];

    /// <summary>Компенсирующие задержки на ребрах (параллельные ветки).</summary>
    private readonly ConcurrentDictionary<(Guid From, Guid To), EdgeDelayLine> _edgeDelays = [];

    private GraphSnapshot _snapshot;

    /// <summary>
    /// Смешивание (мьютекс пулов): раньше здесь был эпохальный кэш (2мс) —
    /// он добавлял повторы/дыры при частых или разных-по-размеру пулах сников.
    /// Нынешняя модель: каждый пулл СВЕЖИЙ, но читает входы РОВНО СВОЕЙ
    /// ветки (upstream по рёбрам, включая disabled-маршруты — их источники
    /// остаются «живыми» для метрик). Для disjoint-схемы (у владельца:
    /// Микрофон→In1, Захват→Динамики) каждый вход читается ровно СВОИМ
    /// потребителем — двойного дренажа и пустых блоков нет.
    /// Общий (shared) вход, питающий несколько сников, отдаётся через
    /// <see cref="SourceLatch"/>: один блок на всех потребителей.
    /// </summary>
    private readonly object _mixGate = new();

    /// <summary>Латчи общих входов по узлам-источникам (только под _mixGate).</summary>
    private readonly Dictionary<Guid, SourceLatch> _latches = [];

    // --- Метрики микшера (под _mixGate) ---
    private long _mixBlocks;
    private long _mixCpuTicks;
    private int _mixLastFrames;
    private long _mixWindowStamp;
    private long _mixWindowBlocks;
    private double _mixBlocksPerSec;

    public GraphProcessor(AudioGraph graph, int channels = 2)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);

        _graph = graph;
        _channels = channels;
        _snapshot = GraphSnapshot.Build(graph, ChainLatency);
        _graph.Changed += OnGraphChanged;
    }

    /// <summary>Привязать сэмпловый вход к узлу-источнику (null — отвязать). До Start/Stop.</summary>
    public void SetInput(Guid nodeId, ISampleInput? input)
    {
        if (input is null)
        {
            _inputs.Remove(nodeId);
        }
        else
        {
            _inputs[nodeId] = input;
        }
    }

    public void ClearInputs() => _inputs.Clear();

    /// <summary>
    /// Атомарно публикует цепочку плагинов узла: RT-поток читает свежий
    /// массив со следующего блока. Владелец жизненного цикла экземпляров —
    /// SlotChainManager (снимок цепочки может исключать выключенные слоты —
    /// процессор НЕ выгружает то, чего нет в публикации, иначе disabled-слот
    /// уничтожался бы и re-enable работал на освобождённой памяти).
    /// </summary>
    public void SetSlotChain(Guid nodeId, IAudioPlugin?[] chain)
    {
        ArgumentNullException.ThrowIfNull(chain);
        var holder = _slotChains.GetOrAdd(nodeId, static _ => new SlotChainHolder());
        var previous = holder.Plugins;
        if (ReferenceEquals(previous, chain))
        {
            return;
        }

        holder.Plugins = chain;
    }

    /// <summary>Число каналов блока (формат движка) — нужно DSP-цепочкам.</summary>
    public int Channels => _channels;

    /// <summary>
    /// Текущий опубликованный снимок графа (неизменяемый). Читатели с других
    /// потоков (FxChainManager в фоновом рестарте) обязаны брать модель отсюда,
    /// а не из живого <see cref="AudioGraph"/>.
    /// </summary>
    internal GraphSnapshot CurrentSnapshot => Volatile.Read(ref _snapshot);

    /// <summary>
    /// Атомарно публикует цепочку собственных эффекторов узла (null — снять).
    /// RT-поток берёт ссылку из словаря на блоке; Configure внутри процессора
    /// подменяет только настройки, поэтому состояние фильтров сохраняется.
    /// </summary>
    public void SetFxChain(Guid nodeId, FxProcessor? chain)
    {
        if (chain is null)
        {
            _fxChains.TryRemove(nodeId, out _);
        }
        else
        {
            _fxChains[nodeId] = chain;
        }
    }

    /// <summary>Число завершённых RT-блоков (PullCount): якорь для пауз цепочек.</summary>
    private long _pullCount;

    /// <summary>Счётчик RT-блоков — хост ждёт его приращение, чтобы узнать,
    /// что RT-поток отработал после снятия цепочки (пауза перед getState/destroy).</summary>
    public long PullCount => Volatile.Read(ref _pullCount);

    /// <summary>
    /// Суммарная латентность активной цепочки узла (в кадрах): слот-плагины
    /// плюс собственные эффекторы (денойзер STFT).
    /// </summary>
    public int ChainLatency(Guid nodeId)
    {
        var total = 0;
        if (_slotChains.TryGetValue(nodeId, out var holder))
        {
            var chain = holder.Plugins;
            foreach (var plugin in chain)
            {
                if (plugin is not null)
                {
                    total += plugin.LatencySamples;
                }
            }
        }

        if (_fxChains.TryGetValue(nodeId, out var fx))
        {
            total += fx.LatencySamples;
        }

        return total;
    }

    /// <summary>Пик (linear, |x|) сигнала узла после гейна за последний блок.</summary>
    public float GetPeak(Guid nodeId) =>
        _peaks.TryGetValue(nodeId, out var peak) ? peak : 0f;

    /// <summary>Пересобрать снимок вручную (обычно делает подписка на Changed).</summary>
    public void Invalidate()
    {
        var snapshot = GraphSnapshot.Build(_graph, ChainLatency);
        PrepareEdgeDelays(snapshot);
        Volatile.Write(ref _snapshot, snapshot);
    }

    /// <summary>
    /// Предаллокация линий задержек ВНЕ RT-потока (graph.Changed приходит с UI)
    /// и чистка устаревших рёбер.
    /// </summary>
    private void PrepareEdgeDelays(GraphSnapshot snapshot)
    {
        var active = new HashSet<(Guid, Guid)>();
        foreach (var edge in snapshot.Edges)
        {
            active.Add((edge.From, edge.To));
            if (edge.CompensationDelay <= 0)
            {
                continue;
            }

            var line = _edgeDelays.GetOrAdd((edge.From, edge.To), static _ => new EdgeDelayLine());
            line.Ensure(edge.CompensationDelay * _channels, 8192);
        }

        foreach (var key in _edgeDelays.Keys)
        {
            if (!active.Contains(key))
            {
                _edgeDelays.TryRemove(key, out _);
            }
        }
    }

    /// <summary>
    /// Смикшировать один блок для назначения <paramref name="sinkId"/>
    /// в <paramref name="output"/> (frames × channels сэмплов).
    /// </summary>
    public void ProcessBlock(Guid sinkId, Span<float> output, int frames)
    {
        Interlocked.Increment(ref _pullCount);

        var samples = frames * _channels;
        if (samples > output.Length)
        {
            samples = (output.Length / _channels) * _channels;
            frames = samples / _channels;
        }

        lock (_mixGate)
        {
            var started = Stopwatch.GetTimestamp();
            var snapshot = Volatile.Read(ref _snapshot);
            EnsureBuffers(snapshot, samples);

            // Только своя ветка: чужие входы не читаются (иначе каждый пулл
            // дренажил бы ВСЕ кольца — при2+ выходах второй пулл видел пустоту).
            var upstream = CollectUpstream(sinkId, snapshot);
            foreach (var node in snapshot.Nodes) // топологический порядок
            {
                if (!upstream.Contains(node.Id))
                {
                    continue;
                }

                if (node.Kind == NodeKind.Source)
                {
                    ProcessSource(node, snapshot, samples, sinkId);
                }
                else
                {
                    ProcessSumming(node, snapshot, samples);
                }
            }

            if (samples == 0)
            {
                return;
            }

            if (_buffers.TryGetValue(sinkId, out var sinkBuffer))
            {
                var sinkChannels = SnapshotChannelCount(snapshot, sinkId);
                if (sinkChannels == 1 && _channels > 1)
                {
                    // Моно-назначение: первый канал дублируется на все,
                    // иначе звук уходил бы только в левый динамик.
                    var monoFrames = samples / _channels;
                    for (var frame = 0; frame < monoFrames; frame++)
                    {
                        var value = sinkBuffer[frame * _channels];
                        for (var channel = 0; channel < _channels; channel++)
                        {
                            output[(frame * _channels) + channel] = value;
                        }
                    }
                }
                else
                {
                    sinkBuffer.AsSpan(0, samples).CopyTo(output[..samples]);
                }
            }
            else
            {
                output[..samples].Clear();
            }

            if (output.Length > samples)
            {
                output[samples..].Clear();
            }

            _mixBlocks++;
            _mixCpuTicks += Stopwatch.GetTimestamp() - started;
            _mixLastFrames = frames;
        }
    }

    /// <summary>Снимок метрик микшера (для отчёта задержки; окно ~0.5 с для частоты пуллов).</summary>
    public MixerStats GetMixerStats()
    {
        lock (_mixGate)
        {
            var now = Stopwatch.GetTimestamp();
            if (_mixWindowStamp == 0)
            {
                _mixWindowStamp = now;
                _mixWindowBlocks = _mixBlocks;
            }
            else
            {
                var elapsedSec = (now - _mixWindowStamp) / (double)Stopwatch.Frequency;
                if (elapsedSec >= 0.5)
                {
                    _mixBlocksPerSec = (_mixBlocks - _mixWindowBlocks) / elapsedSec;
                    _mixWindowStamp = now;
                    _mixWindowBlocks = _mixBlocks;
                }
            }

            var cpuUs = _mixBlocks > 0
                ? (_mixCpuTicks * 1_000_000.0 / Stopwatch.Frequency) / _mixBlocks
                : 0;

            return new MixerStats(cpuUs, _mixBlocksPerSec, _mixLastFrames);
        }
    }

    /// <summary>
    /// Узлы, из которых достижим <paramref name="sinkId"/> (обход назад по
    /// рёбрам). Рёбра берутся ВСЕ (включая disabled): источник с выключенным
    /// маршрутом остаётся в ветке — его сигнал читается и метрится.
    /// </summary>
    private static HashSet<Guid> CollectUpstream(Guid sinkId, GraphSnapshot snapshot)
    {
        var result = new HashSet<Guid> { sinkId };
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var edge in snapshot.Edges)
            {
                if (result.Contains(edge.To) && result.Add(edge.From))
                {
                    changed = true;
                }
            }
        }

        return result;
    }

    private static int SnapshotChannelCount(GraphSnapshot snapshot, Guid nodeId)
    {
        foreach (var node in snapshot.Nodes)
        {
            if (node.Id == nodeId)
            {
                return node.ChannelCount;
            }
        }

        return -1;
    }

    public void Dispose() => _graph.Changed -= OnGraphChanged;

    private void OnGraphChanged(object? sender, GraphChange e) => Invalidate();

    private void ProcessSource(NodeInfo node, GraphSnapshot snapshot, int samples, Guid sinkId)
    {
        var buffer = _buffers[node.Id];
        var span = buffer.AsSpan(0, samples);

        if (_inputs.TryGetValue(node.Id, out var input))
        {
            // Общий вход на несколько сников: блок читается один раз и
            // раздаётся всем потребителям (см. SourceLatch).
            if (!_latches.TryGetValue(node.Id, out var latch))
            {
                latch = new SourceLatch();
                _latches[node.Id] = latch;
            }

            latch.Fill(input, span, sinkId);
        }
        else
        {
            span.Clear();
        }

        // Собственные эффекторы пульта: после входа, до гейна/метра.
        ProcessFx(node, span, samples);

        ApplyNodeStage(node, span);
    }

    /// <summary>
    /// Собственные эффекторы пульта (DSP-цепочка узла): после входов/слотов,
    /// до гейна и метра. Обход узла (Bypassed) пропускает обработку.
    /// </summary>
    private void ProcessFx(NodeInfo node, Span<float> span, int samples)
    {
        if (!node.Bypassed && _fxChains.TryGetValue(node.Id, out var fx))
        {
            fx.Process(span, samples / _channels);
        }
    }

    private void ProcessSumming(NodeInfo node, GraphSnapshot snapshot, int samples)
    {
        var buffer = _buffers[node.Id];
        var span = buffer.AsSpan(0, samples);
        span.Clear();

        foreach (var edge in snapshot.Edges)
        {
            if (edge.To != node.Id || !edge.Enabled)
            {
                continue;
            }

            if (!_buffers.TryGetValue(edge.From, out var from))
            {
                continue;
            }

            var source = from.AsSpan(0, samples);
            if (edge.CompensationDelay > 0)
            {
                // Параллельные ветки: выравнивание по самой латентной (см. ComputeLatencies).
                source = DelayEdge(edge, source);
            }

            if (edge.Map.Bits == StraightStereo.Bits)
            {
                // Стерео-диагональ по прямой — данные лежат в буфере сплошняком.
                Accumulate(span, source, edge.Gain);
            }
            else
            {
                foreach (var assignment in edge.Assignments)
                {
                    AccumulateChannel(
                        span,
                        assignment.To,
                        source,
                        assignment.From,
                        edge.Gain * assignment.Scale);
                }
            }
        }

        // Цепочка слотов-вставок шины: суммарный сигнал → плагины → стадия узла.
        // Обход узла (Bypassed) пропускает и цепочку — полная прозрачность.
        if (!node.Bypassed && _slotChains.TryGetValue(node.Id, out var chainHolder))
        {
            var chain = chainHolder.Plugins;
            if (chain.Length > 0)
            {
                var frames = samples / _channels;
                foreach (var plugin in chain)
                {
                    plugin?.Process(span, frames);
                }
            }
        }

        // Собственные эффекторы пульта: после слотов, до гейна/метра.
        ProcessFx(node, span, samples);

        ApplyNodeStage(node, span);
    }

    private Span<float> DelayEdge(EdgeInfo edge, ReadOnlySpan<float> source)
    {
        var line = _edgeDelays.GetOrAdd((edge.From, edge.To), static _ => new EdgeDelayLine());
        return line.Process(source, edge.CompensationDelay * _channels);
    }

    private static void Accumulate(Span<float> target, ReadOnlySpan<float> source, float gain)
    {
        if (gain == 1f)
        {
            for (var i = 0; i < target.Length; i++)
            {
                target[i] += source[i];
            }
        }
        else
        {
            for (var i = 0; i < target.Length; i++)
            {
                target[i] += source[i] * gain;
            }
        }
    }

    /// <summary>
    /// Складывает один канал источника в один канал назначения.
    /// Буферы interleaved: [L0 R0 L1 R1 ...], шаг по кадру = число каналов.
    /// </summary>
    private void AccumulateChannel(
        Span<float> target,
        int targetChannel,
        ReadOnlySpan<float> source,
        int sourceChannel,
        float gain)
    {
        if (sourceChannel >= _channels || targetChannel >= _channels)
        {
            return;
        }

        var frames = target.Length / _channels;
        if (gain == 1f)
        {
            for (var frame = 0; frame < frames; frame++)
            {
                target[(frame * _channels) + targetChannel] += source[(frame * _channels) + sourceChannel];
            }
        }
        else
        {
            for (var frame = 0; frame < frames; frame++)
            {
                target[(frame * _channels) + targetChannel] += source[(frame * _channels) + sourceChannel] * gain;
            }
        }
    }

    /// <summary>
    /// Обход (bypass) — полная прозрачность: сигнал проходит без гейна,
    /// mute/solo игнорируются. Обычный путь: гейн → метр (пик) → обнуление
    /// при mute/solo.
    /// </summary>
    private void ApplyNodeStage(NodeInfo node, Span<float> span)
    {
        if (node.Bypassed)
        {
            _peaks[node.Id] = PeakOf(span);
            return;
        }

        if (node.Gain != 1f)
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] *= node.Gain;
            }
        }

        _peaks[node.Id] = PeakOf(span);

        if (node.Muted)
        {
            span.Clear();
        }
    }

    private static float PeakOf(ReadOnlySpan<float> span)
    {
        var peak = 0f;
        for (var i = 0; i < span.Length; i++)
        {
            var absolute = MathF.Abs(span[i]);
            if (absolute > peak)
            {
                peak = absolute;
            }
        }

        return peak;
    }

    private void EnsureBuffers(GraphSnapshot snapshot, int samples)
    {
        foreach (var node in snapshot.Nodes)
        {
            if (_buffers.TryGetValue(node.Id, out var existing) && existing.Length >= samples)
            {
                continue;
            }

            var size = 1;
            while (size < samples)
            {
                size <<= 1;
            }

            _buffers[node.Id] = new float[size];
        }
    }

    /// <summary>
    /// Латч общего входа (Д-волна): источник, питающий несколько сников,
    /// читается ОДИН раз на блок, все потребители получают один и тот же
    /// блок. Каждый потребитель помнит номер следующего ожидаемого блока:
    /// отставший получает последний готовый (синхронизация, как джиттер
    /// моста плагинов) и НЕ тормозит источник. Разные размеры блоков у
    /// потребителей (разные периоды устройств) несовместимы с общим кэшем —
    /// тогда каждый читает сам, как раньше (без тишины и зависаний).
    /// Аллокации: рост буфера при смене размера блока и первая запись
    /// потребителя — в установившемся режиме их нет.
    /// </summary>
    private sealed class SourceLatch
    {
        private long _seq;
        private float[] _block = [];
        private int _length;
        private readonly List<(Guid Sink, long Next)> _consumers = [];

        public void Fill(ISampleInput input, Span<float> destination, Guid sinkId)
        {
            var index = IndexOf(sinkId);
            var next = index >= 0 ? _consumers[index].Next : 0;

            if (_seq > 0 && _length == destination.Length && next <= _seq)
            {
                // Блок уже прочитан (или потребитель отстал) — отдаём из латча.
                _block.AsSpan(0, _length).CopyTo(destination);
                SetConsumer(index, sinkId, _seq + 1);
                return;
            }

            if (_block.Length < destination.Length)
            {
                var size = 1;
                while (size < destination.Length)
                {
                    size <<= 1;
                }

                _block = new float[size];
            }

            _length = destination.Length;
            input.Read(_block.AsSpan(0, _length));
            _block.AsSpan(0, _length).CopyTo(destination);
            _seq++;
            SetConsumer(index, sinkId, _seq + 1);
        }

        private int IndexOf(Guid sinkId)
        {
            for (var i = 0; i < _consumers.Count; i++)
            {
                if (_consumers[i].Sink == sinkId)
                {
                    return i;
                }
            }

            return -1;
        }

        private void SetConsumer(int index, Guid sinkId, long next)
        {
            if (index >= 0)
            {
                _consumers[index] = (sinkId, next);
            }
            else
            {
                _consumers.Add((sinkId, next));
            }
        }
    }

    /// <summary>Атомарно-свопаемая цепочка плагинов узла (RT читает ссылку).</summary>
    private sealed class SlotChainHolder
    {
        public volatile IAudioPlugin?[] Plugins = [];
    }

    /// <summary>
    /// Компенсирующая задержка ребра: классическое кольцо длиной D сэмплов —
    /// выход[i] = вход[i − D] (стартовые D сэмплов — нули, «истории ещё нет»).
    /// Буферы аллоцируются в Ensure (вне RT); scratch — для копии с задержкой.
    /// </summary>
    private sealed class EdgeDelayLine
    {
        private float[] _delay = [];
        private float[] _scratch = [];
        private int _position;

        public void Ensure(int delaySamples, int minScratch)
        {
            if (delaySamples > 0 && _delay.Length != delaySamples)
            {
                _delay = new float[delaySamples];
                _position = 0;
            }

            if (_scratch.Length < minScratch)
            {
                _scratch = new float[minScratch];
            }
        }

        public Span<float> Process(ReadOnlySpan<float> source, int delaySamples)
        {
            if (delaySamples <= 0)
            {
                return _scratch.AsSpan(0, source.Length); // не зовётся: вызывающий фильтрует
            }

            if (_delay.Length != delaySamples || _scratch.Length < source.Length)
            {
                // Фолбэк: линия не готова (ребро появилось без Invalidate) —
                // аллокация в RT только в аномалии.
                Ensure(delaySamples, source.Length);
            }

            var buffer = _delay;
            var capacity = buffer.Length;
            var position = _position;
            for (var i = 0; i < source.Length; i++)
            {
                _scratch[i] = buffer[position];
                buffer[position] = source[i];
                position++;
                if (position == capacity)
                {
                    position = 0;
                }
            }

            _position = position;
            return _scratch.AsSpan(0, source.Length);
        }
    }
}
