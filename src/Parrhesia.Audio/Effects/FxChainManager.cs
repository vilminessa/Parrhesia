using System.Globalization;
using System.Text;
using Parrhesia.Audio.Processing;
using Parrhesia.Core.Graph;

namespace Parrhesia.Audio.Effects;

/// <summary>
/// Синхронизация модели эффекторов узлов (FxEnabled + FxParams) с
/// RT-цепочками <see cref="GraphProcessor"/>. Читает ТОЛЬКО неизменяемый
/// снимок процессора (<see cref="GraphProcessor.CurrentSnapshot"/>): Sync
/// может прийти с фонового потока рестарта движка, пока UI правит модель.
/// Пересоздание цепочки не нужно, пока не изменилась сигнатура её параметров:
/// правка одного узла не трогает соседние. До <see cref="SetSampleRate"/>
/// (формат движка ещё неизвестен) ничего не публикуется.
/// </summary>
public sealed class FxChainManager : IDisposable
{
    private readonly AudioGraph _graph;
    private readonly GraphProcessor _processor;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, ChainEntry> _chains = [];
    private int _sampleRate;
    private bool _disposed;

    public FxChainManager(AudioGraph graph, GraphProcessor processor)
    {
        _graph = graph ?? throw new ArgumentNullException(nameof(graph));
        _processor = processor ?? throw new ArgumentNullException(nameof(processor));
        _graph.Changed += OnGraphChanged;
    }

    /// <summary>
    /// Формат движка известен (старт): пересобрать все цепочки заново.
    /// Старые процессоры снимаются с публикации до построения новых.
    /// </summary>
    public void SetSampleRate(int sampleRate)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _sampleRate = sampleRate;
            foreach (var nodeId in _chains.Keys)
            {
                _processor.SetFxChain(nodeId, null);
            }

            _chains.Clear();
        }

        // Формат невалиден (движок ещё не стартовал) — публиковать нечего,
        // но снятые цепочки могли изменить латентность FX.
        if (sampleRate > 0)
        {
            Sync();
        }
        else
        {
            _processor.Invalidate();
        }
    }

    public void Dispose()
    {
        List<Guid> published;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _graph.Changed -= OnGraphChanged;
            published = [.. _chains.Keys];
            _chains.Clear();
            _sampleRate = 0;
        }

        foreach (var nodeId in published)
        {
            _processor.SetFxChain(nodeId, null);
        }

        _processor.Invalidate();
    }

    private void OnGraphChanged(object? sender, GraphChange e)
    {
        switch (e.Kind)
        {
            case GraphChangeKind.NodeAdded:
            case GraphChangeKind.NodeRemoved:
            case GraphChangeKind.NodeChanged:
            case GraphChangeKind.Reset:
                Sync();
                break;
        }
    }

    /// <summary>Сверка модели с цепочками (синхронно, UI-поток или тесты).</summary>
    private void Sync()
    {
        lock (_gate)
        {
            if (_disposed || _sampleRate <= 0)
            {
                return;
            }

            var alive = new HashSet<Guid>();
            foreach (var node in _processor.CurrentSnapshot.Nodes)
            {
                alive.Add(node.Id);

                var signature = BuildSignature(node);
                if (_chains.TryGetValue(node.Id, out var entry) && entry.Signature == signature)
                {
                    continue; // ничего не менялось — цепочку не трогаем
                }

                var settings = FxSettingsBuilder.Build(node.FxEnabled, node.FxParams, _sampleRate);
                if (settings.IsEmpty)
                {
                    _processor.SetFxChain(node.Id, null);
                    _chains.Remove(node.Id);
                    continue;
                }

                if (entry?.Processor is { } existing)
                {
                    // Один процессор на узел: настройки подменяются без сброса состояния.
                    existing.Configure(settings);
                    entry.Signature = signature;
                }
                else
                {
                    var fx = new FxProcessor(_processor.Channels, settings);
                    _chains[node.Id] = new ChainEntry(signature, fx);
                    _processor.SetFxChain(node.Id, fx);
                }
            }

            // Осиротевшие (узел удалён) — снять с публикации и забыть.
            foreach (var nodeId in _chains.Keys.Where(id => !alive.Contains(id)).ToList())
            {
                _processor.SetFxChain(nodeId, null);
                _chains.Remove(nodeId);
            }
        }

        // Публикация могла изменить латентность FX: снимок с компенсацией
        // рёбер пересобирается здесь (Invalidate не поднимает событий — рекурсии нет).
        _processor.Invalidate();
    }

    /// <summary>Тест-хук: живая цепочка узла (null — цепочки нет).</summary>
    internal FxProcessor? GetChain(Guid nodeId)
    {
        lock (_gate)
        {
            return _chains.TryGetValue(nodeId, out var entry) ? entry.Processor : null;
        }
    }

    /// <summary>
    /// Сигнатура настроек узла: включённые эффекторы и параметры, отсортированные
    /// по ключу. Изменилась сигнатура — изменилась и звуковая картина.
    /// Читает только неизменяемый снимок (безопасно с фонового потока).
    /// </summary>
    private static string BuildSignature(NodeInfo node)
    {
        var builder = new StringBuilder();
        foreach (var (key, on) in node.FxEnabled.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            builder.Append(key).Append('=').Append(on ? '1' : '0').Append(';');
        }

        builder.Append('|');
        foreach (var (key, value) in node.FxParams.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            builder.Append(key).Append('=').Append(value.ToString("R", CultureInfo.InvariantCulture)).Append(';');
        }

        return builder.ToString();
    }

    /// <summary>Опубликованная цепочка узла: сигнатура последней сборки и процессор.</summary>
    private sealed class ChainEntry(string signature, FxProcessor processor)
    {
        public string Signature { get; set; } = signature;

        public FxProcessor Processor { get; } = processor;
    }
}
