# 色彩管理页单向数据流改造经验

适用范围：`src/MonitorControl.App/ViewModels/ControlViewModel.ColorManagementPage.cs`（页面状态）、`ControlViewModel.ColorProfiles.cs`（流程）、`MainWindow.axaml` 色彩管理页（`:419-484`）。本文记录该页从「散装字段 + TwoWay setter 副作用」改为单向数据流的实际教训，供后续页面改造参照。模式选择依据同设置页文档（`docs/settings-page-unidirectional-data-flow.md`）：完整不可变状态树（Curves 的 Core 记录 + 纯 Reduce + 按显示器缓存）只在状态按显示器分区、调度器遍历全部显示器时才有正当理由；本页只展示**选中**显示器、每次从设备重派生、RGB 草稿不持久化，故采用设置/预设页的轻量模式（单一重建入口 + 意图 setter + 核心 setter），不引入 reducer。Core 契约、`WindowsDisplayColorProfileService`、`SettingWriters.cs` 与 `IccProfileInspector` 本次未动。

## 改造前的问题形态

- **TwoWay 绑定即副作用**：RGB 滑杆 setter 对任何写入（用户拖动、加载采纳、预设应用、检查采纳）都一视同仁地调 `OnRgbGainChanged` → 调度预览，程序写入与用户输入不可区分。
- **选择即副作用**：`SelectedDisplayColorProfile` setter fire-and-forget 启动检查；检查发现默认配置含 `mcRG` 增益时经公开 setter 覆盖草稿并连带调度预览（用户从未碰滑杆也会临时改画面）；`Load` 的 `Clear()`+重赋值无抑制，选中互相触发（预设页记录过的选择丢失形态）。
- **无单快照、无代次守卫**：草稿/已应用镜像/能力布尔/4 个状态串从约 6 个文件各自写；`LoadDisplayColorProfilesAsync` 每个 `await` 后不复查（预览流程是全页唯一守卫完整的）→ A→B→A 快速切显示器时两份加载可交错、过期结果覆盖新状态；切显示器不重置色彩状态，陈旧草稿/能力/状态残留到新显示器名下。
- **VM 层零测试**：只有写入器原子性一例；预览防抖/恢复、切换竞态、HDR/能力门控均无覆盖。

## 采用的模型

