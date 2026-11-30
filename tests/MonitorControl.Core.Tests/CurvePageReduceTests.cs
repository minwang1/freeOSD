using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.App.ViewModels.Curve;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.Core.Tests;

/// <summary>
/// 曲线状态树（Core 纯归约器 + App 侧按显示器缓存/Effect）的硬件无关检查。
/// 覆盖计划第 8 节的验收点：动作转移、身份/版本校验、切换隔离、持久化等价、淘汰与重插、
/// <c>CanToggleAuto</c> 派生、保存失败保留内存态、串行队列与 Flush 顺序。
/// </summary>
internal static class CurvePageReduceTests
{
    private static readonly MonitorId MonitorA = new("DISPLAY1|0|DescriptionA");
    private static readonly MonitorId MonitorB = new("DISPLAY2|1|DescriptionB");

    // ---- 1. 每个动作的状态转移；错误 MonitorId / 过期 Generation / 非法动作被忽略 ----

    public static void WrongIdentityAndStaleGenerationAreIgnored()
    {
        var state = Ready(MonitorA, "A", 7, Document("A", autoEnabled: false));

        // 目标显示器不符：原样返回（引用相同）。
        Same(state, CurveStateReducer.Reduce(state, new CurveAction.SetAutoEnabled(MonitorB, 7, true)));
        // 版本过期：原样返回。
        Same(state, CurveStateReducer.Reduce(state, new CurveAction.SetAutoEnabled(MonitorA, 6, true)));
        // 未识别的动作（这里用 PageLoading，它只作为 Effect 触发信号）：原样返回。
        Same(state, CurveStateReducer.Reduce(state, new CurveAction.PageLoading(MonitorA, 7)));
        // 保存结果与当前 Revision 不匹配：原样返回。
        Same(state, CurveStateReducer.Reduce(state, new CurveAction.SaveSucceeded(MonitorA, 7, SavedRevision: 99)));
    }

    public static void EveryActionProducesItsTransition()
    {
        var state = Ready(MonitorA, "A", 1, Document("A", autoEnabled: false, autoSelected: true));

        var enabled = CurveStateReducer.Reduce(state, new CurveAction.SetAutoEnabled(MonitorA, 1, true));
        Check(enabled.Settings.AutoEnabled, "SetAutoEnabled 打开来源模式");
        Check(enabled.SaveStatus == CurveSaveStatus.Dirty, "SetAutoEnabled 标记为待保存");
        Check(enabled.Revision == state.Revision + 1, "SetAutoEnabled 递增 Revision");

        var unchanged = CurveStateReducer.Reduce(enabled, new CurveAction.SetAutoEnabled(MonitorA, enabled.Generation, true));
        Same(enabled, unchanged);

        var recipe = new CurveAutoSettings { Latitude = 12.5, Longitude = 34.5, TimeZoneId = "UTC" };
        var withRecipe = CurveStateReducer.Reduce(enabled, new CurveAction.RecipeChanged(MonitorA, 1, recipe));
        Check(withRecipe.Settings.Auto?.Latitude == 12.5, "RecipeChanged 写入配方");

        var toggled = CurveStateReducer.Reduce(
            withRecipe,
            new CurveAction.ToggleChannel(MonitorA, 1, CurveControlKind.Brightness, false));
        Check(toggled.Settings.AutoSlot(CurveControlKind.Brightness) is { Selected: false }, "ToggleChannel 写入勾选");

        // 没有自动槽的通道没有可写的勾选位：该动作不改变已提交文档。
        var noSlot = Ready(MonitorA, "A", 1, Document("A", autoEnabled: true, autoSelected: null));
        Same(noSlot, CurveStateReducer.Reduce(noSlot, new CurveAction.ToggleChannel(MonitorA, 1, CurveControlKind.Brightness, false)));

        var disabled = CurveStateReducer.Reduce(
            toggled,
            new CurveAction.ChannelEnabledChanged(MonitorA, 1, CurveControlKind.Contrast, false));
        Check(!disabled.Settings.ManualCurve(CurveControlKind.Contrast).IsEnabled, "ChannelEnabledChanged 只写手动槽");

        var saved = CurveStateReducer.Reduce(disabled, new CurveAction.SaveSucceeded(MonitorA, 1, disabled.Revision));
        Check(saved.SaveStatus == CurveSaveStatus.Clean && saved.SaveError is null, "匹配 Revision 的保存成功清除 Dirty");

        var failed = CurveStateReducer.Reduce(saved, new CurveAction.SaveFailed(MonitorA, 1, saved.Revision + 1, "disk-full"));
        Same(saved, failed);

        var pending = CurveStateReducer.Reduce(saved, new CurveAction.CapabilitiesPending(MonitorA, 1));
        Check(pending.Pause == CurveTaskPause.CapabilitiesUnknown, "CapabilitiesPending 暂停为能力未知");
        var resumed = CurveStateReducer.Reduce(pending, new CurveAction.CapabilitiesChanged(MonitorA, 1, Ranges().Values.ToArray()));
        Check(resumed.Pause == CurveTaskPause.None, "CapabilitiesChanged 解除暂停");

        var broken = CurveStateReducer.Reduce(resumed, new CurveAction.PageLoadFailed(MonitorA, 1, "damaged"));
        Check(broken.LoadStatus == CurvePageStatus.Unusable, "PageLoadFailed 使文档不可用");
        Check(broken.Pause == CurveTaskPause.DocumentUnusable, "PageLoadFailed 暂停该显示器的写入");
        Check(!broken.CanToggleAuto, "不可用文档不允许切换来源模式");
    }

