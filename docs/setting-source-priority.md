# 显示器设置来源归属与仲裁

状态：已实现（增量构建通过；Core 契约以 `--no-restore --no-build` 运行通过；未做实机验证）
范围：显示器设置在手动操作、每日曲线和前台应用自动化之间的归属与写入
目标平台：沿用现有平台能力；本文件不代表任何尚未验证的平台支持

相关方案：[`inactive-monitor-auto-dim-plan.md`](inactive-monitor-auto-dim-plan.md)。rank 0 已由自动变暗实现：策略经 App 层网关在胜出来源之后施加亮度输出覆盖（见 §5.4）。

---

## 1. 问题与目标

同一显示器设置可能同时由手动控件、每日曲线和前台应用自动化写入。每显示器串行锁只能防止硬件命令并发，不能决定哪个来源的值应最终生效；旧的异步写入因此可能覆盖更新的目标。

目标是让自动来源遵循统一归属：每个来源维护自己的候选，系统针对每台显示器的每个设置项选出唯一自动胜者，再由统一协调入口写入。来源更新和来源退出都触发重新仲裁。手动操作不参与仲裁，而是受同一串行门保护的一次性直接写入。

## 2. 范围

覆盖显示器预设和控制流程管理的设置项，包括：

- 原始 VCP 设置项，例如亮度、对比度、色温、输入源以及其他已识别控件。
- HDR、RGB 增益、ICC 配置文件。
- 显示模式、分辨率和刷新率等受支持的显示设置。
- 曲线当前支持的通道；未被曲线支持的设置项不创建曲线候选值。

应用主题、语言、窗口位置等应用偏好不属于显示器设置，不参与此机制。

## 3. 归属策略

对每台显示器、每个设置项独立采用以下顺序：

| 排名 | 来源 | 生效规则 |
| --- | --- | --- |
| 0 | 不活动显示器变暗（已实现，见 §5.4） | 作为输出覆盖在自动胜者之后应用，不参与来源比较，也不改写候选。 |
| 1 | 前台应用自动化 | 当前自动化选中的预设包含该设置项时胜出。未命中应用规则时沿用现有默认预设回退行为。 |
| 2 | 每日曲线 | 对曲线支持的设置项提供持续更新的候选值；被更高排名压住时仍更新候选，待上层退出后使用最新值。 |
| — | 手动控件、显式应用预设 | 一次性直接写入，不创建候选、不参与仲裁。写入后使该键的自动缓存失效，下一次自动刷新重新写入。 |

一个来源没有提供某个设置项时，不占用该项的排名。例如应用自动化没有 HDR 项，不妨碍 HDR 使用曲线候选。自动应用新的预设时，先移除同一来源上一份预设的候选，再提交新预设中的项目，避免未出现在新预设中的旧值继续生效。

同一自动来源对同一显示器、同一设置项最多只有一个当前候选：前台自动化使用当前选中的配置，曲线使用该显示器当前启用的对应曲线提供目标。

## 4. 仲裁器与写入架构

### 4.1 仲裁状态

以 `(MonitorId, SettingId)` 作为仲裁键。`SettingId` 能区分 VCP 码、HDR、RGB 增益、ICC 配置文件和显示模式等不同设置。每个键保存各自动来源当前候选值；候选值使用类型化数据，不用任意 `object` 混装不同设置值。

职责划分：

1. **来源更新**：曲线调度器和前台自动化向协调服务提交或撤销一个自动来源的候选值；手动路径调用 `SubmitManualAsync` 直接写入。
2. **排名解析**：纯逻辑解析器按设置键选出排名最高的自动候选，并返回来源和值。相同状态输入得到相同结果，不执行 I/O。
3. **统一协调写入**：仅当胜出来源或目标值变化时，协调器通过每设置键锁提交设置。写入前重新确认当前胜出值，避免排队的旧目标在新目标之后落到硬件。
4. **类型化写入分派**：依据设置类型调用现有 VCP、HDR、ICC、RGB 或显示模式流程。每类流程保留自己的能力检查、读回和错误处理。

仲裁状态按显示器隔离。一个显示器或设置项的候选更新不得改变其他显示器或其他设置项的胜者。

### 4.2 设计模式选择

来源选择采用显式的**优先级策略/仲裁器**，写入协调采用**单一写入者**。仲裁器只解决“当前哪个自动来源的值有效”；写入处理器只解决“如何按对应类型安全地应用这个值”。

不使用责任链来决定来源排名。责任链通常把请求交给一连串处理器，直到有一个处理；本功能要同时保留多个来源状态，并在来源变化后重新比较它们。用链顺序表示排名会隐藏决策规则，也难以自然实现低优先级候选持续更新和高排名撤销后的回退。

