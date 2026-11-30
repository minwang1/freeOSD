# 曲线功能 UDF 改造与按显示器状态保存 —— 改进计划

状态：草案（未实施）
适用范围：`src/MonitorControl.App/ViewModels/ControlViewModel.Curve*.cs`、`CurveAutoViewModel.cs`、
`CurveChannelViewModel.cs`、`Services/CurveScheduler.cs`、`MainWindow.axaml` 曲线页
不影响：`CurveSettingsStore` 的磁盘格式（schema 6 保持不变）

---

## 1. 问题陈述

当前曲线页是「一份可变 VM + 切换时重载」：

- 状态字段只有一份：`_curveChannels`、`CurveAuto`、`_curveMonitorIdValue`、`_autoRecipe`、
  `_curveDraftHintShown`、`_curvePageStatus`、`_lastCurveFlush`
  （`ControlViewModel.Curves.cs`）。
- 切换显示器时执行 `flush → ClearCurves → InitializeCurvesAsync → SetCurveAutoEnabled`，
  必然经过 `IsEnabled=False` 的中间态。
- 程序化回写依赖 `arc:Switch.IsChecked` 的 TwoWay 绑定，目标更新会被 Dispatcher 排队，
  在控件 `IsEnabled=False` 期间可能被吞掉，导致「切到 DISPLAY2 后开关显示关闭、VM 却是 True」
  （日志 21:51:13.526 `monitor-load newEnabled=True` 之后没有 `ischecked` 事件）。

同时已经存在按显示器的**后台运行时**：`CurveMonitorRuntime` + `_curveRuntimes`
（`ControlViewModel.CurveTasks.cs:39-63`），字段含 `Settings/Ranges/Pause/Generation/IsDocumentLoaded`。
缺的不是「按显示器存」，而是**内存态没有按显示器分区**，UI 与后台各持一套。

UDF 改造的本质：把「UI 可变状态」和「后台运行时」合并成一棵按 `MonitorId` 分区的不可变状态树，
所有变更走 `Action → Reduce → 新 State`，副作用走 Effect。

---

## 2. 目标

1. 切换显示器不再有中间态：当前页是缓存命中，直接换 `CurrentPage`。
2. 单一事实来源：每台显示器的 `CurveMonitorState` 同时供 UI 渲染、调度器发布、持久化写入。
3. 变更可判定：任何写入都能追溯到一条 `CurveAction`，非法变更在 `Reduce` 里被忽略。
4. 磁盘格式不变：仍写 `CurveSettingsStore`（schema 6），零迁移。
5. 可测：`Reduce` 是纯函数，Core 测试无需硬件。

非目标：不改 VCP 通道页、配置文件页、显示模式页；不改调度器的 VCP 写入与重试策略。

---

## 3. 状态模型

```csharp
/// 一台显示器的曲线文档与后台任务的完整 Core 状态。任何变更都产生新实例。
sealed record CurveMonitorState(
    MonitorId MonitorId,
    string MonitorIdentity,
    CurvePageStatus LoadStatus,               // Loading / Ready / Unusable
    string? LoadError,
    CurveSaveStatus SaveStatus,               // Clean / Dirty / Failed
    string? SaveError,
    MonitorCurveSettings Settings,             // Manual / Auto / AutoEnabled / recipe
    IReadOnlyDictionary<CurveControlKind, CurveDeviceRange> Ranges,
    IReadOnlyDictionary<uint, double> KelvinCodes,
    CurveTaskPause Pause,
    long Generation,
    long Revision);                         // 已提交文档每次变化递增；保存结果必须匹配

```

派生属性不入库，由 `Reduce` 计算：

- `CanToggleAuto => LoadStatus == Ready && !HasDraft`
- `Source(kind) => Settings.IsAutoSelected(kind) ? AutoSlot(kind)?.Curve ?? ManualCurve(kind) : ManualCurve(kind)`
- `IsChannelEnabled(kind) => Manual.IsEnabled`（保持现有语义：自动模式不反选通道）