    // ---- 2. 切换隔离 ----

    public static void SwitchingMonitorsDoesNotLeakState()
    {
        var a = Ready(MonitorA, "A", 1, Document("A", autoEnabled: true));
        var b = Ready(MonitorB, "B", 2, Document("B", autoEnabled: false));

        // A 上的一次编辑（含"草稿已提交"的整体文档替换）。
        var editedA = CurveStateReducer.Reduce(
            a,
            new CurveAction.DocumentEdited(MonitorA, 1, Document("A", autoEnabled: true, manualEnabled: false)));
        Check(editedA.Revision == a.Revision + 1, "A 的编辑只推进 A 的 Revision");

        // B 完全不受影响（同一引用）。
        var editedB = CurveStateReducer.Reduce(b, new CurveAction.SetAutoEnabled(MonitorB, 2, true));
        Same(b, CurveStateReducer.Reduce(b, new CurveAction.SetAutoEnabled(MonitorA, 2, false)));
        Check(editedB.Settings.AutoEnabled, "B 的开关与 A 无关");

        // 回到 A：编辑仍在，B 的开关没有被 A 带走。
        var backToA = CurveStateReducer.Reduce(editedA, new CurveAction.SetAutoEnabled(MonitorA, 1, false));
        Check(!backToA.Settings.AutoEnabled, "切回 A 后 A 自己的模式被修改");
        Check(editedB.Settings.AutoEnabled && !editedB.Settings.ManualCurve(CurveControlKind.Brightness).IsEnabled == false,
            "B 的文档没有被 A 的编辑改写");
    }

    // ---- 3. 持久化等价（黄金文件） ----

