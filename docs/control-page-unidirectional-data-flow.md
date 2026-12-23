# 控制页单向数据流改造经验

适用范围：`src/MonitorControl.App/ViewModels/ControlViewModel.ControlPage.cs`、`VcpControlViewModel.cs`、`ControlViewModel.DisplayModes.cs`、`ControlViewModel.VcpOperations.cs`、`MainWindow.axaml` 控制页（画面与色彩卡片、HDR 卡片、分辨率·刷新率卡片）。本文记录该页从「控件集合直改 + setter 副作用 + 六处派生通知」改为单向数据流的实际教训，供后续页面改造参照。模式与预设页/设置页一致（轻量单向流，非 Elm Reducer）：真存储与派生严格分开、单一重建入口、公开 setter 只表达意图、内部走核心 setter、写回抑制 + 刷新串行化。

## 改造前的问题形态

- 派生通知散落六处：`Has*`、`ControlPanelContinuousControls` 投影、命令状态在 `NotifyControlSummaryChanged`、`RaiseSelectionProperties`、`IsLoadingRefreshRates`/`CanSet*` setter、`PopulateRefreshRatesForResolution`、`ClearRefreshRateModes`、加载路径各自手写补发，漏一处即过期。
- 公开 setter 带副作用：滑块 `Value` setter 直接启动防抖硬件写入；`SelectedResolutionMode` setter 级联重建刷新率列表；`IsHdrEnabled` setter 在 true 时触发 RGB 预览恢复。程序化赋值与用户意图无法区分，只能靠绕背衬字段（`SetReadValue`/`RestoreConfirmedValue`）和 `_updatingModeSelection` 标志硬扛，且该标志在 `ClearRefreshRateModes` 路径上未设防（清选中时 resolution=null 会再次进入填充）。
- 多写入源：`IsHdrEnabled`、显示模式状态/错误文本、选中模式分别有加载、切换、试用回调、清除、色彩读取、预设应用 4–5 个写入方；曲线与预设应用的外部 VCP 写入直接 `SetReadValue` 覆写，无统一落点。
- code-behind 干扰：窗口在语言切换时把 InputSourcePicker 的 `SelectedItem` 置空再回填，经 TwoWay 把 `SelectedOption=null` 写回 VM，可能冲掉用户正在编辑的离散草稿。
- 无专属控制页测试，行为只靠 Core 层写入器/试用协调器测试间接覆盖。

## 采用的模型