`CurveMonitorRuntime` 删除，`Settings`、`Ranges`、`KelvinCodes`、文档加载状态、暂停原因及 `Generation`
统一归入 `CurveMonitorState`。`CurveTaskPause` 保持运行时语义并下沉 Core。UI 图表拖拽状态、配方编辑文本、选择/焦点等纯交互态留在 App，不作为第二份已提交文档状态。
所有传入状态树的集合都必须复制到不可变集合（或私有防御性副本）；仅声明为 `IReadOnly*` 不视为不可变。

---

## 4. 动作与归约

```csharp
abstract record CurveAction
{
    public required MonitorId MonitorId { get; init; }
    public required long Generation { get; init; }        // 异步结果和用户动作均绑定状态版本
}

sealed record PageLoading : CurveAction;
sealed record PageLoaded(CurveMonitorState State) : CurveAction;
sealed record PageLoadFailed(string Reason) : CurveAction;
sealed record SetAutoEnabled(bool Value) : CurveAction;
sealed record ToggleChannel(CurveControlKind Kind, bool Value) : CurveAction;
sealed record RecipeChanged(CurveAutoSettings Recipe) : CurveAction;
sealed record PointAdded(CurveControlKind Kind, double Time, double Value) : CurveAction;
sealed record PointMoved(CurveControlKind Kind, int Index, double Time, double Value) : CurveAction;
sealed record PointRemoved(CurveControlKind Kind, int Index) : CurveAction;
sealed record DraftCommitted(CurveControlKind Kind) : CurveAction;
sealed record DraftCancelled(CurveControlKind Kind) : CurveAction;
sealed record CapabilitiesChanged(CurveDeviceRange[] Ranges) : CurveAction;
sealed record SaveFailed(long SavedRevision, string Reason) : CurveAction;
sealed record SaveSucceeded(long SavedRevision) : CurveAction;
```

```csharp
static CurveMonitorState Reduce(CurveMonitorState state, CurveAction action)
{
    if (action.MonitorId != state.MonitorId || action.Generation != state.Generation)
        return state;

    return action switch
    {
        PageLoaded x          => AcceptLoadedState(state, x.State),
        PageLoadFailed x      => state with { LoadStatus = CurvePageStatus.Unusable, LoadError = x.Reason },
        SetAutoEnabled x      => MarkDirty(UpdateAutoEnabled(state, x.Value)),
        ToggleChannel x       => MarkDirty(UpdateChannelSelection(state, x)),
        RecipeChanged x       => MarkDirty(UpdateRecipe(state, x.Recipe)),
        PointAdded x          => MarkDirty(AppendPoint(state, x)),
        DraftCommitted x      => MarkDirty(CommitDraft(state, x.Kind)),
        CapabilitiesChanged x => UpdateCapabilities(state, x.Ranges),
        SaveFailed x when x.SavedRevision == state.Revision => state with { SaveStatus = CurveSaveStatus.Failed, SaveError = x.Reason },
        SaveSucceeded x when x.SavedRevision == state.Revision => state with { SaveStatus = CurveSaveStatus.Clean, SaveError = null },
        _                     => state
    };
}
```

约束：

- `Reduce` 不做 I/O、不碰 Dispatcher、不写日志（日志在 Effect 层）。
- 所有动作，包括加载/保存完成结果，都带目标 `MonitorId` 和创建时观察到的 `Generation`；归约前统一校验，拒绝错误身份或过期版本。
- 页面切换不增加 Generation；显示器移除或身份更换时由缓存分配新的单调递增 Generation，重插不能复用已淘汰版本。
- `SaveFailed` 仅更新保存状态与错误信息，不改变 `LoadStatus` 或暂停调度；加载失败才使文档不可用。
- 每次已提交文档变更递增 `Revision`；保存 Effect 捕获该版本，只有匹配当前 `Revision` 的成功/失败结果才可更新保存状态，旧结果直接忽略。
- `HasDraft` 是 App 编辑态的派生/临时状态，不混入持久化文档状态；Reducer 只提交已确认的编辑结果。曲线点本身只存于 `MonitorCurveSettings`，图表从有效曲线投影，不复制一份 `Chart.Points`。

---

## 5. 副作用（Effect）

```csharp
sealed class CurveEffectRunner
{
    // 由 Reduce 后的状态差异触发，不由调用方直接调用
    void OnStateChanged(MonitorId id, CurveMonitorState before, CurveMonitorState after);
}
```