    public static void ReducerOutputMatchesThePersistedDocument()
    {
        var state = Ready(MonitorA, "A", 1, Document("A", autoEnabled: false, autoSelected: true));
        state = CurveStateReducer.Reduce(state, new CurveAction.SetAutoEnabled(MonitorA, 1, true));
        state = CurveStateReducer.Reduce(state, new CurveAction.RecipeChanged(MonitorA, 1, new CurveAutoSettings
        {
            Latitude = 31.2,
            Longitude = 121.5,
            TimeZoneId = "Asia/Shanghai",
            DayBrightnessPercent = 70,
            NightBrightnessPercent = 20
        }));
        state = CurveStateReducer.Reduce(state, new CurveAction.ToggleChannel(MonitorA, 1, CurveControlKind.ColorTemperature, false));

        var settings = state.Settings;
        Check(settings.MonitorIdentity == "A", "身份保持不变");
        Check(settings.AutoEnabled, "来源模式为开启");
        Check(settings.Auto?.Latitude == 31.2 && settings.Auto?.NightBrightnessPercent == 20, "配方逐字段保留");
        Check(settings.AutoSlot(CurveControlKind.ColorTemperature) is { Selected: false }, "色温通道被取消勾选");
        Check(settings.AutoSlot(CurveControlKind.Brightness) is { Selected: true }, "未改动的通道保持勾选");
        Check(settings.ManualCurve(CurveControlKind.Brightness).Source == CurveSource.Manual, "手动曲线来源不变");
        Check(settings.Channels.Count == CurveChannels.All.Count, "槽位数量等于通道表");

        // 与"直接构造同一份文档"逐字段比较：归约结果不能多写或少写任何字段。
        var expected = new MonitorCurveSettings(
            "A",
            CurveChannels.All.Select(definition => new CurveChannelSlot(
                definition.Kind,
                Manual(definition.Kind, true),
                new CurveAutoSlot(definition.Kind != CurveControlKind.ColorTemperature, AutoCurve(definition.Kind, true)))).ToList(),
            new CurveAutoSettings
            {
                Latitude = 31.2,
                Longitude = 121.5,
                TimeZoneId = "Asia/Shanghai",
                DayBrightnessPercent = 70,
                NightBrightnessPercent = 20
            },
            true);

        Check(settings.MonitorIdentity == expected.MonitorIdentity, "黄金文件：身份");
        Check(settings.AutoEnabled == expected.AutoEnabled, "黄金文件：来源模式");
        Check(settings.Auto == expected.Auto, "黄金文件：配方");
        for (var index = 0; index < expected.Channels.Count; index++)
        {
            var actualSlot = settings.Channels[index];
            var expectedSlot = expected.Channels[index];
            Check(actualSlot.Kind == expectedSlot.Kind, $"黄金文件：通道顺序 {index}");
            SameCurve(actualSlot.Manual, expectedSlot.Manual, $"黄金文件：手动曲线 {actualSlot.Kind}");
            SameAutoSlot(actualSlot.Auto, expectedSlot.Auto, $"黄金文件：自动槽 {actualSlot.Kind}");
        }

        // 从未生成过自动曲线的通道在文档里没有勾选位：归约不能凭空造出一个。
        var noSlot = Ready(MonitorA, "A", 1, Document("A", autoEnabled: true, autoSelected: null));
        var noSlotToggled = CurveStateReducer.Reduce(
            noSlot,
            new CurveAction.ToggleChannel(MonitorA, 1, CurveControlKind.ColorTemperature, false));
        Same(noSlot, noSlotToggled);
    }

    // ---- 4. 淘汰与重插 ----

    public static void EvictionAndReinsertAllocateANewGeneration()
    {
        var cache = new CurvePageCache();
        var first = cache.GetOrAddLoading(MonitorA, "A");
        Check(first.Generation > 0, "首次分配正的 Generation");

        var loaded = Ready(MonitorA, "A", first.Generation, Document("A", autoEnabled: true));
        Check(cache.TryUpdate(new CurveAction.PageLoaded(MonitorA, first.Generation, loaded), out _, out _), "载入结果被接受");
        Check(cache.TryGet(MonitorA) is { IsReady: true, Settings.AutoEnabled: true }, "缓存里是已载入状态");

        // 迟到的旧结果（淘汰前发起）不能复活旧页面。
        var stale = new CurveAction.PageLoaded(MonitorA, first.Generation, Ready(MonitorA, "A", first.Generation, Document("A", false)));
        cache.Evict(MonitorA);
        Check(cache.TryGet(MonitorA) is null, "淘汰后缓存无残留");
        cache.TryUpdate(stale, out _, out var afterStale);
        Check(afterStale is null, "迟到的加载结果不会重建被淘汰的页面");

        // 重插：新 Generation，且旧 Generation 的动作被拒绝。
        var second = cache.GetOrAddLoading(MonitorA, "A");
        Check(second.Generation > first.Generation, "重插分配单调递增的新 Generation");
        var lateSave = new CurveAction.SaveSucceeded(MonitorA, first.Generation, 0);
        cache.TryUpdate(lateSave, out _, out var afterLateSave);
        Same(second, afterLateSave);

        // RetainOnly 只保留给定显示器。
        cache.GetOrAddLoading(MonitorB, "B");
        cache.RetainOnly([MonitorA]);
        Check(cache.TryGet(MonitorB) is null && cache.TryGet(MonitorA) is not null, "RetainOnly 只保留给定显示器");
    }

    // ---- 5. CanToggleAuto 派生 ----

