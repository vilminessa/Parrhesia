using System.Collections.Concurrent;
using System.Diagnostics;
using Parrhesia.Core.Graph;
using Parrhesia.Plugins;
using Parrhesia.Plugins.Bridge;

namespace Parrhesia.Audio.Processing;

/// <summary>
/// Синхронизация слотов-вставок модели с рантайм-экземплярами плагинов.
/// S5: слоты живут ТОЛЬКО на узлах-плагинах, и всегда — в отдельном
/// процессе-исполнителе через мост (<see cref="ProcessBridgePlugin"/>);
/// единый механизм без исключений для конкретных плагинов. Реагирует на
/// graph.Changed коалесцирующей фоновой задачей; полные синхронизации
/// сериализуются <c>_syncWork</c>, но загрузка (секунды) идёт ВНЕ
/// <c>_gate</c> — UI-пути (автосейв, инспектор) ждут лок только
/// микросекунды (R-волна: зависания на «+ слот»). Фазы одной синхронизации:
/// A) снимок модели под локом; B) сверка/загрузка вне локов; C) атомарное
/// применение + публикация под локом (со свежей paused-проверкой — пауза
/// узла не должна быть перекрыта устаревшей публикацией). Перед
/// getState/prepare узел ПАУЗИРУЕТСЯ (VST3-контракт: state/setup вызовы
/// вне process). Владение экземплярами: менеджер; выгрузка — после
/// RT-подтверждения покоя.
/// </summary>
public sealed class SlotChainManager : IDisposable
{
    private readonly AudioGraph _graph;
    private readonly GraphProcessor _processor;
    private readonly Func<Guid, PluginSlot, IAudioPlugin> _bridgeFactory;
    private readonly object _gate = new();
    private readonly object _syncWork = new();
    private readonly Dictionary<Guid, NodeState> _states = [];
    private readonly HashSet<Guid> _paused = [];

    /// <summary>Бэкофф ретраев спавна исполнителей (только узлы-плагины).
    /// I-волна: ключ — СЛОТ (узел, индекс): бэкофф одного слота не должен
    /// сбрасываться успехом соседа и перетираться его падением.
    /// Slow — модуль завис при загрузке (ретраи раз в минуты); иначе быстрые падения.
    /// ConcurrentDictionary: пишет phase B синка (вне _gate), читает тик пультов.</summary>
    private readonly ConcurrentDictionary<(Guid NodeId, int Index), RetryState> _retries = [];

    /// <summary>Число попыток создания экземпляров по слотам узлов-плагинов
    /// (диагностика/тесты; агрегат по узлу — сумма по слотам).
    /// ConcurrentDictionary — та же гонка-защита, что у _retries.</summary>
    private readonly ConcurrentDictionary<(Guid NodeId, int Index), int> _spawnAttempts = [];

    /// <summary>Карантин ядовитых модулей (Х-волна): после
    /// <see cref="PluginQuarantinePolicy.FailureThreshold"/> отказов подряд
    /// (зависание в process(), spawn-timeout, аварийная смерть при загрузке)
    /// слот не спавнится; «Перезапустить»/смена слота снимают. Свой lock, под
    /// _gate берётся только в одну сторону (инверсии нет).</summary>
    private readonly PluginQuarantinePolicy _quarantine = new();

    private readonly CancellationTokenSource _tickCts = new();

    private int _sampleRate;
    private int _maxBlockFrames;
    private int _channels;
    private bool _prepared;
    private bool _disposed;
    private bool _syncQueued;

    /// <summary>Сообщения неудачных загрузок за последнюю синхронизацию.</summary>
    public IReadOnlyList<string> LastErrors { get; private set; } = [];

    /// <summary>Последняя фоновая задача синхронизации (тесты ожидают её).</summary>
    public Task SyncTask { get; private set; } = Task.CompletedTask;

    public SlotChainManager(
        AudioGraph graph,
        GraphProcessor processor,
        Func<Guid, PluginSlot, IAudioPlugin>? bridgeFactory = null)
    {
        _graph = graph ?? throw new ArgumentNullException(nameof(graph));
        _processor = processor ?? throw new ArgumentNullException(nameof(processor));

        // S5: слоты только у узлов-плагинов — всегда через процесс-исполнитель
        // (единый механизм для всех VST3/CLAP без исключений).
        _bridgeFactory = bridgeFactory ?? ProcessBridgePlugin.Create;
        _graph.Changed += OnGraphChanged;

        // Фоновый тик (S3): подхватывает смерть/зависание исполнителя
        // (NeedsRestart) и ретраи спавна с бэкоффом — без изменений в модели
        // graph.Changed не срабатывает, тикер коалесцируется в QueueSync.
        _ = Task.Run(TickLoopAsync);
    }