| Effect | 触发 | 行为 | 完成动作 |
|---|---|---|---|
| `LoadEffect` | `PageLoading` 且缓存未命中 | 读 `CurveSettingsStore` + 能力范围（锁外 I/O）；同一显示器重复请求合并 | `PageLoaded` / `PageLoadFailed` |
| `PersistEffect` | 已提交文档变化且 `LoadStatus==Ready` | 每显示器单队列，400 ms 防抖 → 保存带 `Revision` 的快照；写入前校验身份和 Generation | 带已保存 Revision 的 `SaveSucceeded` / `SaveFailed` |
| `PublishEffect` | 状态变化 | 由全部缓存构建 `CurveScheduleSet` → `PublishCurveSet` | 无（幂等） |
| `EvictEffect` | 重扫发现显示器消失或身份变化 | 使旧 Generation 失效、从缓存移除并从调度集合发布中移除 | 旧异步结果被拒绝 |

要点：

- 触发源只有「状态差异」，调用方不再出现 `SetCurveAutoEnabled("monitor-load", …)` 这类带来源字符串的调用。
- `PersistEffect` 是唯一写盘入口；防抖保存和切换/退出时的 Flush 共用每显示器串行队列。页面切换先等待当前页 Flush，失败时保留未保存状态和错误提示，但允许切换；下次变更或显式重试再次排队。
- 单纯在写入前检查 Generation 不足以阻止已开始的旧写入。队列必须保证同一显示器写入串行；淘汰使旧版本失效，重插后的新版本保存排在旧写操作完成后，确保旧快照不能最后覆盖新快照。
- 保存失败不暂停已有有效调度快照；只有与当前 `Revision` 匹配的保存结果能更改 Dirty/Failed 状态，旧成功或失败结果不影响更新后的文档，并继续排队保存最新快照。
- `PublishEffect` 读全部缓存（不只当前页），与现有 `RebuildAndPublishCurveSet` 行为一致。

---

## 6. 按显示器保存

### 6.1 磁盘（不变）

`CurveSettingsStore`（`CurrentSchemaVersion = 6`）继续按 `MonitorId` 存
`MonitorCurveSettings`（`Channels` + `Auto` + `AutoEnabled`）。
**本计划不新增字段、不改 schema**，因此无迁移、无旧数据风险。

### 6.2 内存（新增）

```csharp
sealed class CurvePageCache
{
    private readonly object _gate = new();
    private readonly Dictionary<MonitorId, CurveMonitorState> _pages = new();

    CurveMonitorState? TryGet(MonitorId id);
    bool TryUpdate(CurveAction action);      // 校验 MonitorId + Generation 后原子归约/替换
    long Evict(MonitorId id);                // 返回新的单调递增 Generation
    void RetainOnly(IEnumerable<MonitorId> ids);
    IReadOnlyList<CurveMonitorState> All();  // 返回不可变快照
}
```

- 命中：切换显示器在 UI 线程只做 `CurrentPage = cache[id]`，不读盘、不清空；其余显示器的调度任务继续运行。
- 未命中：在 UI 线程创建 `Loading` 状态并派发 `PageLoading` → `LoadEffect` → `PageLoaded` 入缓存；同一显示器的重复请求合并为一个加载。
- 淘汰：显示器从枚举结果消失（`SyncCurveRuntimesAsync` 的 `removed` 分支）、
  或同一 `MonitorId` 对应的 `MonitorIdentity` 变化时使旧 Generation 失效并淘汰旧文档缓存。重插/重新创建状态分配新的单调递增 Generation，不能从默认值重新开始。
- 容量：物理显示器数量级（2–4），无需 LRU。

### 6.3 与调度器的关系

`CurveScheduleSet` 由 `PublishEffect` 从 `cache.All()` 构建，取代 `RebuildAndPublishCurveSet`
直接读 `_curveRuntimes`。调度器接口（`GetCurveScheduleSet` / `NotifyExternalVcpWrite`）不变。

---

## 7. 分阶段实施

### Phase 0 —— 基线诊断（0.5 天，不改行为）