    public static void CanToggleAutoFollowsLoadStatus()
    {
        var loading = CurveMonitorState.CreateLoading(MonitorA, "A", 1);
        Check(!loading.CanToggleAuto, "Loading 时不可切换");

        var ready = CurveStateReducer.Reduce(loading, new CurveAction.PageLoaded(MonitorA, 1, Ready(MonitorA, "A", 1, Document("A", true))));
        Check(ready.CanToggleAuto, "Ready 时可切换");

        var broken = CurveStateReducer.Reduce(ready, new CurveAction.PageLoadFailed(MonitorA, 1, "damaged"));
        Check(!broken.CanToggleAuto, "Unusable 时不可切换");

        // 保存失败不改变可用性：内存态与调度快照继续有效。
        var dirty = CurveStateReducer.Reduce(ready, new CurveAction.SetAutoEnabled(MonitorA, 1, false));
        var failed = CurveStateReducer.Reduce(dirty, new CurveAction.SaveFailed(MonitorA, 1, dirty.Revision, "io"));
        Check(failed.IsReady && failed.CanToggleAuto, "保存失败后仍可用");
        Check(failed.SaveStatus == CurveSaveStatus.Failed && failed.SaveError == "io", "保存失败保留错误与 Dirty 语义");
        Check(failed.Pause == CurveTaskPause.None, "保存失败不改变暂停原因");
    }

    public static void PageLoadedPreservesUnusableAndRebuildState()
    {
        var loading = CurveMonitorState.CreateLoading(MonitorA, "A", 3);
        var unusable = loading with
        {
            LoadStatus = CurvePageStatus.Unusable,
            LoadError = "damaged",
            CanRebuild = true,
            Pause = CurveTaskPause.DocumentUnusable
        };

        var accepted = CurveStateReducer.Reduce(
            loading,
            new CurveAction.PageLoaded(MonitorA, 3, unusable));

        Check(accepted.LoadStatus == CurvePageStatus.Unusable, "PageLoaded 保留不可用状态");
        Check(accepted.LoadError == "damaged", "PageLoaded 保留加载错误");
        Check(accepted.CanRebuild, "PageLoaded 保留重建许可");
        Check(accepted.Pause == CurveTaskPause.DocumentUnusable, "PageLoaded 保留文档暂停原因");
    }

    // ---- 6/7/8. Effect：合并加载、串行保存、Flush 与失败恢复 ----

    public static async Task DuplicateLoadRequestsAreCoalesced()
    {
        var cache = new CurvePageCache();
        var loads = 0;
        var gate = new TaskCompletionSource();
        var runner = new CurveEffectRunner(
            cache,
            SaveAlways,
            static (_, _) => { },
            TimeSpan.FromMilliseconds(5));

        Func<long, CancellationToken, Task<CurveMonitorState>> loader = (generation, _) =>
        {
            Interlocked.Increment(ref loads);
            return gate.Task.ContinueWith(_ => Ready(MonitorA, "A", generation, Document("A", true)));
        };

        runner.RequestLoad(MonitorA, "A", loader);
        runner.RequestLoad(MonitorA, "A", loader);
        await Task.Delay(50);
        Check(loads == 1, "同一显示器的并发加载被合并为一次读取");

        gate.SetResult();
        await runner.FlushAsync(MonitorA);
        Check(loads <= 2, "合并后最多补一次读取，不会并发读同一份文件");
        Check(cache.TryGet(MonitorA) is { IsReady: true }, "加载完成后进入缓存");
    }

    public static async Task SaveFailureKeepsPageReadyAndDirtyThenRetryClears()
    {
        var cache = new CurvePageCache();
        var saves = 0;
        var fail = true;
        var changed = new List<CurveMonitorState>();
        var runner = new CurveEffectRunner(
            cache,
            async (settings, _) =>
            {
                Interlocked.Increment(ref saves);
                await Task.Yield();
                return fail
                    ? new CurveSaveResult(CurveSaveOutcome.Failed, "disk-full")
                    : new CurveSaveResult(CurveSaveOutcome.Saved);
            },
            (before, after) => changed.Add(after),
            TimeSpan.FromMilliseconds(5));

        await LoadPageAsync(runner, cache, MonitorA, "A", autoEnabled: true);

        Dispatch(runner, new CurveAction.SetAutoEnabled(MonitorA, Generation(cache, MonitorA), false));
        await runner.FlushAsync(MonitorA);

        var afterFailure = cache.TryGet(MonitorA);
        Check(afterFailure is { IsReady: true }, "保存失败后文档仍然可用");
        Check(afterFailure?.SaveStatus == CurveSaveStatus.Failed, "保存失败后状态为 Failed");
        Check(afterFailure?.Settings.AutoEnabled == false, "保存失败后内存态保留最新文档");
        Check(afterFailure?.Pause == CurveTaskPause.None, "保存失败不暂停该显示器的调度快照");

        // 重试成功：清除 Dirty/Failed。
        fail = false;
        await runner.FlushAsync(MonitorA);
        var afterRetry = cache.TryGet(MonitorA);
        Check(afterRetry?.SaveStatus == CurveSaveStatus.Clean, "重试成功后清除失败状态");
        Check(changed.Count > 0, "状态变化回调被触发");
    }