设置类型写入分派采用策略/处理器注册表，例如 VCP 写入器、HDR 写入器、ICC 写入器和显示模式写入器。它们不参与来源排名。

## 5. 接口契约

### 5.1 类型与键

- `SettingKey` = `MonitorId + SettingId`。`SettingId` 标识具体设置，例如 `Vcp(0x10)`、HDR、RGB 增益、ICC 配置文件或显示模式。
- `SettingValue` 是按 `SettingId` 匹配的类型化值，不允许用任意 `object` 作为公共值契约。
- `SettingSource` 只有 `Manual`、`ApplicationAutomation`、`Curve`。`Manual` 只用于直接写入器的执行细节，不能进入候选集合；`SettingSource.Preset` 已删除。
- `SettingPriority` 唯一维护排名：`ReservedInactiveMonitorDimmingRank = 0`、应用自动化为 1、曲线为 2。`Rank(Manual)` 抛出 `ArgumentOutOfRangeException`。
- `ResolvedSetting` 返回来源胜者、基础目标值和最终输出值，供 UI 与诊断显示。输出覆盖不得伪装成来源候选。

### 5.2 自动候选 API

```csharp
SubmitAsync(SettingKey key, SettingSource source, SettingValue value, CancellationToken cancellationToken)
PublishCandidateAsync(SettingKey key, SettingSource source, SettingValue value, CancellationToken cancellationToken)
RemoveCandidateAsync(SettingKey key, SettingSource source, CancellationToken cancellationToken)
RemoveSourceCandidatesAsync(MonitorId monitorId, SettingSource source, CancellationToken cancellationToken)
ReplaceSourceCandidatesAsync(MonitorId monitorId, SettingSource source, IReadOnlyList<SettingCandidate> candidates, CancellationToken cancellationToken)
```

提交或移除候选后，协调器按该设置的当前候选重新仲裁。配置来源整体替换时，调用方须移除该来源先前提供、但新配置不再包含的设置候选，防止旧值残留。曲线可持续提交新候选；被高排名压住时仍更新候选值。传入 `Manual` 会抛出 `ArgumentException`。

### 5.3 手动一次性写入 API

```csharp
SubmitManualAsync(SettingKey key, SettingValue value, CancellationToken cancellationToken)
InvalidateAppliedValueAsync(SettingKey key)
```

手动写入在每设置键锁内直接调用类型化写入器，不创建候选，也不读取或修改其他来源的候选。无论写入成功、失败还是取消，返回前都移除该键的 `_applied` 缓存，因此下一次自动刷新即使目标值相同也会重新写入。`InvalidateAppliedValueAsync` 只使缓存失效，不写硬件。

### 5.4 输出覆盖 API

```csharp
SetOutputOverrideAsync(SettingKey key, OutputOverride value, CancellationToken cancellationToken)
ClearOutputOverrideAsync(SettingKey key, CancellationToken cancellationToken)
```

输出覆盖在自动胜者确定后应用，不进入来源排名、不改写或移除任何候选。覆盖与基础目标必须使用该 `SettingId` 对应的类型；VCP 亮度变暗值以百分比表示，由亮度写入处理器按该显示器能力映射到设备值。自动变暗只对 `Vcp(0x10)` 使用输出覆盖。

自动变暗经 App 组合层的 `BrightnessOutputOverrideGateway` 接入上述契约（不是协调器新来源）：有亮度候选时仅透传 `Set/ClearOutputOverrideAsync`，清除时协调器重放当前赢家。协调器在无任何基础候选时仍按契约返回 `NoCandidate` 并拒绝单凭覆盖写设备；该情形（用户仅手动调过亮度）由网关在 App 层回退——变暗边缘读回的原始设备值作为快照暂存，无候选时以一次性手动写入完成变暗/恢复，协调器契约不变。

所有自动硬件写入由仲裁协调器及其类型化处理器单一提交；手动一次性写入也只经过同一协调器的键锁和同一类型化写入器。来源提交方和输出策略不得直接调用平台后端写同一设置项。每显示器串行继续复用现有写入责任方；写入前重新校验最终目标，避免旧的排队目标覆盖新胜者。

## 6. 与现有流程的集成边界