- Reduce 尚未引入前，先加 `curve.page.state`（每次状态变化输出
  `monitor; status; auto; canToggle; hasDraft; channels`）与 `curve.page.swap`。
- 目的：重构前后可用同一组日志对比。

### Phase 1 —— 止血（0.5 天，独立可回滚）

- 开关程序化回写不再依赖 TwoWay：VM 暴露 `event Action? CurveAutoSwitchRefreshRequested`，
  View 订阅后 `CurveAutoSwitch.IsChecked = value`（带 `_suppressCurveAutoSideEffect` 重入保护）。
- `CanToggleCurveAuto` 的恢复提前到 `SetCurveAutoEnabled` 之前。
- 验收：切到 DISPLAY2 后 `ischecked` 必须出现 `False→True`，且开关显示与 VM 一致。

### Phase 2 —— 状态树与缓存（2–3 天）

- 在 `src/MonitorControl.Core/Models/CurveMonitorState.cs` 新增 `CurveMonitorState`、状态枚举、Action 和纯 `Reduce`；
  用 Core.Tests 覆盖 Reducer，状态集合采用不可变集合或防御性复制。
- 新增 `CurvePageCache`，`ControlViewModel` 持有；`CurrentPage` 属性变化时
  在 UI 线程更新，并 `RaisePropertyChanged(nameof(CurveAuto))` / `nameof(Curves)`。
- **XAML 零改动**：保留转发属性
  `public CurveAutoViewModel CurveAuto => CurrentPage.Auto;`、
  `public IReadOnlyList<CurveChannelViewModel> Curves => CurrentPage.Channels;`。
- 每个页面状态和异步结果都带 `MonitorId` / `Generation`；同一显示器重复加载合并。
- 删除 `CurveMonitorRuntime`、`_curveRuntimes`、`ClearCurves`、`_lastCurveFlush`。

### Phase 3 —— Effect 与持久化（2 天）

- 实现 `CurveEffectRunner` 的四个 Effect；每显示器保存串行化，防抖和 Flush 共享队列，保存成功仅清除已保存版本的 Dirty。
- 删除 `SetCurveAutoEnabled(source, …)` 的全部调用点（约 8 处），改为 `Dispatch`。
- `curve.settings.flush/saved` 日志改由 `PersistEffect` 发出，字段保持不变。
- 保存错误呈现为未保存提示并保留 Ready 状态和内存数据；加载错误仍暂停该显示器的曲线写入。

### Phase 4 —— 图表与草稿（1–2 天）

- `CurveChartViewModel` 改为纯渲染器：`CurvePoints` 从 `CurveMonitorState.Settings` 的有效曲线投影，
  `AddPoint/MovePoint/RemovePoint` 在用户提交时返回 `CurveAction`。
- 图表拖动中的临时点、`IsDragging` 和配方文本输入留在 App；只有用户提交的点/配方变成 `CurveAction` 并进入 Core 状态。
- `CanToggleAuto` 由已提交状态和 App 草稿状态共同派生；取消编辑恢复对应已提交曲线，不留下独立的 `draft-revert` 文档分支。

### Phase 5 —— 清理与文档（0.5 天）

- 移除曲线相关的 `_loadVersion` 分支与 `curve.state.cleared`。
- 更新 `docs/core-contracts.md`、`UI-DESIGN.md`、`plan.md`。

合计约 7–9 人日。

---

## 8. 验收与测试（无硬件）

Core 测试项目新增 `CurvePageReduceTests`：

1. 每个 action 的状态转移；错误 MonitorId、过期 Generation 和非法动作均被忽略。
2. 切换隔离：A 有草稿 → 切 B → B 不受影响；切回 A 草稿仍在。
3. 持久化等价：同一 action 序列产出的 `MonitorCurveSettings` 与旧实现逐字段相等（黄金文件）。
4. 淘汰和重插：移除后缓存无残留，重插分配新 Generation；加载/保存的迟到结果不能复活旧状态。
5. `CanToggleAuto` 派生：`HasDraft=true` 时为 false，`DraftCommitted` 后恢复。
6. Effect 测试：同一显示器重复加载合并；保存失败后状态仍 Ready、保留 Dirty 和调度快照；重试成功后清 Dirty。
7. 保存顺序：防抖与 Flush 共用串行队列；旧写入不能在新版本写入之后覆盖文件；旧 Revision 的成功/失败回调不能覆盖新状态；保存期间产生的新变更最终落盘。
8. Flush 失败后仍可切换页面，内存态与错误提示保留，后续重试能够保存最新快照。