    public static async Task WritesAreSerializedPerMonitorAndOldWriteCannotOverwriteNewer()
    {
        var cache = new CurvePageCache();
        var order = new List<bool>();
        var firstGate = new TaskCompletionSource();
        var calls = 0;
        var runner = new CurveEffectRunner(
            cache,
            async (settings, _) =>
            {
                var index = Interlocked.Increment(ref calls);
                if (index == 1)
                {
                    await firstGate.Task;
                }

                order.Add(settings.AutoEnabled);
                return new CurveSaveResult(CurveSaveOutcome.Saved);
            },
            static (_, _) => { },
            TimeSpan.FromMilliseconds(5));

        await LoadPageAsync(runner, cache, MonitorA, "A", autoEnabled: true);
        var generation = Generation(cache, MonitorA);

        // 第一次写入（AutoEnabled=true）被闸门挡住。
        Dispatch(runner, new CurveAction.SetAutoEnabled(MonitorA, generation, false));
        var firstFlush = runner.FlushAsync(MonitorA);
        await Task.Delay(50);
        Check(order.Count == 0, "第一次写入尚未完成");

        // 保存期间产生新变更：第二次写入必须排在第一次之后。
        Dispatch(runner, new CurveAction.SetAutoEnabled(MonitorA, generation, true));
        var secondFlush = runner.FlushAsync(MonitorA);

        firstGate.SetResult();
        await firstFlush;
        await secondFlush;

        Check(order.Count == 2, "两次写入都发生");
        Check(order[0] == false && order[1] == true, "写入顺序与排队顺序一致，旧快照先落盘");
        Check(cache.TryGet(MonitorA)?.Settings.AutoEnabled == true, "最终落盘的是最新快照");
        Check(cache.TryGet(MonitorA)?.SaveStatus == CurveSaveStatus.Clean, "最新 Revision 的保存结果清除 Dirty");
    }

    public static async Task FlushFailureKeepsMemoryStateAndALaterRetrySavesTheLatestSnapshot()
    {
        var cache = new CurvePageCache();
        var fail = true;
        var saved = new List<bool>();
        var runner = new CurveEffectRunner(
            cache,
            (settings, _) =>
            {
                if (fail) return Task.FromResult(new CurveSaveResult(CurveSaveOutcome.Failed, "io"));
                saved.Add(settings.AutoEnabled);
                return Task.FromResult(new CurveSaveResult(CurveSaveOutcome.Saved));
            },
            static (_, _) => { },
            TimeSpan.FromMilliseconds(5));

        await LoadPageAsync(runner, cache, MonitorA, "A", autoEnabled: true);
        var generation = Generation(cache, MonitorA);
        Dispatch(runner, new CurveAction.SetAutoEnabled(MonitorA, generation, false));

        // Flush 失败不抛异常，内存态与错误提示保留。
        await runner.FlushAsync(MonitorA);
        var afterFailure = cache.TryGet(MonitorA);
        Check(afterFailure is { IsReady: true, SaveStatus: CurveSaveStatus.Failed }, "Flush 失败后保留内存态与错误");
        Check(afterFailure?.Settings.AutoEnabled == false, "Flush 失败后内存态仍是最新文档");

        // 后续重试保存最新快照。
        fail = false;
        Dispatch(runner, new CurveAction.RecipeChanged(MonitorA, generation, new CurveAutoSettings { Latitude = 5 }));
        await runner.FlushAsync(MonitorA);
        Check(saved.Count == 1 && saved[0] == false, "重试把最新快照写入磁盘");
        Check(cache.TryGet(MonitorA)?.SaveStatus == CurveSaveStatus.Clean, "重试成功后状态为 Clean");
    }

    // ---- 辅助 ----

    private static void Dispatch(CurveEffectRunner runner, CurveAction action) => runner.Dispatch(action);

    private static long Generation(CurvePageCache cache, MonitorId id) => cache.TryGet(id)?.Generation ?? 0;