- **真存储与派生严格分开**（新 partial 顶部注释写明分类）：真存储是配置快照 `_displayColorProfilesSnapshot` + 选中项、RGB 草稿三元组、已应用镜像、管线能力两布尔、`_hasOriginalDisplayColorProfile`、4 条状态串与新增的草稿脏标记 `_isRgbGainDraftDirty`；`Can*` 门控、标签、`IsRgbAdjustmentPending` 是派生，只从 `NotifyColorManagementDerivedState` 发通知。预览防抖 CTS 与「已预览的显示名」是短暂效应而非页面状态：重建永不调度/取消它，只在显式调度点（草稿意图、Reset、预设应用采纳）启停。
- **单一重建入口** `RefreshColorManagementPageState(desiredSelection)`：先换集合（通知 `DisplayColorProfiles`）→ 按路径从快照恢复选中 → 统一发派生通知 + 抬升全部命令。加载、选择意图、应用/导入/恢复/删除完成、切显示器都只调它；它永不写状态字段、RGB 草稿与已应用镜像，流程写字段后调重建。
- **公开 setter 只表达意图**：选择 setter（抑制 + epoch 守卫下）走核心 setter、递增检查代、显式启动检查、调重建；滑杆 setter 是文档化的草稿例外（脏标记 + 通知 + 调度预览，不每 tick 全量重建）。内部一律走核心 setter：`SetSelectedDisplayColorProfileCore`、`SetRgbGainDraftCore`（无预览、不置脏）、`SetAppliedRgbGainsCore`。检查采纳只写已应用镜像，草稿仅非脏时跟随。
- **代次守卫替代散装引用比较**：`_colorLoadGeneration`/`_colorInspectGeneration` 双计数 + `IsColorLoadCurrent`/`IsColorInspectionCurrent`（代次 + 显示器/路径复查，替换只比引用的 `ReferenceEquals`——重载会换实例）。Load/Inspect/Apply/Import/Restore/Delete 每个 `await` 后复查；过期完成记 `display.icc.stale.*` 后直接返回。不支持/无选择时 Load 仍走 Refresh 统一呈现空状态；管线读取的代次检查保证能力布尔不被旧屏结果污染。复审补强：检查捕获同时带发起时的 (MonitorId, 显示名)，同名换屏时路径相同也视为过期；`_hasOriginalDisplayColorProfile` 的每次 `await` 后赋值都先复查；Load 的快照推迟到全部阶段成功后在最终复查点与 Refresh 一起发布（此前先赋值快照、后 await，抛错时快照与可见列表不一致）；加载期间用户显式选择以「意图代次==本轮加载代次」记录，最终 Refresh 保留该选择而非强制选中活动配置。
- **切显示器是显式重置点**：`SelectedMonitor` setter 在显示名**或 MonitorId** 变化时（恢复预览效应之后、加载启动之前）调 `ResetColorManagementStateForMonitor` + Refresh：清快照/选中、草稿与已应用回中性且未知、能力清零、状态回默认串、双代递增。同步完成，界面在新屏名下永不显示旧屏状态。（复审：只按显示名判断时，同名/无名 ConnectionDescription 的两台显示器共用上一屏状态。）
- **状态文本单一写入源**：派生刷新不写状态字段；各流程写字段后调 Refresh 或 Notify。语言切换扇出新增 `SafeNotify("color-page", NotifyColorManagementDerivedState)`：此前色彩状态靠 `PropertyChanged("")` 广播偶然刷新，改为构造保证。
- **Restore 保留绕过协调器（有意）**：Core 没有表达「原始备份」的 `SettingValue`/写入器，走协调器需新增 Core 契约，超出页面重构范围；`InvalidateAppliedValueAsync` 语义逐字保留，理由写在流程注释里。（后续：恢复原配置功能已整体删除，本条随之失效，见 `docs/color-monitor-isolation.md`。）
- **跨文件写者收敛**：预设应用的 RGB 采纳入 partial 的 `AdoptAppliedRgbGains`（镜像+草稿 Core 移动、清脏、写状态、Notify），调用方随后显式 `ScheduleRgbPreview()` 一次——仅当增益与采纳前草稿不同（复审修正：无条件调度会让重复应用相同增益的预设也发预览并覆盖状态行，且对已校准 ramp 重复缩放）；值变化时「预览文案约 350ms 后覆盖预设状态行」仍为既知怪癖（本轮只注明不修）；预设保存捕获的已应用镜像读取走 `GetKnownAppliedRgbGains()` 助手。另：选择意图 setter 忽略 null（同设置页 picker 先例）——编组延迟到达的 null 写回若发生在 Refresh 恢复选中之后，epoch/抑制无法识别，而内部清空选中走核心 setter，不受影响。

- **平台调用携带身份**（后续隔离补强，见 `docs/color-monitor-isolation.md`）：服务接口从裸显示名改为 `DisplayColorTarget`，平台按稳定键校验目标后才操作；生成文件的增益采纳与预设捕获另有溯源门。本页代次守卫仍以 (代次, MonitorId, 显示名) 为准，与平台身份校验互补。

## 有意行为变化（仅竞态/边缘路径）

1. 过期 load/inspect 结果丢弃而非覆盖（此前可交错写状态）；
2. 切显示器重置色彩状态而非残留陈旧草稿/能力/状态（此前草稿留存到新屏）；
3. 检查不再覆盖脏草稿、不再调度预览（非脏草稿仍采纳）；
4. 文件名/文件选择弹窗期间切显示器则 Apply/Import 中止（此前有跨显示器误提交风险；Apply RGB 改为提交捕获的三元组快照）；
5. 未选显示器时滑杆/picker 禁用（此前为可点但无操作）；
6. 操作提交在途时切显示器：旧屏写入照常发生，但其后的状态写（含失败/异常路径与 `_hasOriginalDisplayColorProfile` 赋值）全部中止，Apply RGB 成功仅在草稿仍等于捕获快照时清脏；
7. 加载期间用户的显式选择被保留，不再被加载完成时的「选中活动配置」覆盖（此前直接赋值选中项同样丢弃该选择）；
8. 重复应用与当前草稿相同的 RGB 增益不再调度预览（此前公开 setter 逐通道变化才调度，值未变时本就不调度——此条为恢复既有可观察行为）。
其余零变化：Core/平台契约、协调器写入（RGB 原子、ICC）、状态文案、350ms 防抖、删除门控谓词、Restore+Invalidate 语义、全部 `DiagnosticLog` 事件名（另加 `display.icc.stale.*` 与 `color.page.refresh.failed`）。