日志验收（真机）：

- 切换显示器时不再出现 `no-monitor-clear` 的 `newEnabled=False` 中间态。
- 每次 `monitor-load` 后 100 ms 内出现 `curve.auto.switch.ischecked ... new=True`。
- `curve.set.published` 的 `snapshots` 数量等于已发现显示器数。

---

## 9. 风险与回滚

| 风险 | 影响 | 缓解 |
|---|---|---|
| XAML 绑定路径改动面大 | 曲线页回归 | 用转发属性保持 `CurveAuto.*` / `Curves` 路径不变，Phase 2 不动 XAML |
| 状态树与后台运行时双写 | 状态不一致 | 删除 `CurveMonitorRuntime`，文档、Ranges、KelvinCodes、加载/暂停状态和 Generation 归入同一状态树 |
| 防抖或旧异步写入覆盖新数据 | 数据丢失 | 每显示器串行保存；写入前校验 Generation；切换前 Flush；失败保留 Dirty 和内存态 |
| 保存失败误停调度或无法恢复 | 曲线任务停止或无法重试 | 保存状态与加载状态分离；保存失败不改变 Ready / Pause，重试和下次变更可继续保存 |
| 迟到的加载/保存结果污染重插后的显示器 | 错误页面或旧数据复活 | 每个 Action/Effect 结果校验 MonitorId 与单调 Generation；重插不复用旧版本 |
| 图表变纯渲染后性能 | 拖动卡顿 | 拖动期间只更新 `IsDragging` 与临时点，`PointerReleased` 才 `PointMoved` |
| 一次性改完难回滚 | 交付风险 | Phase 1 独立；双跑期间新路径只读比较，旧路径独占写盘和发布；明确切换点后才移除旧路径 |

回滚路径：在新路径取得副作用所有权前，可关闭 `UseCurveStateTree` 回到旧路径；切换后若回滚，先停止新 Effect 并 Flush 最新状态，再恢复旧路径，避免双写。Phase 1 可单独保留。

---

## 10. 已确定的设计选择

1. 曲线文档状态和纯归约器放 Core；可观察包装、图表拖动及配方文本编辑态留 App，见附录 A。
2. Phase 2/3 双跑只进行只读比较；旧路径在明确切换点之前是唯一写盘和发布者，切换后新路径成为唯一副作用入口。
3. 本次只覆盖曲线状态；输入源、分辨率、刷新率、HDR、ICC 不纳入该缓存。

---

## 附录 A：类型归属（已定）

原则：**数据契约与纯函数进 Core，可观察包装与交互态留 App。**

### 放 Core（`MonitorControl.Core/Models/CurveMonitorState.cs`）

| 类型 | 说明 |
|---|---|
| `CurveMonitorState` | 按 `MonitorId` 分区的文档、能力和后台任务快照，包括身份、加载/保存状态、Generation、Ranges、Kelvin 映射与暂停原因 |
| `CurveAction` 及派生 | 全部状态变更和异步结果，每条都带 `MonitorId` 与 `Generation` |
| `CurvePageStatus` / `CurveSaveStatus` | 分开表示加载可用性与保存干净/脏/失败 |
| `CurveTaskPause` | 从 `ControlViewModel.CurveTasks.cs` 下沉，供平台无关状态和 reducer 使用 |
| `Reduce` | 校验身份/版本并产生新状态的纯函数 |

理由：

1. Core 已拥有曲线全部数据契约（`MonitorCurveSettings`/`CurveChannelSlot`/`CurveAutoSlot`/
   `CurveDeviceRange`/`CurveLoadResult`/`CurveSaveResult`/`CurveScheduleSet`），状态树只是这些契约的
   聚合与迁移，放 Core 才闭环。
2. `Reduce` 是纯函数，只有放 Core 才能被 `MonitorControl.Core.Tests` 覆盖（App 侧没有测试项目）。
3. `CurveChannels.All`（`Core/Services/CurveChannels.cs`）已是通道定义源，Core 内聚不会反向依赖 App。
4. 依赖方向 `App -> Core` 本就允许。