    private static async Task LoadPageAsync(
        CurveEffectRunner runner,
        CurvePageCache cache,
        MonitorId id,
        string identity,
        bool autoEnabled)
    {
        var generation = cache.GetOrAddLoading(id, identity).Generation;
        runner.RequestLoad(id, identity, (requested, _) =>
            Task.FromResult(Ready(id, identity, requested, Document(identity, autoEnabled))));
        await runner.FlushAsync(id);
        Check(cache.TryGet(id)?.Generation == generation, "加载使用请求时的 Generation");
    }

    private static Task<CurveSaveResult> SaveAlways(MonitorCurveSettings settings, CancellationToken cancellationToken) =>
        Task.FromResult(new CurveSaveResult(CurveSaveOutcome.Saved));

    private static CurveMonitorState Ready(MonitorId id, string identity, long generation, MonitorCurveSettings settings) =>
        new(
            id,
            identity,
            CurvePageStatus.Ready,
            null,
            false,
            CurveSaveStatus.Clean,
            null,
            settings,
            Ranges(),
            new Dictionary<uint, double> { [0x04] = 6500, [0x05] = 5000 },
            CurveTaskPause.None,
            generation,
            0);

    private static IReadOnlyDictionary<CurveControlKind, CurveDeviceRange> Ranges()
    {
        var ranges = new Dictionary<CurveControlKind, CurveDeviceRange>(CurveChannels.All.Count);
        foreach (var definition in CurveChannels.All)
        {
            ranges[definition.Kind] = new CurveDeviceRange(
                definition.Kind,
                IsSupported: true,
                Minimum: 0,
                Maximum: 100,
                CurrentValue: 50,
                DiscreteValues: definition.IsDiscrete ? [0x04, 0x05] : [],
                HasCapabilityData: true);
        }

        return ranges;
    }

    private static MonitorCurveSettings Document(
        string identity,
        bool autoEnabled,
        bool manualEnabled = true,
        bool? autoSelected = null)
    {
        var slots = new List<CurveChannelSlot>(CurveChannels.All.Count);
        foreach (var definition in CurveChannels.All)
        {
            slots.Add(new CurveChannelSlot(
                definition.Kind,
                Manual(definition.Kind, manualEnabled),
                autoSelected is { } selected ? new CurveAutoSlot(selected, AutoCurve(definition.Kind, manualEnabled)) : null));
        }

        return new MonitorCurveSettings(identity, slots, new CurveAutoSettings(), autoEnabled);
    }

    private static CurveSettings Manual(CurveControlKind kind, bool isEnabled) =>
        new(isEnabled, 50, [new CurvePoint(0, 10), new CurvePoint(720, 60), new CurvePoint(1439, 20)], CurveSource.Manual);

    private static CurveSettings AutoCurve(CurveControlKind kind, bool isEnabled) =>
        new(isEnabled, 50, [new CurvePoint(0, 30), new CurvePoint(720, 80)], CurveSource.AutoSolar, "2024-06-01");

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException($"曲线状态检查失败：{description}");
    }

    /// <summary>
    /// <see cref="CurveSettings"/> 的 <see cref="CurveSettings.Points"/> 是只读列表，记录相等按引用比较，
    /// 因此逐字段比较（点列按顺序比较）。
    /// </summary>
    private static void SameCurve(CurveSettings expected, CurveSettings actual, string description)
    {
        Check(actual.IsEnabled == expected.IsEnabled, $"{description}：启用");
        Check(actual.BaseValue.Equals(expected.BaseValue), $"{description}：基准值");
        Check(actual.Source == expected.Source, $"{description}：来源");
        Check(actual.AutoGeneratedDate == expected.AutoGeneratedDate, $"{description}：生成日期");
        Check(actual.Points.Count == expected.Points.Count, $"{description}：点数");
        for (var index = 0; index < expected.Points.Count; index++)
        {
            Check(actual.Points[index].Equals(expected.Points[index]), $"{description}：第 {index} 个点");
        }
    }

    private static void SameAutoSlot(CurveAutoSlot? expected, CurveAutoSlot? actual, string description)
    {
        if (expected is null || actual is null)
        {
            Check(expected is null && actual is null, $"{description}：应当同时为 null");
            return;
        }

        Check(actual.Selected == expected.Selected, $"{description}：勾选");
        SameCurve(actual.Curve, expected.Curve, $"{description}：曲线");
    }

    private static void Same(CurveMonitorState expected, CurveMonitorState? actual)
    {
        if (!ReferenceEquals(expected, actual))
        {
            throw new InvalidOperationException("曲线状态检查失败：应当返回原状态（引用相同）。");
        }
    }
}