## 改造成本与风险点

- 集合替换即选中回推：必须先通知集合再恢复选中，且恢复在写回抑制下按路径匹配（快照实例），否则 picker 选中被丢或回推误判为用户意图重复检查——用抑制标志 + epoch 双守卫（照抄设置页，纯 flag 在设置页栽过跟头）。
- 同步重建在意图 setter 里执行：入口内部异常隔离 + 记日志（`color.page.refresh.failed`），抛错不得阻断调用方（切显示器加载）。
- `IsHdrEnabled` setter 可达路径多（预览/应用/加载）：它只调 Notify、永不调 Refresh，避免门重入与流程中途重建。
- 派生属性禁止零散补发：新增派生（`CanEditRgbAdjustment`/`CanSelectDisplayColorProfile`）必须登记进统一通知；XAML 两处 Restore 与 Delete 的冗余 `IsEnabled` 已删，正确性由 Notify 统一抬升命令背书。
- `SetField` 在非 setter 调用点必须显式传 `nameof(...)`（核心 setter 均照此办理）。
- 对话框 delegate 保持 VM 上可变 `Func` 属性（窗口注入、测试直接赋假实现）：构造注入属额外 churn，本轮不做。

## 改造顺序（本次实际采用）

1. **特征测试先行**（提交 `test(color): characterize...`）：先加行为中立 seam（`ColorLoadForTests`/`ColorInspectionForTests` 任务句柄、`InspectColorProfileForTests` 替代静态检查器、`RgbPreviewDelayForTests`），再以完整假 `IDisplayColorProfileService`（含按显示器门闩）钉住 13 例当前行为，其中两例显式标注 QUIRK（检查采纳调度预览、切屏草稿留存）供第 3 步翻转；
2. **结构重构**（提交 `refactor(color): ...`）：新 partial 归位状态、单一重建入口、意图/核心 setter、代次守卫、切屏重置、流程逐个改写（预览逻辑逐字保留为唯一已守卫流程的参照）、XAML 派生门控；
3. **回归测试**（提交 `test(color): regression...`）：翻转两处 QUIRK 期望，新增 9 例锁死事故形态（过期加载丢弃、A→B→A 收敛、脏草稿保护、切屏同步重置、写回抑制、删除门控通知、语言扇出按名重通知、弹窗期切屏中止、Refresh 不覆盖状态文本）。全套 253/253；
4. **复审补强**（提交 `fix(color): address review findings...`）：9 条复审发现（6 important + 1 pre-existing + 2 nit）全部处理，新增 6 例回归（提交中途切屏、提交期间拖动保脏、null 写回忽略、加载期用户选择保留、同名换屏重置、预设预览按需调度），全套 259/259；
5. **第二轮复审补强**：状态文案与快照同在发布点落地（不再提前于管线阶段）；选择意图仅接受当前可见集合内的项（跨重建写回在集合外，epoch 守卫看不见时靠此拦截，含重置后空列表情形），意图对在刷新门下成对读写防撕裂；过期检查完成时恢复默认检查状态（不再永久停在「正在检查…」）；旧显示器预览恢复失败的文案按当前显示器守卫；Apply 成功且草稿回到快照时取消待定防抖预览。新增 5 例回归，全套 264/264。取舍：选择 setter 仍忽略 null——真实「清除选择」手势与延迟 null 写回不可区分，上一轮的事故形态（写回清空恢复的选择）优先，内部清空走核心 setter。

测试基建要点（供后续页面复用）：构造器/选择 fire-and-forget 流程用内部任务句柄 seam 等待，不轮询状态文本；静态纯函数（`IccProfileInspector.Inspect`）给 VM 层 `Func` 缝供测试造数，真实 ICC 文件夹具太重不入无硬件测试；预览防抖用可调延迟缝保持确定性（测试置 150ms 而非 0：0 会让防抖在两次 setter 间隙真跑）；假路径在 Linux 上必须用正斜杠（`Path.GetFileName` 不认反斜杠，删除门控测试踩过）；对话框 delegate 直接赋假实现（含可控门闩 TCS）。

硬件验证（自动测试不声称覆盖，仍待 Windows 实机）：拖动→预览→Apply RGB（文件名弹窗）→恢复原始配置；HDR 开启门控；删除生成的非默认配置；导入附带 `test-srgb.icm`；双显示器 A→B→A 切换；带 RGB 预设的应用与预设保存捕获增益；带待定预览退出应用后屏幕恢复。