### 留 App

| 类型 | 位置 | 原因 |
|---|---|---|
| `CurvePageCache` | `ViewModels/Curve/` | UI 生命周期、Generation 分配、淘汰和缓存同步 |
| `CurveEffectRunner` | `ViewModels/Curve/` | 读盘/写盘/发布、每显示器异步串行队列和 Dispatcher 协调 |
| `CurvePageViewModel` | `ViewModels/Curve/` | `ObservableObject` 包装 + `CurveAuto`/`Curves` 转发 |
| `CurveChartViewModel` / 配方编辑态 | 现有文件 | 拖动临时点、`IsDragging`、文本校验与焦点等纯 UI 交互态 |
| `CurveDisplayLabels` | `Services/` | 本地化，Core 不得引用 |

### 不需要新建的类型（修正计划初稿）

- `CurveRecipe` 不新建：Core 已有 `CurveAutoSettings`（配方参数）+ `CurveAutoSlot.Selected`（通道选择），白天/夜间由 `CurveClock` 推导。
- `AutoEnabled` 只保存在 `MonitorCurveSettings`；通道选择只保存在 `CurveAutoSlot.Selected`，不得在状态树另设重复布尔来源。
- 图表从 `MonitorCurveSettings` 派生，不在 Core 状态中复制曲线点；`IsDragging` 和临时点留 App。
- `CurveTaskPause` 属于 Core 状态契约，因此移除当前 App 私有嵌套定义；平台 I/O 仍由 App Effect 执行。

### 迁移代价

状态迁移会触及现有 ViewModel、任务协调器、存储映射和调度快照构建。保持 schema 6 的 `MonitorCurveSettings`
序列化字段不变；新增的加载/保存状态、能力缓存和 Generation 仅属于进程内运行时状态，不写入 JSON。

---

## 附录 B：实施状态（本次落地）

已落地（有代码与 Core 契约检查）：

- Phase 1 止血保留并吸收：`CurveAutoSwitchRefreshRequested` 事件 + `SetCurveAutoEnabled` 通知 + `MainWindow` 侧
  `Dispatcher` 一次性同步，是唯一的开关刷新入口，未重复添加第二套。
- Phase 2：`MonitorControl.Core/Models/CurveMonitorState.cs`（状态、动作、纯归约）；App 侧
  `CurvePageCache`（按 `MonitorId` + 单调 `Generation`）取代 `CurveMonitorRuntime` 双写。
- Phase 3：`CurveEffectRunner`（每显示器串行保存、防抖与 Flush 共用队列、`ConfigureAwait(false)`、
  结构化日志）；保存失败保留 Ready/`Dirty`/调度快照；`Revision` 不匹配的回调丢弃。
- Phase 4：图表草稿按显示器暂存/恢复（`CurveDraftSnapshot`），`CanToggleCurveAuto` 由状态派生；
  切换显示器时先落盘当前台再载入下一台，开关/勾选/图表/浮层都从该台状态恢复。
- Phase 5：移除曲线相关的 `curve.state.cleared` 与旧 `_loadVersion` 分支；更新
  `docs/core-contracts.md`（新增“曲线页面状态树（UDF）”）、`UI-DESIGN.md`、`plan.md`。
- 测试：新增 `tests/MonitorControl.Core.Tests/CurvePageReduceTests.cs`（10 项，覆盖计划第 8 节的 1–8）。

与计划的差异（有意为之）：

1. 未引入 `UseCurveStateTree` 双跑开关：新路径直接成为唯一写盘/发布者，旧 `CurveMonitorRuntime` 已删除，
   避免双写期两份状态不一致；回滚按文件级回退，而不是运行时开关。
2. 未把 `CurveTaskPause` 从 App 移入 Core 的旧嵌套定义“迁移”，而是直接在 Core 定义并在 App 引用（计划附录 A 的最终结论）。
3. 日志验收项（`no-monitor-clear`、`curve.auto.switch.ischecked`、`curve.set.published`）需要真机；
   本次只运行了构建与 Core 契约检查，未做真机或 Linux 验证。