    private async Task TickLoopAsync()
    {
        while (true)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), _tickCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            QueueSync();
        }
    }

    /// <summary>
    /// Запоминает формат движка и готовит (в т.ч. новые) экземпляры;
    /// завершается полной синхронизацией. Живые узлы пере-готовятся на
    /// паузе (вне process — VST3-контракт).
    /// </summary>
    public void Prepare(int sampleRate, int maxBlockFrames, int channels)
    {
        Guid[] targets;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _sampleRate = sampleRate;
            _maxBlockFrames = maxBlockFrames;
            _channels = channels;
            _prepared = true;

            targets = [.. _states
                .Where(static kv => kv.Value.Instances.Exists(static i => i is not null))
                .Select(static kv => kv.Key)];
        }

        foreach (var nodeId in targets)
        {
            WithPausedChain(nodeId, () => PrepareInstances(nodeId));
        }

        Sync();
    }

    /// <summary>Полная сверка модели с экземплярами (сериализована _syncWork).</summary>
    public void Sync()
    {
        lock (_syncWork)
        {
            if (_disposed)
            {
                return;
            }

            // Модель могла меняться, пока грузили — повторяем до стабильности.
            while (SyncOnce() && !_disposed)
            {
            }
        }
    }

    /// <summary>Одна итерация сверки. true — модель изменилась во время
    /// загрузки (устаревший результат отброшен, нужен повтор).</summary>
    private bool SyncOnce()
    {
        // Фаза A: снимок модели (под локом, μs — без dlopen).
        var plan = new List<PlanItem>();
        var emptyDropped = new List<IAudioPlugin?>();
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            foreach (var node in _graph.Nodes)
            {
                if (node.Kind != NodeKind.Plugin)
                {
                    continue;
                }

                var slots = node.Slots;
                if (slots.Count == 0)
                {
                    // Узлу без слотов состояние не нужно — выгружаем сразу.
                    if (_states.Remove(node.Id, out var emptyState))
                    {
                        CollectDropped(emptyState, emptyDropped);
                    }

                    ClearNodeKeys(node.Id);
                    plan.Add(new PlanItem(node.Id, [], string.Empty, null, false, false));
                    continue;
                }

                _states.TryGetValue(node.Id, out var current);

                // Слоты могли удалить/переставить: хвостовые ключи бэкоффа
                // ушли бы в никуда и жили бы вечно.
                PruneSlotKeys(node.Id, slots.Count);

                plan.Add(new PlanItem(
                    node.Id,
                    [.. slots],
                    BuildIdentity(slots),
                    current,
                    false,
                    node.Kind == NodeKind.Plugin));
            }

            // Материализуем ключи до удалений (Dictionary запрещает мутации при перечислении).
            foreach (var id in _states.Keys.ToList())
            {
                if (plan.All(p => p.Id != id))
                {
                    if (_states.Remove(id, out var orphan))
                    {
                        CollectDropped(orphan, emptyDropped);
                    }

                    ClearNodeKeys(id);
                    plan.Add(new PlanItem(id, [], string.Empty, null, false, false));
                }
            }
        }

        // Фаза B: ВНЕ локов — обновление Enabled либо загрузка (dlopen/COM).
        var built = new List<(Guid Id, NodeState? State)>();
        foreach (var item in plan)
        {
            if (item.Slots.Count == 0)
            {
                built.Add((item.Id, null));
                continue;
            }

            if (_paused.Contains(item.Id))
            {
                // Узел на паузе: свежую сборку фаза C всё равно отвергнет —
                // не спавним (иначе тик каждые 2 с порождал бы пару
                // спавн→откат, пока Prepare держит паузу).
                built.Add((item.Id, item.Current));
                continue;
            }

            if (item.Current is not null &&
                item.Current.Identity == item.Identity &&
                !PluginNeedsRebuild(item))
            {
                item.Current.Enabled = item.Slots.Select(static s => s.Enabled).ToArray();
                built.Add((item.Id, item.Current));
                continue;
            }

            var stopwatch = Stopwatch.StartNew();
            Trace.WriteLine(
                $"[Parrhesia.Audio][Info] слот: загрузка «{item.Slots[0].Name}» ({item.Slots.Count} шт.)…");
            var state = BuildInstances(item, stopwatch);
            built.Add((item.Id, state));
        }

        // Фаза C: атомарное применение + публикация (под локом, со свежей
        // paused-проверкой: устаревший plan не должен перекрыть паузу узла).
        var dropped = new List<IAudioPlugin?>();
        var errors = new List<string>();
        var retry = false;
        lock (_gate)
        {
            if (_disposed)
            {
                foreach (var (_, state) in built)
                {
                    CollectDropped(state, emptyDropped);
                }

                Retry(emptyDropped);
                return false;
            }

            var seen = new HashSet<Guid>();
            var publish = new List<(Guid NodeId, IAudioPlugin?[] Chain)>();

            foreach (var item in plan)
            {
                seen.Add(item.Id);

                if (item.Slots.Count == 0)
                {
                    publish.Add((item.Id, []));
                    continue;
                }

                if (_paused.Contains(item.Id))
                {
                    // Узел на паузе: RT не должен трогать его экземпляры.
                    publish.Add((item.Id, []));

                    // Пауза наступила ПОСЛЕ свежей сборки (Prepare успел
                    // поставить паузу между фазами B и C): результат
                    // отброшен — выгружаем новые экземпляры (их живой
                    // ребёнок-исполнитель иначе остаётся сиротой на
                    // общем канале) и снимаем устаревшее состояние: оно
                    // указывает на уже выгруженный мост, а NeedsRestart у
                    // выгруженного = false — слот навсегда остался бы
                    // трупом (молчаливый обход сигнала, жёлтая точка).
                    // После снятия паузы WithPausedChain пересоберёт узел.
                    var pausedBuilt = built.FirstOrDefault(b => b.Id == item.Id).State;
                    if (pausedBuilt is not null && !ReferenceEquals(pausedBuilt, item.Current))
                    {
                        CollectDiscarded(pausedBuilt, item.Current, dropped);

                        // Состояние уходит целиком: экземпляры Current,
                        // не попавшие в replaced (переиспользованные слоты),
                        // иначе остались бы сиротами вне словаря.
                        CollectDropped(item.Current, dropped);
                        _states.Remove(item.Id);
                    }

                    continue;
                }

                // Свежая сверка: слоты могли измениться, пока грузили.
                var node = _graph.FindNode(item.Id);
                var slots = node?.Slots;
                var identity = slots is null ? null : BuildIdentity(slots);
                if (identity != item.Identity)
                {
                    retry = true;
                    var stale = built.FirstOrDefault(b => b.Id == item.Id).State;
                    CollectDiscarded(stale, item.Current, dropped);
                    continue;
                }

                var state = built.FirstOrDefault(b => b.Id == item.Id).State!;
                _states[item.Id] = state;
                publish.Add((item.Id, BuildChain(state)));
                errors.AddRange(state.Errors);
            }

            LastErrors = errors;
            foreach (var (nodeId, chain) in publish)
            {
                _processor.SetSlotChain(nodeId, chain);
            }
        }

        Retry(emptyDropped);
        Retry(dropped); // отброшенные свежие сборки (межфазовая гонка/пауза) — выгрузка

        // Латентности могли измениться — пересбор снимка с компенсацией.
        _processor.Invalidate();
        return retry;
    }

    public void Dispose()
    {
        _tickCts.Cancel();

        var pending = new List<IAudioPlugin?>();
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _graph.Changed -= OnGraphChanged;
            foreach (var state in _states.Values)
            {
                CollectDropped(state, pending);
            }

            _states.Clear();
            _paused.Clear();
        }

        // Выгрузка синхронна: Dispose менеджера — конец жизненного цикла
        // (движок останавливается раньше), а ждать RT-покой бессмысленно.
        // Важно для сирот: процессы-исполнители обязаны умереть к выходу
        // (шатдаун приложения, завершение теста).
        foreach (var instance in pending)
        {
            try
            {
                instance?.Dispose();
            }
            catch
            {
                // Ошибка деструктора плагина не должна валить завершение.
            }
        }
    }

    /// <summary>Снимает state живых плагинов в модель (вызывается перед сохранением
    /// профиля). Изменения, равные текущим, не поднимают Changed. Каждый узел
    /// собирается на паузе: getState параллельно с process — data race
    /// (VST3-контракт).</summary>
    public void CollectStates()
    {
        Guid[] nodes;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            nodes = [.. _states.Keys];
        }

        foreach (var nodeId in nodes)
        {
            WithPausedChain(nodeId, () => CollectOne(nodeId));
        }
    }

    /// <summary>Живой экземпляр слота (null — слот не загружен). UI-поток, для редактора.</summary>
    public IAudioPlugin? GetSlotInstance(Guid nodeId, int slotIndex)
    {
        lock (_gate)
        {
            if (_disposed ||
                !_states.TryGetValue(nodeId, out var state) ||
                slotIndex < 0 ||
                slotIndex >= state.Instances.Count)
            {
                return null;
            }

            return state.Instances[slotIndex];
        }
    }

    /// <summary>Число попыток создания экземпляров узла (сумма по слотам,
    /// в т.ч. ретраи спавна исполнителя).</summary>
    public int GetSpawnAttempts(Guid nodeId)
    {
        var total = 0;
        foreach (var (key, attempts) in _spawnAttempts)
        {
            if (key.NodeId == nodeId)
            {
                total += attempts;
            }
        }

        return total;
    }

    /// <summary>Число попыток создания экземпляров конкретного слота (I-волна).</summary>
    public int GetSpawnAttempts(Guid nodeId, int slotIndex) =>
        _spawnAttempts.GetValueOrDefault((nodeId, slotIndex));

    /// <summary>
    /// Статус исполнителя узла-плагина для инспектора (null — слоты не
    /// смоделированы). I-волна: собирается ПО СЛОТАМ — узел с несколькими
    /// процессами отдаёт состояние каждого (свой pid/пропуски/ретрай), а
    /// агрегаты сверху честны для пульта и диагностики.
    /// </summary>
    public PluginNodeStatus? GetPluginStatus(Guid nodeId)
    {
        lock (_gate)
        {
            if (_disposed || !_states.TryGetValue(nodeId, out var state))
            {
                return null;
            }

            var node = _graph.FindNode(nodeId);
            var slotCount = Math.Max(node?.Slots.Count ?? 0, state.Instances.Count);
            var slots = new List<SlotStatus>(slotCount);

            var anyLoaded = false;
            var allLoadedAlive = true;
            var pid = 0;
            var drops = 0L;
            var blocks = 0L;
            var attempts = 0;
            var latency = 0;
            var secondsToRetry = 0;
            var errors = new List<string>();

            for (var i = 0; i < slotCount; i++)
            {
                var instance = i < state.Instances.Count ? state.Instances[i] : null;
                var info = instance as IPluginProcessInfo;
                var name = node is not null && i < node.Slots.Count
                    ? node.Slots[i].Name
                    : $"слот {i + 1}";

                var slotAttempts = _spawnAttempts.GetValueOrDefault((nodeId, i));
                attempts += slotAttempts;

                var retrySeconds = 0;
                if (_retries.TryGetValue((nodeId, i), out var retry))
                {
                    retrySeconds = (int)Math.Max(0, (retry.At - Environment.TickCount64 + 999) / 1000);
                }

                if (retrySeconds > 0 && (secondsToRetry == 0 || retrySeconds < secondsToRetry))
                {
                    secondsToRetry = retrySeconds;
                }

                var error = i < state.SlotErrors.Length ? state.SlotErrors[i] : null;
                if (error is not null)
                {
                    // Тот же формат, что в LastErrors: «Имя» (путь): причина.
                    var path = node is not null && i < node.Slots.Count ? node.Slots[i].Path : null;
                    errors.Add(path is null ? $"«{name}»: {error}" : $"«{name}» ({path}): {error}");
                }

                var slotLoaded = info is not null;
                var slotAlive = slotLoaded && info!.ChildAlive;
                if (slotLoaded)
                {
                    anyLoaded = true;
                    allLoadedAlive &= slotAlive;
                    if (pid == 0)
                    {
                        pid = info!.ProcessId;
                    }
                }

                drops += info?.Drops ?? 0;
                blocks += info?.ProcessedBlocks ?? 0;
                latency = Math.Max(latency, info?.LatencySamples ?? 0);

                slots.Add(new SlotStatus(
                    Index: i,
                    Name: name,
                    Loaded: slotLoaded,
                    Alive: slotAlive,
                    ProcessId: info?.ProcessId ?? 0,
                    Drops: info?.Drops ?? 0,
                    ProcessedBlocks: info?.ProcessedBlocks ?? 0,
                    LatencySamples: info?.LatencySamples ?? 0,
                    SpawnAttempts: slotAttempts,
                    SecondsToRetry: retrySeconds,
                    Error: error));
            }

            return new PluginNodeStatus(
                Loaded: anyLoaded,
                Alive: anyLoaded && allLoadedAlive,
                ProcessId: pid,
                Drops: drops,
                ProcessedBlocks: blocks,
                SpawnAttempts: attempts,
                LatencySamples: latency,
                Errors: errors,
                SecondsToRetry: secondsToRetry,
                Slots: slots);
        }
    }

    /// <summary>Принудительный рестарт исполнителей узла (кнопка «Перезапустить»).</summary>
    public void RestartPluginNode(Guid nodeId)
    {
        ProcessBridgePlugin[] bridges;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            // T1: ручной перезапуск сбрасывает бэкофф — попытка немедленная.
            // Х-волна: и карантин зависших модулей — «Перезапустить» возвращает слот в работу.
            ClearNodeRetries(nodeId);
            if (_graph.FindNode(nodeId) is { } node)
            {
                foreach (var slot in node.Slots)
                {
                    _quarantine.RegisterManualReset(Signature(slot));
                }
            }

            if (!_states.TryGetValue(nodeId, out var state))
            {
                return;
            }

            bridges = [.. state.Instances.OfType<ProcessBridgePlugin>()];
        }

        foreach (var bridge in bridges)
        {
            bridge.ForceRestart();
        }

        QueueSync(); // тик (2с) подхватил бы и сам — сразу быстрее
    }

    /// <summary>
    /// Принудительный рестарт ОДНОГО слота (I-волна: контекстное меню карточки,
    /// «⟳» в строке статуса): сброс бэкоффа ЭТОГО слота + немедленная попытка;
    /// соседние слоты не трогаются и их процессы живут.
    /// </summary>
    public void RestartPluginSlot(Guid nodeId, int slotIndex)
    {
        IAudioPlugin? instance;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _retries.TryRemove((nodeId, slotIndex), out _);

            // Х-волна: «⟳» снимает карантин модуля этого слота (ручной сброс).
            var slots = _graph.FindNode(nodeId)?.Slots;
            if (slots is not null && slotIndex >= 0 && slotIndex < slots.Count)
            {
                _quarantine.RegisterManualReset(Signature(slots[slotIndex]));
            }

            instance = _states.TryGetValue(nodeId, out var state) &&
                       slotIndex >= 0 && slotIndex < state.Instances.Count
                ? state.Instances[slotIndex]
                : null;
        }

        (instance as ProcessBridgePlugin)?.ForceRestart();
        QueueSync(); // немедленная сверка, без ожидания тика в2с
    }

    // ===== Внутреннее =====

    /// <summary>План одной итерации: слоты узла на момент снимка + прежнее состояние.</summary>
    private sealed record PlanItem(
        Guid Id,
        IReadOnlyList<PluginSlot> Slots,
        string Identity,
        NodeState? Current,
        bool Paused,
        bool IsPluginNode);

    private sealed class NodeState
    {
        public string Identity = string.Empty;
        public string[] Signatures = [];
        public bool[] Enabled = [];
        public List<IAudioPlugin?> Instances = [];
        public List<string> Errors = [];

        /// <summary>Последняя ошибка каждого слота, выровнена с Instances (I-волна).</summary>
        public string?[] SlotErrors = [];
    }

    private void OnGraphChanged(object? sender, GraphChange e) => QueueSync();

    /// <summary>Коалесцирующая фоновая синхронизация: загрузка плагинов (dlopen,
    /// COM) — секунды; UI-поток обязан оставаться живым.</summary>
    public void QueueSync()
    {
        lock (_gate)
        {
            if (_syncQueued || _disposed)
            {
                return;
            }

            _syncQueued = true;
            SyncTask = Task.Run(() =>
            {
                lock (_gate)
                {
                    _syncQueued = false;
                }

                Sync();
            });
        }
    }

    /// <summary>
    /// Пауза цепочки узла: убирает узел из публикации, ждёт, пока RT-поток
    /// отработает снятую цепочку (VST3-контракт: getState/prepare — вне
    /// process), выполняет действие и возвращает цепочку синхронизацией.
    /// Движок не тянет блоки — выходим по таймауту (RT в таком случае не держит).
    /// </summary>
    private void WithPausedChain(Guid nodeId, Action action)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _paused.Add(nodeId);
            _processor.SetSlotChain(nodeId, []);
        }

        WaitBlocks(_processor.PullCount, count: 2, timeoutMs: 500);

        try
        {
            action();
        }
        finally
        {
            lock (_gate)
            {
                _paused.Remove(nodeId);
            }

            Sync();
        }
    }

    /// <summary>Ждёт приращения счётчика RT-блоков (или таймаута). Вызывать вне _gate.</summary>
    private void WaitBlocks(long from, int count, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (_processor.PullCount - from >= count)
            {
                return;
            }

            Thread.Sleep(2);
        }
    }

    /// <summary>Выгрузка после подтверждения RT-покоя: цепочки уже пере-опубликованы,
    /// ждём пару RT-блоков (или таймаут, если движок не тянет).</summary>
    private void DeferredDispose(IAudioPlugin? instance)
    {
        if (instance is null)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            WaitBlocks(_processor.PullCount, count: 2, timeoutMs: 500);
            try
            {
                instance.Dispose();
            }
            catch
            {
                // Ошибка деструктора плагина не должна валить процесс.
            }
        });
    }

    private void Retry(List<IAudioPlugin?> instances)
    {
        foreach (var instance in instances)
        {
            DeferredDispose(instance);
        }

        instances.Clear();
    }

    private void CollectOne(Guid nodeId)
    {
        lock (_gate)
        {
            if (_disposed || !_states.TryGetValue(nodeId, out var state))
            {
                return;
            }

            var slots = _graph.FindNode(nodeId)?.Slots;
            if (slots is null)
            {
                return;
            }

            for (var i = 0; i < slots.Count && i < state.Instances.Count; i++)
            {
                var instance = state.Instances[i];
                if (instance is null)
                {
                    continue;
                }

                try
                {
                    var bytes = instance.GetState();
                    if (bytes is null || bytes.SequenceEqual(slots[i].State ?? []))
                    {
                        continue;
                    }

                    _graph.SetSlotState(nodeId, i, bytes);
                }
                catch
                {
                    // Плагин может отказаться от state — не критично.
                }
            }
        }
    }

    private static string BuildIdentity(IReadOnlyList<PluginSlot> slots) =>
        string.Join('\n', slots.Select(Signature));

    /// <summary>Бэкофф-состояние ретрая спавна исполнителя узла-плагина.</summary>
    private sealed class RetryState
    {
        public long At;

        public int Delay;

        /// <summary>true — «завис при загрузке» (терпеливые ретраи).</summary>
        public bool Slow;
    }

    /// <summary>
    /// Планирует ретрай спавна СЛОТА (T1: умный бэкофф; I-волна: ключ слота —
    /// бэкоффи соседних слотов независимы). Быстрое падение —2→4→…→60с;
    /// зависание модуля —5→10→…→15мин (бесконечные быстрые ретраи висящего
    /// модуля (класс Clear) только жгут CPU и захламляют лог).
    /// </summary>
    private void ScheduleRetry(Guid nodeId, int slotIndex, bool slow)
    {
        const int fastFirst = 2_000;
        const int fastCap = 60_000;
        const int slowFirst = 300_000; //5 мин
        const int slowCap = 900_000;   //15 мин

        var key = (nodeId, slotIndex);
        var now = Environment.TickCount64;
        if (_retries.TryGetValue(key, out var previous) && previous.Slow == slow)
        {
            var grown = Math.Min(previous.Delay * 2, slow ? slowCap : fastCap);
            _retries[key] = new RetryState { At = now + grown, Delay = grown, Slow = slow };
            return;
        }

        var delay = slow ? slowFirst : fastFirst;
        _retries[key] = new RetryState { At = now + delay, Delay = delay, Slow = slow };
    }

    /// <summary>Сносит все ключи бэкоффа узла (рестарт: попытки НЕ трогаем —
    /// счётчик диагностики должен копиться).</summary>
    private void ClearNodeRetries(Guid nodeId)
    {
        foreach (var key in _retries.Keys.Where(k => k.NodeId == nodeId).ToList())
        {
            _retries.TryRemove(key, out _);
        }
    }

    /// <summary>Сносит все ключи бэкоффа и попыток узла (узел удалён/осиротел).</summary>
    private void ClearNodeKeys(Guid nodeId)
    {
        ClearNodeRetries(nodeId);

        foreach (var key in _spawnAttempts.Keys.Where(k => k.NodeId == nodeId).ToList())
        {
            _spawnAttempts.TryRemove(key, out _);
        }
    }

    /// <summary>Сносит ключи слотов с индексами ≥ count (слоты удалили/переставили).</summary>
    private void PruneSlotKeys(Guid nodeId, int count)
    {
        foreach (var key in _retries.Keys.Where(k => k.NodeId == nodeId && k.Index >= count).ToList())
        {
            _retries.TryRemove(key, out _);
        }

        foreach (var key in _spawnAttempts.Keys.Where(k => k.NodeId == nodeId && k.Index >= count).ToList())
        {
            _spawnAttempts.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// S3: узел-плагин требует пересоздания экземпляров — исполнитель
    /// умер/завис (NeedsRestart) либо спавн падал и бэкофф-интервал вышел.
    /// </summary>
    private bool PluginNeedsRebuild(PlanItem item)
    {
        if (!item.IsPluginNode || item.Current is null)
        {
            return false;
        }

        for (var i = 0; i < item.Slots.Count; i++)
        {
            if (SlotNeedsRebuild(item, i))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Пересоздание конкретного слота (null — спавн падал: ждём бэкофф).</summary>
    private bool SlotNeedsRebuild(PlanItem item, int index)
    {
        if (!item.IsPluginNode || item.Current is null)
        {
            return false;
        }

        var instance = index < item.Current.Instances.Count ? item.Current.Instances[index] : null;
        if (instance is not null)
        {
            // Выгруженный мост пересоздаётся так же, как умерший ребёнок:
            // NeedsRestart у выгруженного = false (канал закрыт) — без этой
            // проверки слот-труп в состоянии никогда бы не ожил.
            // Х-волна: «завис/умер» читаем через IPluginProcessInfo — фейки
            // тестов сообщают NeedsRestart без реального процесса.
            return instance switch
            {
                ProcessBridgePlugin bridge => bridge.NeedsRestart || bridge.Disposed,
                IPluginProcessInfo info => info.NeedsRestart,
                _ => false,
            };
        }

        // Бэкофф СВОЕГО слота: чужой (зависший сосед) не должен ни
        // блокировать эту попытку, ни сбрасываться ею (I-волна).
        return !_retries.TryGetValue((item.Id, index), out var retry) ||
               Environment.TickCount64 >= retry.At;
    }

    private static string Signature(PluginSlot slot) =>
        $"{(int)slot.Format}|{slot.Path}|{slot.PluginId}";

    /// <summary>Текст ошибки карантина (SlotErrors; статус добавит имя и путь).</summary>
    private string QuarantineMessage(string signature)
    {
        var count = _quarantine.FailureCount(signature);
        return _quarantine.LastFailureKind(signature) switch
        {
            PluginFailureKind.Crash =>
                $"модуль аварийно завершается при загрузке ({count} раза, " +
                $"exit=0x{_quarantine.LastExitCode(signature):X8}) и отключён — «Перезапустить» сбросит",
            PluginFailureKind.Timeout =>
                $"модуль зависает при загрузке и отключён ({count} раза) — «Перезапустить» сбросит",
            _ =>
                $"модуль зависает при работе и отключён ({count} зависания) — «Перезапустить» сбросит",
        };
    }

    /// <summary>
    /// Ядовитый отказ загрузки: смерть/зависание процесса-исполнителя, а не
    /// ошибка окружения или штатный graceful-отказ (exit=LoadFailed).
    /// </summary>
    private static bool IsPoisonous(Exception ex, IAudioPlugin? instance) =>
        (ex is PluginLoadException load && load.IsProcessFailure) ||
        instance is ProcessBridgePlugin { LastFailurePoisonous: true };

    private static void CollectDropped(NodeState? state, List<IAudioPlugin?> dropped)
    {
        if (state is null)
        {
            return;
        }

        foreach (var instance in state.Instances)
        {
            dropped.Add(instance);
        }
    }

    /// <summary>
    /// Экземпляры отброшенного (не опубликованного) результата сборки,
    /// кроме переиспользованных из текущего состояния: общий экземпляр
    /// всё ещё стоит в словаре — его выгружать нельзя.
    /// </summary>
    private static void CollectDiscarded(
        NodeState? built,
        NodeState? current,
        List<IAudioPlugin?> dropped)
    {
        if (built is null)
        {
            return;
        }

        for (var i = 0; i < built.Instances.Count; i++)
        {
            var instance = built.Instances[i];
            if (instance is null)
            {
                continue;
            }

            if (current is not null &&
                i < current.Instances.Count &&
                ReferenceEquals(current.Instances[i], instance))
            {
                continue; // переиспользован — остаётся в состоянии
            }

            dropped.Add(instance);
        }
    }

    /// <summary>Загрузка/пересоздание экземпляров плана ВНЕ локов (dlopen/COM).</summary>
    private NodeState BuildInstances(PlanItem item, Stopwatch stopwatch)
    {
        var next = new NodeState
        {
            Identity = item.Identity,
            Signatures = item.Slots.Select(Signature).ToArray(),
            Enabled = item.Slots.Select(static s => s.Enabled).ToArray(),
            SlotErrors = new string?[item.Slots.Count],
        };

        // Несовпавшие старые экземпляры (включая хвост удалённых слотов) —
        // к выгрузке после публикации (DeferredDispose ждёт RT-покой).
        var replaced = new List<IAudioPlugin?>();

        for (var i = 0; i < item.Slots.Count; i++)
        {
            IAudioPlugin? instance = null;

            // Смена слота (другая сигнатура) — ручной сброс карантина НОВОЙ
            // сигнатуры: пользователь заменил модуль, счётчик старого не его.
            if (item.Current is not null &&
                i < item.Current.Signatures.Length &&
                item.Current.Signatures[i] != next.Signatures[i])
            {
                _quarantine.RegisterManualReset(next.Signatures[i]);
            }

            // Карантин (Х-волна): модуль достаточно раз зависал в process() —
            // не спавним, ретрай бессмыслен. Старый экземпляр, если был, уйдёт
            // в отложенную выгрузку после публикации.
            if (item.IsPluginNode && _quarantine.IsQuarantined(next.Signatures[i]))
            {
                if (item.Current is not null && i < item.Current.Instances.Count)
                {
                    replaced.Add(item.Current.Instances[i]);
                }

                _retries.TryRemove((item.Id, i), out _);

                next.SlotErrors[i] = QuarantineMessage(next.Signatures[i]);
                next.Errors.Add(
                    $"«{item.Slots[i].Name}» ({item.Slots[i].Path}): {next.SlotErrors[i]}");
                next.Instances.Add(null);
                continue;
            }

            if (item.Current is not null && i < item.Current.Instances.Count &&
                i < item.Current.Signatures.Length && item.Current.Signatures[i] == next.Signatures[i] &&
                !SlotNeedsRebuild(item, i))
            {
                instance = item.Current.Instances[i];
                next.SlotErrors[i] = i < item.Current.SlotErrors.Length
                    ? item.Current.SlotErrors[i]
                    : null;

                // Х-волна: экземпляр дожил до следующей сверки живым — модуль
                // работает, счётчик зависаний сброшен. Спавн сам по себе не
                // доказательство (модуль может зависнуть в первом же process).
                if (instance is IPluginProcessInfo reused && reused.ChildAlive)
                {
                    _quarantine.RegisterSuccess(next.Signatures[i]);
                }
            }
            else
            {
                // Последнее известное состояние умирающего исполнителя —
                // переезжает в новый экземпляр (только при ТОМ ЖЕ плагине:
                // при смене слота state чужого плагина не нужен).
                byte[]? inherited = null;
                if (item.Current is not null && i < item.Current.Instances.Count)
                {
                    if (i < item.Current.Signatures.Length &&
                        item.Current.Signatures[i] == next.Signatures[i])
                    {
                        inherited = (item.Current.Instances[i] as ProcessBridgePlugin)?.TakePendingState();
                    }

                    replaced.Add(item.Current.Instances[i]);
                }

                // Зависший, но физически живой ребёнок (heartbeat молчит >2с,
                // сам процесс цел): немедленный цикл «спавн→2с→ребилд» жжёт CPU
                // и засоряет лог — класс freqshifter-VST3 (process висит внутри
                // модуля; каждые ~4с новый спавн). Такое пересоздаём терпеливо,
                // как зависание при загрузке (5→10→15 мин). Зависший уже в
                // replaced — его дожжётся отложенная выгрузка. Ручной рестарт
                // (ForceRestartRequested) остаётся немедленным.
                if (item.IsPluginNode &&
                    item.Current is not null && i < item.Current.Instances.Count &&
                    item.Current.Instances[i] is IPluginProcessInfo hung &&
                    hung.NeedsRestart &&
                    !hung.ForceRestartRequested &&
                    hung.ChildPhysicallyAlive)
                {
                    // Х-волна: зависание в process() (ребёнок жив, heartbeat
                    // молчит) считаем по сигнатуре ЭКЗЕМПЛЯРА: слот могли
                    // сменить, пока он висел.
                    var signature = i < item.Current.Signatures.Length
                        ? item.Current.Signatures[i]
                        : next.Signatures[i];
                    if (_quarantine.RegisterFailure(signature, PluginFailureKind.Hang))
                    {
                        // Порог достигнут: ретрай бессмыслен, слот отключён
                        // до ручного сброса («Перезапустить»/смена слота).
                        _retries.TryRemove((item.Id, i), out _);
                        if (signature == next.Signatures[i])
                        {
                            next.SlotErrors[i] = QuarantineMessage(signature);
                            next.Errors.Add(
                                $"«{item.Slots[i].Name}» ({item.Slots[i].Path}): {next.SlotErrors[i]}");
                        }
                    }
                    else
                    {
                        ScheduleRetry(item.Id, i, slow: true);
                    }

                    next.Instances.Add(null);
                    continue;
                }

                if (item.IsPluginNode)
                {
                    _spawnAttempts.AddOrUpdate((item.Id, i), 1, static (_, v) => v + 1);
                }

                try
                {
                    // S5: слоты всегда исполняются в отдельном процессе.
                    // Имя моста — НА СЛОТ (секция/кик/пайп/spec): узел с
                    // несколькими слотами не должен делить ресурсы между детьми.
                    instance = _bridgeFactory(
                        PluginBridge.SlotBridgeId(item.Id, i), item.Slots[i]);

                    var state = item.Slots[i].State ?? inherited;
                    if (state is not null)
                    {
                        instance.SetState(state);
                    }

                    if (_prepared)
                    {
                        instance.Prepare(_sampleRate, _maxBlockFrames, _channels);
                    }

                    if (item.IsPluginNode)
                    {
                        // I-волна: успех СВОЕГО слота сбрасывает бэкофф ТОЛЬКО
                        // его — иначе успешный сосед разрушал slow-бэкофф
                        // зависшего слота (респаун каждые2 с — класс burn).
                        _retries.TryRemove((item.Id, i), out _);
                    }

                    if (stopwatch.ElapsedMilliseconds > 10_000)
                    {
                        // Наблюдаемость вечно-висящей загрузки (отменить нельзя).
                        Trace.WriteLine(
                            $"[Parrhesia.Audio][Warn] слот: «{item.Slots[i].Name}» загружается " +
                            $"уже {stopwatch.ElapsedMilliseconds} мс — плагин висит?");
                    }

                    Trace.WriteLine(
                        $"[Parrhesia.Audio][Info] слот: «{item.Slots[i].Name}» загружен за " +
                        $"{stopwatch.ElapsedMilliseconds} мс");
                }
                catch (Exception ex)
                {
                    // Сломанный плагин не должен ронять граф: слот молчит.
                    Trace.WriteLine(
                        $"[Parrhesia.Audio][Error] слот: «{item.Slots[i].Name}» ({item.Slots[i].Path}) " +
                        $"не загрузился за {stopwatch.ElapsedMilliseconds} мс: {ex.Message}");

                    var error = ex.Message;
                    if (item.IsPluginNode)
                    {
                        // Ядовитый отказ — смерть/зависание процесса-исполнителя
                        // (крэш при загрузке, spawn-timeout), а не ошибка
                        // окружения: считаем по сигнатуре модуля. После порога
                        // слот отключён до ручного сброса, иначе — прежний бэкофф.
                        if (IsPoisonous(ex, instance))
                        {
                            var kind = ex is PluginSpawnTimeoutException
                                ? PluginFailureKind.Timeout
                                : PluginFailureKind.Crash;
                            var exitCode = (ex as PluginProcessCrashException)?.ExitCode ?? 0;
                            if (_quarantine.RegisterFailure(next.Signatures[i], kind, exitCode))
                            {
                                _retries.TryRemove((item.Id, i), out _);
                                error = QuarantineMessage(next.Signatures[i]);
                            }
                            else
                            {
                                ScheduleRetry(item.Id, i, slow: true);
                            }
                        }
                        else
                        {
                            // T1: быстрое падение (битый модуль/окружение) — агрессивный
                            // бэкофф. Ключ — слот: падение одного не перетирает
                            // бэкофф соседа (I-волна).
                            ScheduleRetry(item.Id, i, slow: false);
                        }
                    }

                    next.Errors.Add($"«{item.Slots[i].Name}» ({item.Slots[i].Path}): {error}");
                    next.SlotErrors[i] = error;

                    try
                    {
                        instance?.Dispose();
                    }
                    catch
                    {
                        // Загрузка упала посередине — глотаем ошибку деструктора.
                    }

                    instance = null;
                }
            }

            next.Instances.Add(instance);
        }

        // Хвост удалённых слотов: старые экземпляры выгружаются после публикации.
        if (item.Current is not null)
        {
            for (var i = next.Instances.Count; i < item.Current.Instances.Count; i++)
            {
                replaced.Add(item.Current.Instances[i]);
            }
        }

        foreach (var old in replaced)
        {
            DeferredDispose(old);
        }

        return next;
    }

    private static IAudioPlugin?[] BuildChain(NodeState state)
    {
        var chain = new List<IAudioPlugin?>(state.Instances.Count);
        for (var i = 0; i < state.Instances.Count; i++)
        {
            if (state.Enabled[i] && state.Instances[i] is not null)
            {
                chain.Add(state.Instances[i]);
            }
        }

        return [.. chain];
    }

    private void PrepareInstances(Guid nodeId)
    {
        IAudioPlugin?[] instances;
        int rate, maxBlockFrames, channels;
        lock (_gate)
        {
            if (_disposed || !_states.TryGetValue(nodeId, out var state))
            {
                return;
            }

            instances = [.. state.Instances];
            rate = _sampleRate;
            maxBlockFrames = _maxBlockFrames;
            channels = _channels;
        }

        // Вне лока: пере-подготовка узла-плагина спавнит процесс-исполнитель
        // (секунды) — UI-поток (автосейв/инспектор) не должен ждать.
        foreach (var instance in instances)
        {
            if (instance is null)
            {
                continue;
            }

            try
            {
                instance.Prepare(rate, maxBlockFrames, channels);
            }
            catch (Exception ex)
            {
                // Prepare-отказ оставляет слот «молчащим» (шим вернёт Fail в Process).
                Trace.WriteLine($"[Parrhesia.Audio][Error] слот: prepare не прошёл: {ex.Message}");
            }
        }
    }
}