- **真存储与派生严格分开**（文件头注释写明分类）：真存储只有 `_availableDisplayModes`（+monitor id）、各控件的已确认值、已采用 HDR 值与支持标志、`CanSet*`、试用 id、状态/错误字段；投影、全部 `Has*`、模式列表内容与命令状态都是派生。
- **单一重建入口** `RefreshControlPageState`：刷新门 + 写回抑制 + epoch 戳（设置页同款）；模式列表按「modes 引用 + 已建分辨率 id」戳记增量重建，无关刷新（VCP 写入、HDR 切换）跳过列表重建避免 picker 抖动；统一发全部派生通知与每控件重读。所有流程（加载、意图、试用收尾、清除、采用点）只调它。
- **公开 setter 只表达意图**：`SelectedResolutionMode` 只记草稿并写状态文本、由重建填充刷新率列表（删 `_updatingModeSelection`）；滑块 `Value` 只记草稿并安排既有 350ms 防抖；离散 `SelectedOption` 只记草稿，硬件写入仍只在 ApplyCommand。**三个意图 setter 都忽略 null**——null 只能来自 picker 清空回推，清除只走核心 setter。
- **采用点具名且自带漏斗**：`VcpControlViewModel.SetReadValue`/`RestoreConfirmedValue`/`MarkValueUnknown` 写核心字段后自动调 `RefreshControlPageState`，曲线/预设等外部写入无需再找页面状态入口；HDR 采用收敛为 `AdoptHdrEnabled`（含原 setter 的 RGB 预览副作用：开启时取消预览并恢复，实际变化才算采用）。
- **草稿例外**：滑块拖动值与离散草稿选中在重建时只重读、不覆写（判据 `HasUnconfirmedDraft`：与确认值不等）。采用点同样守草稿（review 后补）：`SetReadValue` 发现脏草稿时只推进确认值、不镜像草稿面（离散控件的隐藏镜像值 `_value` 仍同步推进，否则取消恢复会按陈旧镜像找回旧值；恢复本身按确认值查找）——后台曲线/预设写入不再静默吞掉正在拖的滑块，草稿随后经自己防抖写入（离散经 Apply）解决（手动路径由 `IsVcpCompletionCurrent` 先行守卫，不受影响）；失败回滚仍在 `ApplyVcpResult` 经 `RestoreConfirmedValue` 显式镜像到最新确认值。重建从不写状态文本字段，流程写字段后调重建；试用协调器回调先 marshal 到 UI 线程写字段再走同一入口。
- **code-behind 保留但去害**：窗口语言切换时的 picker 循环保留（其作用是让 ComboBox 按新语言标签重绘选中文本，无头环境无法验证替代重绘），但 null 回推已被意图 setter 忽略、草稿不再被冲；语言扇出同时新增控制页重建，选中文本的 VM 侧重读与循环互为兜底。
- **不变的边界**：逐显示器串行门、快照缓存（5 秒 TTL 与作废）、15 秒试用协调器及其「不占 DDC 门」双锁域、350ms 防抖、输入源二次确认全部原样；本页不落盘（硬件真值），预设持久化仍读确认值。

## 改造成本与风险点

- 模式列表戳记必须同时含 modes 引用与分辨率 id：只看其一都会漏重建（切分辨率不换 modes 引用）或每刷新都清列表（picker 抖动 + 选中回推风暴）。选中保留按 `ModeId`，不要用记录相等（`PlatformData` 字典使记录相等不稳定）。
- 采用方法的自动重建在 setter 回调栈里执行：入口内部异常隔离 + 记日志，任何派生通知抛错不得阻断写入结果处理。
- `SetField` 在非 setter 调用点必须显式传 `nameof(...)`（采用点、核心 setter 均已如此）。
- 滑块草稿判据用「四舍五入到设备刻度后与确认值不等」，与既有 `IsSelectionCurrent` 同口径；键盘微调跨刻度时与防抖写入的币值守卫一致。
- `CanSet*`/`IsLoadingRefreshRates` 的私有 setter 改走重建后，加载早期（modes 尚未赋值）会多一次空列表重建，无害但需知晓；`CanAutomateSelectedProfileDisplayMode` 仍由这两个 setter 直接通知（预设页派生，不归控制页入口）。

## 改造顺序（本次实际采用）

1. 先写零行为变化的特征测试把当前行为钉住（能力→控件与投影、滑块防抖采用/失败回滚、离散草稿取消/应用、分辨率→刷新率填充、HDR 读回不符不采用、取消选中清空）；
2. 再做控件核心/意图分流与采用漏斗、引入重建入口替换六处通知、显示模式/HDR 各写入点改「写字段 → 重建」；
3. 新增回归测试锁死本次事故形态（重建不丢草稿与状态文本、抑制下意图忽略、null 回推忽略、epoch 幻影吞噬而真意图仍过、外部采用不吞脏草稿）。

测试基建要点（供后续页面复用）：VM 需假 `IMonitorBackend`（可控读写失败与读回值）+ 假 `IPlatformDisplaySettingsBackend`（可控 HDR 读回一致性、固定模式表）；滑块断言用「写记录出现 + 确认值更新」轮询，防抖 350ms 在等待窗内；epoch 测试照设置页：反射取门对象在测试线程持有、另一线程发意图、主线程推 epoch 后释放。