- 手动 VCP 写入、HDR 开关、RGB/ICC 操作、刷新率与分辨率均改为 `SubmitManualAsync` 一次性直接写入；曲线调度写入和前台上自动化中的预设设置改为提交自动候选。非显示器设置和非仲裁设置不在此机制内。
- 曲线现有支持的通道提交曲线候选；关闭曲线或该通道后撤销候选。曲线调度器不得绕过协调器直接写受仲裁的设置。
- 自动应用预设应按来源整体替换候选集合；新预设缺少某个字段表示该来源不再提供它，由仲裁器回退至其他仍有效的自动来源。
- 没有自动候选时不写设备，也不从“首次读取到的设备值”合成手动候选。`ISettingBaselineProvider` 与 `SettingBaselineProvider` 已删除。唯一例外是 App 层自动变暗网关的快照恢复：仅用于撤销本网关自己造成的变暗，且候选一旦出现即丢弃快照（见 §5.4）。
- 当前应用自动化作用于选中的显示器，本实现保持该行为，不顺带改变自动化作用范围。
- 设备不支持、能力检查失败或写入/读回失败时，记录并显示现有失败状态；不得把低排名值写入硬件并显示成高排名设置成功。失败不会自动删除仍有效的自动候选。
- 显示模式变更继续使用现有试用、确认与定时回滚流程；仲裁不得绕过安全确认。显示模式试用失败、取消或回滚时恢复该来源上一次已确认的候选；原先没有已确认候选时撤销新候选，不留下从未确认的候选。手动显示模式操作仍是一次性写入。
- 每显示器硬件写入仍需串行；协调器不得再引入第二把可能与现有锁形成死锁的设备锁。锁顺序为 显示器门 → 协调器键锁 → 设备 I/O，协调器从不取显示器门。
- 现有预设与自动化 JSON 格式保持兼容；仲裁候选属于运行时状态，不将设备句柄或机器状态写入仓库或预设文件。

## 7. 验收标准

### 硬件无关逻辑

- 对同一设置键，验证应用自动化（rank 1）压过曲线（rank 2）；手动来源不能进入仲裁。
- 更新被高排名压住的低排名候选，不改变当前胜者；移除高排名候选后，下一有效来源胜出，且使用其最新目标。
- 自动替换候选集合后，旧来源独有的字段不残留；新集合缺少的字段正确回退。
- 曲线关闭或单个通道关闭只移除对应设置候选，不影响其他通道和设置项。
- 两台显示器上的相同设置键互相独立；不同设置键也互不影响。
- 并发来源变化后，最终提交结果匹配最新胜出的候选，不被旧的排队目标覆盖。
- 写入失败不伪报成功、不静默改用低排名值；后续来源变化仍可正常重新仲裁。
- 手动写入不创建候选；写入失败仍使自动缓存失效；没有自动候选时返回 `NoCandidate` 且不写硬件。
- 显示模式试用失败恢复该来源此前已确认的候选；没有此前候选时不留下新候选。

### 设置类型集成

- VCP 值通过原有每显示器串行、写入和读回流程。
- HDR、RGB、ICC、显示模式等预设字段经过同一自动来源仲裁，但仍调用各自类型化、安全且具备能力检查的应用流程。
- 显示模式仍保留试用确认与自动回滚要求。
- 界面能辨识当前设置项的自动来源；手动一次性写入不显示为持续候选。

硬件无关用例用于验证归属状态逻辑。真实 DDC/CI、HDR、ICC、显示模式和各平台桌面集成需在对应硬件/平台上单独验证，不得以单元测试代替。

## 8. 实现与验证状态

- Core 契约检查：`SettingArbitrationTests` 覆盖上述归属、替换、隔离、并发、失败、输出覆盖、手动一次性写入和显示模式恢复路径。
- 已执行 `$env:AVALONIA_TELEMETRY_OPTOUT = '1'` 与 `dotnet build .\MonitorControl.sln --no-restore -m:1 -v:minimal`：0 错误，2 个 NU1900 离线警告。
- 已执行 `dotnet run --project .\tests\MonitorControl.Core.Tests\MonitorControl.Core.Tests.csproj --no-restore --no-build`：111/111 契约检查通过。
- 与自动变暗合并后全量运行同一命令：131/131 契约检查通过（含网关 5 项）；未做实机验证。
- 精确命令 `dotnet run --project .\tests\MonitorControl.Core.Tests\MonitorControl.Core.Tests.csproj` 在当前 worktree 仍报 `生成失败。请修复生成错误并重新运行。`（0 错误），未将其视为通过。
- 未执行 Windows 实机、Linux 或物理显示器验证。

## 9. 文档与构建要求

用户可见行为变化时同步更新 `README.md`、`README.zh-CN.md`、`UI-DESIGN.md` 和 `plan.md`。代码修改后按仓库要求使用默认 `bin/`、`obj/` 输出执行增量 solution build；测试仅在用户要求测试或验证时执行。