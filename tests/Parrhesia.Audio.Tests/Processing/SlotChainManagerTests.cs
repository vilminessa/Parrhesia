using System.Diagnostics;
using Parrhesia.Audio.Processing;
using Parrhesia.Core.Graph;
using Parrhesia.Plugins;

namespace Parrhesia.Audio.Tests.Processing;

/// <summary>
/// P-волна: загрузка плагинов ушла в фон (UI не ждёт dlopen), цепочки
/// публикуются без выгрузки disabled-экземпляров, getState/prepare идут на
/// паузе узла (вне process — VST3-контракт).
/// </summary>
public class SlotChainManagerTests
{
    [Fact]
    public async Task Sync_LoadsInstanceAndPublishesChain()
    {
        var graph = new AudioGraph();
        var source = graph.AddNode("Вход", NodeKind.Source);
        var node = graph.AddNode("Обработка", NodeKind.Plugin);
        var sink = graph.AddNode("Выход", NodeKind.Sink);
        graph.AddRoute(source.Id, sink.Id, out _);
        graph.AddRoute(source.Id, node.Id, out _);
        graph.AddRoute(node.Id, sink.Id, out _);

        using var processor = new GraphProcessor(graph);
        processor.SetInput(source.Id, new ConstantInput(0.5f));
        var factory = new FakeFactory();
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) => factory.Create(slot));

        graph.AddSlot(node.Id, new PluginSlot { Path = "a.clap", PluginId = "a", Name = "A" });
        await manager.SyncTask;

        Assert.Equal(1, factory.Created);
        // Сумма на sink: сухая0,5 + влажная (0,5×2) =1,5.
        Assert.Equal(1.5f, Process(processor, sink.Id)[0], 3);
        Assert.Empty(manager.LastErrors);
    }

    [Fact]
    public async Task ToggleEnabled_ReusesInstanceWithoutReload()
    {
        var (graph, source, node, sink) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        processor.SetInput(source.Id, new ConstantInput(0.5f));
        var factory = new FakeFactory();
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) => factory.Create(slot));
        graph.AddSlot(node.Id, new PluginSlot { Path = "a.clap", PluginId = "a" });
        await manager.SyncTask;

        graph.SetSlotEnabled(node.Id, 0, false);
        await manager.SyncTask;

        Assert.Equal(1, factory.Created); // переключение Enabled не перезагружает DLL
        // Слот выключен: сухая0,5 + влажная0,5 =1,0.
        Assert.Equal(1.0f, Process(processor, sink.Id)[0], 3);

        graph.SetSlotEnabled(node.Id, 0, true);
        await manager.SyncTask;
        Assert.Equal(1, factory.Created);
        // Слот включён: сухая0,5 + влажная (0,5×2) =1,5.
        Assert.Equal(1.5f, Process(processor, sink.Id)[0], 3);
    }

    [Fact]
    public async Task DisabledSlot_InstanceSurvivesReEnable()
    {
        // Регрессия P-волны: публикация цепочки БЕЗ disabled-слота раньше
        // вела к отложенной выгрузке живого экземпляра — re-enable работал
        // на освобождённой памяти (AV в рантайме).
        var (graph, source, node, sink) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        processor.SetInput(source.Id, new ConstantInput(0.5f));
        var factory = new FakeFactory();
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) => factory.Create(slot));
        graph.AddSlot(node.Id, new PluginSlot { Path = "a.clap", PluginId = "a" });
        await manager.SyncTask;

        graph.SetSlotEnabled(node.Id, 0, false);
        await manager.SyncTask;
        await Task.Delay(700); // прежний баг: dispose через «греc-таймер»

        var instance = factory.Instances[0];
        Assert.False(instance.Disposed);

        graph.SetSlotEnabled(node.Id, 0, true);
        await manager.SyncTask;

        Assert.Same(instance, factory.Instances[0]);
        Assert.Equal(1.5f, Process(processor, sink.Id)[0], 3);
    }

    [Fact]
    public async Task ChangingPath_ReloadsAndDisposesOldDeferred()
    {
        var (graph, _, node, _) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        var factory = new FakeFactory();
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) => factory.Create(slot));
        graph.AddSlot(node.Id, new PluginSlot { Path = "a.clap", PluginId = "a" });
        await manager.SyncTask;

        var first = factory.Instances[0];

        graph.RemoveSlot(node.Id, 0);
        graph.AddSlot(node.Id, new PluginSlot { Path = "b.clap", PluginId = "b" });
        await manager.SyncTask;

        Assert.Equal(2, factory.Created);
        Assert.False(first.Disposed); // отложенная выгрузка — RT мог ещё держать

        // Выгрузка — по подтверждению RT-покоя либо таймауту (движок не тянет).
        await Task.Delay(1200);
        Assert.True(first.Disposed);
    }

    [Fact]
    public async Task LoadFailure_CollectsErrorAndKeepsPassthrough()
    {
        var (graph, source, node, sink) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        processor.SetInput(source.Id, new ConstantInput(0.5f));
        using var manager = new SlotChainManager(
            graph,
            processor,
            bridgeFactory: (_, _) => throw new PluginLoadException("нет модуля"));

        graph.AddSlot(node.Id, new PluginSlot { Path = "битый.clap", PluginId = "x", Name = "Битый" });
        await manager.SyncTask;

        Assert.Single(manager.LastErrors);
        Assert.Contains("нет модуля", manager.LastErrors[0]);
        // Слот молчит: сухая0,5 + влажная0,5 =1,0.
        Assert.Equal(1.0f, Process(processor, sink.Id)[0], 3);
    }

    [Fact]
    public async Task Prepare_PropagatesFormatToInstances()
    {
        var (graph, _, node, _) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        var factory = new FakeFactory();
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) => factory.Create(slot));
        graph.AddSlot(node.Id, new PluginSlot { Path = "a.clap", PluginId = "a" });
        await manager.SyncTask;

        manager.Prepare(44100, 4410, 2);

        var instance = Assert.Single(factory.Instances);
        Assert.True(instance.Prepared);
        Assert.Equal(44100, instance.SampleRate);
        Assert.Equal(4410, instance.MaxBlock);
    }

    [Fact]
    public async Task Republish_OnBenignGraphChange_DoesNotDisposeLiveInstances()
    {
        // Регрессия: SetSlotChain при каждом Changed публикует новый массив
        // с ТЕМИ ЖЕ инстансами — выгрузка старого массива целиком убивала
        // бы плагины через500 мс после любой правки гейна.
        var (graph, _, node, _) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        var factory = new FakeFactory();
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) => factory.Create(slot));
        graph.AddSlot(node.Id, new PluginSlot { Path = "a.clap", PluginId = "a" });
        await manager.SyncTask;

        graph.SetNodeGain(node.Id, 0.5f); // безобидная правка → Changed → ре-публикация
        await manager.SyncTask;

        await Task.Delay(700);
        Assert.False(factory.Instances[0].Disposed);
    }

    [Fact]
    public async Task CollectStates_WritesPluginStateIntoModel()
    {
        var (graph, _, node, _) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        var factory = new FakeFactory { State = [7, 7, 7] };
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) => factory.Create(slot));
        graph.AddSlot(node.Id, new PluginSlot { Path = "a.clap", PluginId = "a" });
        await manager.SyncTask;

        var changes = 0;
        void Count(object? _, GraphChange e) => changes++;
        graph.Changed += Count;

        manager.CollectStates();
        Assert.Equal(new byte[] { 7, 7, 7 }, node.Slots[0].State);

        // Повторный снимок с теми же байтами — без новых событий Changed.
        var before = changes;
        manager.CollectStates();
        Assert.Equal(before, changes);
    }

    [Fact]
    public async Task ReplaceWith_KeepsInstancesByIdentity()
    {
        // Переключение профилей (ReplaceWith сохраняет id узлов) не должно
        // перезагружать плагины при совпадении path/id.
        var (graph, _, node, _) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        var factory = new FakeFactory();
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) => factory.Create(slot));
        graph.AddSlot(node.Id, new PluginSlot { Path = "a.clap", PluginId = "a" });
        await manager.SyncTask;

        var copy = new AudioGraph();
        copy.ReplaceWith(graph);
        graph.ReplaceWith(copy);
        await manager.SyncTask;

        Assert.Equal(1, factory.Created);
    }

    [Fact]
    public async Task Sync_LoadsInBackground_NotBlockingCaller()
    {
        // UI-поток: клик «+ слот» не должен ждать dlopen (секунды у реальных
        // VST3) — загрузка уходит в фон (P-волна «зависание»).
        var (graph, _, node, _) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        var factory = new FakeFactory { CreateDelayMs = 300 };
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) => factory.Create(slot));

        var stopwatch = Stopwatch.StartNew();
        graph.AddSlot(node.Id, new PluginSlot { Path = "медленный.vst3", PluginId = "slow" });
        var elapsed = stopwatch.ElapsedMilliseconds;

        Assert.True(elapsed < 250, $"AddSlot занял {elapsed} мс — загрузка на вызывающем потоке");
        await manager.SyncTask;
        Assert.Equal(1, factory.Created);
    }

    [Fact]
    public async Task CollectStates_NeverOverlapsProcess()
    {
        // VST3-контракт: getState параллельно с process — data race, роняющая
        // рантайм. Пауза цепочки перед снимком исключает пересечение.
        var (graph, source, node, sink) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        processor.SetInput(source.Id, new ConstantInput(0.5f));
        var factory = new FakeFactory { Racing = true };
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) => factory.Create(slot));
        graph.AddSlot(node.Id, new PluginSlot { Path = "a.clap", PluginId = "a" });
        await manager.SyncTask;

        var pumping = true;
        var pump = Task.Run(() =>
        {
            while (Volatile.Read(ref pumping))
            {
                Process(processor, sink.Id, frames: 16);
            }
        });

        for (var i = 0; i < 10; i++)
        {
            manager.CollectStates();
            await Task.Delay(10);
        }

        Volatile.Write(ref pumping, false);
        await pump;

        Assert.False(factory.Instances[0].OverlapDetected);
    }

    [Fact]
    public async Task PluginNode_GetChain_PublishedAndProcessed()
    {
        // S-волна: узел-плагин получает слот-вставку и обрабатывает сигнал
        // (суммарный вход → плагин ×2 → выход), как шина.
        var graph = new AudioGraph();
        var source = graph.AddNode("Вход", NodeKind.Source);
        var plugin = graph.AddNode("Компрессор", NodeKind.Plugin);
        var sink = graph.AddNode("Выход", NodeKind.Sink);
        graph.AddRoute(source.Id, plugin.Id, out _);
        graph.AddRoute(plugin.Id, sink.Id, out _);

        using var processor = new GraphProcessor(graph);
        processor.SetInput(source.Id, new ConstantInput(0.5f));
        var factory = new FakeFactory();

        // Узлы-плагины идут через мост-фабрику (S2): подменяем её фейком,
        // чтобы не спавнить настоящий процесс-исполнитель.
        using var manager = new SlotChainManager(
            graph, processor, bridgeFactory: (_, slot) => factory.Create(slot));

        graph.AddSlot(plugin.Id, new PluginSlot { Path = "a.clap", PluginId = "a" });
        await manager.SyncTask;

        Assert.Equal(1, factory.Created);
        Assert.Empty(manager.LastErrors);
        // Сигнал:0,5 → плагин ×2 =1,0 на sink.
        Assert.Equal(1.0f, Process(processor, sink.Id)[0], 3);
    }

    [Fact]
    public async Task SpawnTimeout_SchedulesPatientRetry()
    {
        // T1: зависание модуля (spawn-timeout, класс Clear) — терпеливые
        // ретраи (раз в5+ мин), а не вечные15с-циклы.
        var (graph, _, node, _) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        using var manager = new SlotChainManager(
            graph, processor, bridgeFactory: (_, _) => throw new PluginSpawnTimeoutException("завис"));
        graph.AddSlot(node.Id, new PluginSlot { Path = "вис.vst3", PluginId = "v", Name = "Вис" });
        await manager.SyncTask;

        var status = manager.GetPluginStatus(node.Id);
        Assert.True(status is { Loaded: false });
        Assert.Equal(1, status!.SpawnAttempts);
        Assert.InRange(status.SecondsToRetry, 250, 300); //5 мин
        Assert.Single(manager.LastErrors);
    }

    [Fact]
    public async Task FastFailure_SchedulesAggressiveRetry()
    {
        // T1: быстрое падение (битый модуль) — ретраи агрессивные (секунды).
        var (graph, _, node, _) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        using var manager = new SlotChainManager(
            graph, processor, bridgeFactory: (_, _) => throw new PluginLoadException("битый"));
        graph.AddSlot(node.Id, new PluginSlot { Path = "битый.vst3", PluginId = "b", Name = "Битый" });
        await manager.SyncTask;

        var status = manager.GetPluginStatus(node.Id);
        Assert.True(status is { Loaded: false });
        Assert.InRange(status!.SecondsToRetry, 0, 2);
    }

    [Fact]
    public async Task Restart_ResetsBackoff_ImmediateRetry()
    {
        // T1: кнопка «Перезапустить» сбрасывает бэкофф — попытка немедленная.
        var (graph, _, node, _) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        using var manager = new SlotChainManager(
            graph, processor, bridgeFactory: (_, _) => throw new PluginSpawnTimeoutException("завис"));
        graph.AddSlot(node.Id, new PluginSlot { Path = "вис.vst3", PluginId = "v", Name = "Вис" });
        await manager.SyncTask;
        Assert.Equal(1, manager.GetSpawnAttempts(node.Id));

        manager.RestartPluginNode(node.Id);

        var deadline = Environment.TickCount64 + 3000;
        while (Environment.TickCount64 < deadline && manager.GetSpawnAttempts(node.Id) < 2)
        {
            await Task.Delay(50);
        }

        Assert.Equal(2, manager.GetSpawnAttempts(node.Id)); // попытка сразу, без5-мин ожидания
    }

    [Fact]
    public async Task PauseBetweenPhases_DiscardsFreshBuildAndRebuildsAfterUnpause()
    {
        // Регресс «зомби-слота» (гонка T-волны): пауза CollectStates/Prepare
        // встала МЕЖДУ фазами B и C — свежая сборка отбрасывалась без
        // выгрузки (живой ребёнок-исполнитель становился сиротой), а в
        // словаре оставался уже выгруженный мост: NeedsRestart у него false,
        // и слот навсегда молчал в обход (жёлтая точка, инспектор врал).
        var (graph, source, node, sink) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        processor.SetInput(source.Id, new ConstantInput(0.5f));
        var factory = new FakeFactory();
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) => factory.Create(slot));

        graph.AddSlot(node.Id, new PluginSlot { Path = "a.clap", PluginId = "a", Name = "A" });
        await manager.SyncTask;
        var first = factory.Instances[0];

        // Свежая сборка «b» СПИТ в Create (dlopen-задержка) — в это окно
        // CollectStates успевает открыть паузу узла.
        factory.CreateDelayMs = 1500;
        graph.RemoveSlot(node.Id, 0);
        graph.AddSlot(node.Id, new PluginSlot { Path = "b.clap", PluginId = "b", Name = "B" });
        var sync = manager.SyncTask;
        var deadline = Environment.TickCount64 + 5000;
        while (factory.CreateStarted < 2 && Environment.TickCount64 < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal(2, factory.CreateStarted); // фаза B «b» уже пошла — пауза откроется впереди фазы C

        first.BlockGetState = new ManualResetEventSlim(false);
        var collect = Task.Run(() => manager.CollectStates());
        deadline = Environment.TickCount64 + 3000;
        while (!first.GetStateEntered && Environment.TickCount64 < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(first.GetStateEntered); // пауза открыта, пока Create «b» ещё спит

        await sync;                         // фаза C: откат свежей сборки под паузой

        first.BlockGetState.Set();          // CollectOne кончился → finally-Sync пересобирает узел
        await collect;
        await manager.SyncTask;

        Assert.Equal(3, factory.Created);
        await Task.Delay(1200); // отложенная выгрузка (ждём RT-покоя по таймауту)

        Assert.True(
            factory.Instances[1].Disposed,
            "отброшенная под паузой сборка не выгружена — ребёнок-исполнитель остался бы сиротой");
        Assert.False(factory.Instances[2].Disposed, "пересобранный после паузы экземпляр должен быть жив");
        Assert.True(factory.Instances[0].Disposed, "старое состояние снято — его экземпляр выгружен");

        // Узел ожил: цепь снова мокрит (сухая 0,5 + влажная 1,0).
        Assert.Equal(1.5f, Process(processor, sink.Id)[0], 3);
        Assert.Empty(manager.LastErrors);
    }

    [Fact]
    public async Task IdentityChangedMidBuild_DiscardedBuildDisposed()
    {
        // Регресс: модель меняется ПОСРЕДИ фазы B (OnCreate) — фаза C
        // отбрасывает устаревший результат. Раньше список dropped
        // собирался и бросался на полу: свежие экземпляры (с живыми
        // детьми-исполнителями) никогда не выгружались.
        var (graph, source, node, sink) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        processor.SetInput(source.Id, new ConstantInput(0.5f));
        var factory = new FakeFactory();
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) => factory.Create(slot));

        graph.AddSlot(node.Id, new PluginSlot { Path = "a.clap", PluginId = "a", Name = "A" });
        await manager.SyncTask;

        // Первая свежая сборка («b») при входе в Create переводит модель в «c» —
        // план устаревает между фазами A и C.
        var flipped = false;
        factory.OnCreate = () =>
        {
            if (flipped)
            {
                return;
            }

            flipped = true;
            graph.RemoveSlot(node.Id, 0);
            graph.AddSlot(node.Id, new PluginSlot { Path = "c.clap", PluginId = "c", Name = "C" });
        };

        graph.RemoveSlot(node.Id, 0);
        graph.AddSlot(node.Id, new PluginSlot { Path = "b.clap", PluginId = "b", Name = "B" });
        await manager.SyncTask; // цикл SyncOnce догоняет модель до стабильности

        var deadline = Environment.TickCount64 + 5000;
        while (factory.Created < 3 && Environment.TickCount64 < deadline)
        {
            await Task.Delay(20);
        }

        await manager.SyncTask;
        await Task.Delay(1200); // отложенная выгрузка

        var discarded = factory.Instances.First(p => p.Name == "b.clap");
        Assert.True(discarded.Disposed, "отброшенный по несвежести результат не выгружен — утечка живого исполнителя");
        var alive = factory.Instances.First(p => p.Name == "c.clap");
        Assert.False(alive.Disposed, "опубликованный экземпляр обязан быть жив");
        Assert.Equal(1.5f, Process(processor, sink.Id)[0], 3);
        Assert.Empty(manager.LastErrors);
    }

    // ===== I-волна: слотовая гранулярность =====

    [Fact]
    public async Task MultiSlot_MixedFailures_KeepIndependentBackoff()
    {
        // Регресс I-волны: бэкоффи слотов жили в одном RetryState узла —
        // быстрое падение соседа B перетирало slow-бэкофф зависшего A
        // (и наоборот). Теперь слоты независимы: A ждёт 5 мин, B — секунды.
        var (graph, _, node, _) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) =>
            slot.Path.StartsWith("вис")
                ? throw new PluginSpawnTimeoutException("завис")
                : throw new PluginLoadException("битый"));

        graph.AddSlot(node.Id, new PluginSlot { Path = "вис.vst3", PluginId = "v", Name = "Вис" });
        await manager.SyncTask;
        graph.AddSlot(node.Id, new PluginSlot { Path = "битый.vst3", PluginId = "b", Name = "Битый" });
        await manager.SyncTask;

        var status = manager.GetPluginStatus(node.Id);
        Assert.True(status is { Loaded: false });
        Assert.Equal(2, status!.Slots.Count);
        Assert.InRange(status.Slots[0].SecondsToRetry, 250, 300); // slow: 5 мин
        Assert.InRange(status.Slots[1].SecondsToRetry, 0, 2);     // fast: 2 с
        Assert.Equal(2, status.SpawnAttempts);                    // попытка по разу на слот
        Assert.Equal(1, manager.GetSpawnAttempts(node.Id, 0));
        Assert.Equal(1, manager.GetSpawnAttempts(node.Id, 1));
    }

    [Fact]
    public async Task MultiSlot_SiblingSuccessDoesNotResetHangBackoff()
    {
        // Регресс I-волны (burn-цикл freqshifter): успех слота B сбрасывал
        // `_retries` УЗЛА целиком — slow-бэкофф зависшего A стирался, и A
        // респаунился каждые ~2 с. Успех сбрасывает бэкофф только своего слота.
        var (graph, _, node, _) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        var factory = new FakeFactory();
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) =>
            slot.Path.StartsWith("вис")
                ? throw new PluginSpawnTimeoutException("завис")
                : factory.Create(slot));

        graph.AddSlot(node.Id, new PluginSlot { Path = "вис.vst3", PluginId = "v", Name = "Вис" });
        await manager.SyncTask;
        graph.AddSlot(node.Id, new PluginSlot { Path = "ok.clap", PluginId = "ok", Name = "Ок" });
        await manager.SyncTask;

        var status = manager.GetPluginStatus(node.Id);
        Assert.True(status is { Loaded: true }, "здоровый слот B обязан быть загружен");
        Assert.True(
            status!.Slots[0].SecondsToRetry > 200,
            $"slow-бэкофф зависшего слота сброшен успехом соседа: {status.Slots[0].SecondsToRetry} с");
        Assert.Equal(1, factory.Created);
        Assert.Equal(1, manager.GetSpawnAttempts(node.Id, 1));
    }

    [Fact]
    public async Task MultiSlot_HealthySiblingNotRecreated()
    {
        // Гард: пересборка узла из-за упавшего слота не должна пересоздавать
        // здорового соседа (сигнатура та же, бэкофф его не касается).
        var (graph, _, node, _) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        var factory = new FakeFactory();
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) =>
            slot.Path.StartsWith("битый")
                ? throw new PluginLoadException("битый")
                : factory.Create(slot));

        graph.AddSlot(node.Id, new PluginSlot { Path = "ok.clap", PluginId = "ok", Name = "Ок" });
        await manager.SyncTask;
        graph.AddSlot(node.Id, new PluginSlot { Path = "битый.vst3", PluginId = "b", Name = "Битый" });
        await manager.SyncTask;

        var healthy = factory.Instances[0];
        for (var i = 0; i < 5; i++)
        {
            manager.QueueSync();
            await manager.SyncTask;
            await Task.Delay(30);
        }

        Assert.Equal(1, factory.Created); // здоровый слот не пересоздавался
        Assert.Same(healthy, factory.Instances[0]);
        Assert.False(healthy.Disposed);
        Assert.Equal(1, manager.GetSpawnAttempts(node.Id, 0));
        Assert.Equal(1, manager.GetSpawnAttempts(node.Id, 1)); // бэкофф держит попытки
        Assert.Equal(2, manager.GetSpawnAttempts(node.Id));    // агрегат = сумма по слотам
    }

    [Fact]
    public async Task MultiSlot_StatusListsBothProcesses()
    {
        // I-волна: статус узла с двумя процессами — по-слотовой снимок
        // (раньше GetPluginStatus брал первый мост и врал про узел).
        var (graph, _, node, _) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        var factory = new FakeFactory();
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) => factory.Create(slot));

        graph.AddSlot(node.Id, new PluginSlot { Path = "a.clap", PluginId = "a", Name = "A" });
        await manager.SyncTask;
        graph.AddSlot(node.Id, new PluginSlot { Path = "b.clap", PluginId = "b", Name = "B" });
        await manager.SyncTask;

        factory.Instances[0].ProcessId = 111;
        factory.Instances[1].ProcessId = 222;

        var status = manager.GetPluginStatus(node.Id);
        Assert.True(status is { Loaded: true, Alive: true });
        Assert.Equal(2, status!.Slots.Count);
        Assert.Equal("A", status.Slots[0].Name);
        Assert.Equal("B", status.Slots[1].Name);
        Assert.True(status.Slots[0].Alive);
        Assert.True(status.Slots[1].Alive);
        Assert.Equal(111, status.Slots[0].ProcessId);
        Assert.Equal(222, status.Slots[1].ProcessId);
        Assert.Equal(111, status.ProcessId); // агрегат — первый ненулевой pid
        Assert.Equal(2, status.SpawnAttempts);
    }

    [Fact]
    public async Task MultiSlot_ErrorAttributedToItsSlot()
    {
        // Ошибка падения слота приписана ЕМУ (SlotErrors выровнен с Instances),
        // а не теряется в общем списке.
        var (graph, _, node, _) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        var factory = new FakeFactory();
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) =>
            slot.Path.StartsWith("битый")
                ? throw new PluginLoadException("нет модуля")
                : factory.Create(slot));

        graph.AddSlot(node.Id, new PluginSlot { Path = "битый.vst3", PluginId = "b", Name = "Битый" });
        await manager.SyncTask;
        graph.AddSlot(node.Id, new PluginSlot { Path = "ok.clap", PluginId = "ok", Name = "Ок" });
        await manager.SyncTask;

        var status = manager.GetPluginStatus(node.Id);
        Assert.NotNull(status);
        Assert.Equal("нет модуля", status!.Slots[0].Error);
        Assert.Null(status.Slots[1].Error);
        Assert.Single(status.Errors);
        Assert.Contains("Битый", status.Errors[0]);
    }

    [Fact]
    public async Task MultiSlot_RestartSlotOnlyTouchesThatSlot()
    {
        // Кнопка «⟳» слота: немедленная попытка ТОЛЬКО у выбранного слота,
        // бэкофф соседа не сбрасывается и его счётчик попыток не растёт.
        var (graph, _, node, _) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, _) =>
            throw new PluginSpawnTimeoutException("завис"));

        graph.AddSlot(node.Id, new PluginSlot { Path = "a.vst3", PluginId = "a", Name = "A" });
        await manager.SyncTask;
        graph.AddSlot(node.Id, new PluginSlot { Path = "b.vst3", PluginId = "b", Name = "B" });
        await manager.SyncTask;
        Assert.Equal(1, manager.GetSpawnAttempts(node.Id, 0));
        Assert.Equal(1, manager.GetSpawnAttempts(node.Id, 1));

        manager.RestartPluginSlot(node.Id, 0);

        var deadline = Environment.TickCount64 + 3000;
        while (Environment.TickCount64 < deadline && manager.GetSpawnAttempts(node.Id, 0) < 2)
        {
            await Task.Delay(50);
        }

        Assert.Equal(2, manager.GetSpawnAttempts(node.Id, 0)); // немедленная попытка
        Assert.Equal(1, manager.GetSpawnAttempts(node.Id, 1)); // сосед в своём бэкоффе
    }

    [Fact]
    public async Task HangRepeated_QuarantinesModule_NoSpawnUntilRestart()
    {
        // Х-волна: модуль зависает ВНУТРИ process() (ребёнок жив, heartbeat
        // молчит). После 3 зависаний слот не спавнится (иначе хост вечно
        // перезапускал бы «живого зависшего»), статус объясняет причину,
        // «⟳» снимает карантин.
        var (graph, _, node, _) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        var factory = new FakeFactory { CreateHung = true };
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, slot) => factory.Create(slot));

        var slot = new PluginSlot { Path = "вис.vst3", PluginId = "v", Name = "Вис" };
        for (var round = 0; round < PluginQuarantinePolicy.FailureThreshold; round++)
        {
            graph.AddSlot(node.Id, slot);
            await manager.SyncTask; // спавн
            manager.QueueSync();
            await manager.SyncTask; // наблюдение зависания → +1

            Assert.Equal(round + 1, factory.Created);

            if (round < PluginQuarantinePolicy.FailureThreshold - 1)
            {
                // Снять слот: его slow-бэкофф уходит с ключами (в проде ждали бы5 мин).
                graph.RemoveSlot(node.Id, 0);
                await manager.SyncTask;
            }
        }

        // Карантин: новые синхронизации фабрику не зовут.
        manager.QueueSync();
        await manager.SyncTask;
        manager.QueueSync();
        await manager.SyncTask;
        Assert.Equal(PluginQuarantinePolicy.FailureThreshold, factory.Created);

        var status = manager.GetPluginStatus(node.Id);
        Assert.NotNull(status);
        Assert.False(status!.Loaded);
        Assert.Contains(status.Errors, e => e.Contains("зависает") && e.Contains("Перезапустить"));
        Assert.Contains("зависает", status.Slots[0].Error!);

        // «⟳» снимает карантин: немедленный спавн.
        manager.RestartPluginSlot(node.Id, 0);
        await manager.SyncTask;
        Assert.Equal(PluginQuarantinePolicy.FailureThreshold + 1, factory.Created);
    }

    [Fact]
    public async Task CrashOnSpawn_QuarantinesModule_NoSpawnUntilRestart()
    {
        // Контейнмент: модуль, который при КАЖДОМ спавне аварийно умирает
        // (AV, exit=0xC0000005), после 3 отказов подряд не спавнится вовсе;
        // статус объясняет причину с кодом выхода, «⟳» снимает карантин.
        var (graph, _, node, _) = BuildGraph();
        using var processor = new GraphProcessor(graph);
        var attempts = 0;
        using var manager = new SlotChainManager(graph, processor, bridgeFactory: (_, _) =>
        {
            attempts++;
            throw new PluginProcessCrashException(
                "исполнитель умер при загрузке «Яд» (exit=0xC0000005)",
                unchecked((int)0xC0000005));
        });

        var slot = new PluginSlot { Path = "яд.vst3", PluginId = "y", Name = "Яд" };
        for (var round = 0; round < PluginQuarantinePolicy.FailureThreshold; round++)
        {
            graph.AddSlot(node.Id, slot);
            await manager.SyncTask;
            Assert.Equal(round + 1, attempts);

            if (round < PluginQuarantinePolicy.FailureThreshold - 1)
            {
                graph.RemoveSlot(node.Id, 0);
                await manager.SyncTask; // ключи бэкоффа уходят вместе со слотом
            }
        }

        // Карантин: новые синхронизации фабрику не зовут.
        manager.QueueSync();
        await manager.SyncTask;
        manager.QueueSync();
        await manager.SyncTask;
        Assert.Equal(PluginQuarantinePolicy.FailureThreshold, attempts);

        var status = manager.GetPluginStatus(node.Id);
        Assert.NotNull(status);
        Assert.False(status!.Loaded);
        Assert.Contains(status.Errors, e => e.Contains("аварийно") && e.Contains("exit=0x"));
        Assert.Contains("аварийно", status.Slots[0].Error!);

        // «⟳» снимает карантин: немедленная новая попытка.
        manager.RestartPluginSlot(node.Id, 0);
        await manager.SyncTask;
        Assert.Equal(PluginQuarantinePolicy.FailureThreshold + 1, attempts);
    }

    private static (AudioGraph Graph, AudioNode Source, AudioNode Node, AudioNode Sink) BuildGraph()
    {
        var graph = new AudioGraph();
        var source = graph.AddNode("Вход", NodeKind.Source);
        var node = graph.AddNode("Обработка", NodeKind.Plugin);
        var sink = graph.AddNode("Выход", NodeKind.Sink);
        graph.AddRoute(source.Id, sink.Id, out _);
        graph.AddRoute(source.Id, node.Id, out _);
        graph.AddRoute(node.Id, sink.Id, out _);
        return (graph, source, node, sink);
    }

    private static float[] Process(GraphProcessor processor, Guid sinkId, int frames = 8)
    {
        // Один вызов = один аудио-цикл: вручную переводим эпоху (в рантайме
        // эпохальный кэш сам решает, пересчитывать ли — см. GraphProcessor).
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

    private sealed class FakeFactory
    {
        public int Created { get; private set; }
        public List<FakePlugin> Instances { get; } = [];

        public byte[]? State { get; set; }

        /// <summary>Искусственная задержка «dlopen» (мс) для теста фона.</summary>
        public int CreateDelayMs { get; set; }

        /// <summary>Создавать плагин, ловящий пересечение process/getState.</summary>
        public bool Racing { get; set; }

        /// <summary>Число ВХОЖДЕНИЙ в Create (в т.ч. падавшие) — ловля «сборка уже началась».</summary>
        public int CreateStarted { get; private set; }

        /// <summary>Хук в начале Create — имитация изменения модели посреди фазы B.</summary>
        public Action? OnCreate { get; set; }

        /// <summary>Создавать «зависший, но физически живой» мост (Х-волна: NeedsRestart без heartbeat).</summary>
        public bool CreateHung { get; set; }

        public IAudioPlugin Create(PluginSlot slot)
        {
            CreateStarted++;
            OnCreate?.Invoke();

            if (CreateDelayMs > 0)
            {
                Thread.Sleep(CreateDelayMs);
            }

            Created++;
            var plugin = new FakePlugin(slot.Path) { State = State, NeedsRestart = CreateHung };
            if (Racing)
            {
                plugin.RaceWatch = true;
            }

            Instances.Add(plugin);
            return plugin;
        }
    }

    private sealed class FakePlugin(string path) : IAudioPlugin, IPluginProcessInfo
    {
        private int _nodey;

        public string Name => path;
        public int LatencySamples => 0;
        public bool Prepared { get; private set; }
        public bool Disposed { get; private set; }
        public int SampleRate { get; private set; }
        public int MaxBlock { get; private set; }
        public byte[]? State { get; set; }

        // IPluginProcessInfo (I-волна): по-слотовой статус без реальных процессов.
        public int ProcessId { get; set; }
        public bool ChildAlive => !Disposed;
        public long Drops => 0;
        public long ProcessedBlocks => 0;
        public bool NeedsRestart { get; set; }

        /// <summary>Процесс физически жив (Х-волна: «завис», а не умер).</summary>
        public bool ChildPhysicallyAlive { get; set; } = true;

        /// <summary>Включает «гонку-ловушку»: GetState фиксирует пересечение с Process.</summary>
        public bool RaceWatch { get; set; }

        public bool OverlapDetected { get; private set; }

        /// <summary>Гейт GetState — держит паузу узла (CollectOne) открытой.</summary>
        public ManualResetEventSlim? BlockGetState { get; set; }

        /// <summary>GetState вошёл (пауза открыта) — сигнал тесту.</summary>
        public bool GetStateEntered { get; private set; }

        public void Prepare(int sampleRate, int maxBlockFrames, int channels)
        {
            Prepared = true;
            SampleRate = sampleRate;
            MaxBlock = maxBlockFrames;
        }

        public void Process(Span<float> interleaved, int frames)
        {
            if (RaceWatch)
            {
                Interlocked.Increment(ref _nodey);
                Thread.Sleep(1); // имитация работы плагина внутри process
                Interlocked.Decrement(ref _nodey);
            }

            for (var i = 0; i < interleaved.Length; i++)
            {
                interleaved[i] *= 2f;
            }
        }

        public byte[]? GetState()
        {
            GetStateEntered = true;
            BlockGetState?.Wait(TimeSpan.FromSeconds(5));

            if (RaceWatch && Volatile.Read(ref _nodey) != 0)
            {
                OverlapDetected = true;
            }

            return State;
        }

        public void SetState(byte[]? state) => State = state;

        public void Dispose() => Disposed = true;
    }
}
