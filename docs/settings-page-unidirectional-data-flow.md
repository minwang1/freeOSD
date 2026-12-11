# 设置页单向数据流改造经验

适用范围：`src/MonitorControl.App/ViewModels/ControlViewModel.SettingsPage.cs`、`ControlViewModel.LoginStartup.cs`、`ControlViewModel.AutoDim.cs`、`App.axaml.cs`（外观执行器）、`MainWindow.axaml` 设置页。本文记录该页从「三处真值 + code-behind 驱动」改为单向数据流的实际教训，供后续页面改造参照。模式选择依据：微软官方 MVVM 指引（ViewModel 持有呈现状态、动作走 `ICommand`、code-behind 不放业务逻辑）与 Avalonia 官方绑定文档（输入 TwoWay、命令/显示 OneWay）均未推荐 Elm 式 Reducer；完整不可变状态树只在按显示器分区的曲线页有正当理由（见 `docs/core-contracts.md`），本页采用预设页的轻量模式。

## 改造前的问题形态

- 外观真值三处存放：`App` 三个字段、JSON 文件、picker 选中项。三个 picker 无绑定，靠 `MainWindow` 的 `SelectionChanged` 事件调用 `App` 静态方法；主题应用失败时只记日志直接返回，picker 已换新选中却无人回滚——界面、文件、内存主题可以两两不一致。
- 登录启动开关 TwoWay 直绑 setter 副作用：setter 里改字段 + fire-and-forget 调服务，失败回滚靠直接改背衬字段绕过 setter 自身；构造器的 fire-and-forget 加载在用户拨开关后完成会覆盖用户选择。
- 派生通知散落手写：自动变暗的 `CanToggle*/CanEdit*/CanApply*` 与状态通知在六处流程里逐个补发，漏一处即过期；且 `AutoDimStatus` 已计算却没有 XAML 绑定，保存失败的原因用户看不见。

## 采用的模型

- **真存储与派生严格分开**（代码注释写明分类）：真存储只有外观三元组、登录启动已采用值、自动变暗已持久化镜像、两条状态文本字段；picker 选中项与选项标签、`AutoDimEnabled` 与全部 `Can*` 标志、登录启动门控都是派生。
- **单一重建入口** `RefreshSettingsPageState`：语言变化时重建选项 → 按枚举值从真存储恢复三个选中项 → 非脏时回镜像变暗编辑器 → 统一发派生通知。所有流程（加载、意图、切换、应用、策略错误采用）只调它。
- **公开 setter 只表达意图**：三个 picker 的 setter 是用户动作——先经 `IAppearanceSettingsApplier` 执行（主题/语言包/托盘），抛错即中止不采用不落盘，成功才写真存储并落盘；开关类不用 setter 副作用，改 OneWay + `Toggle*Command`，成功才采用、失败由重建回读真值。内部一律走核心 setter（只写背衬+通知）。
- **单一真值归位 VM**：外观三字段从 `App` 搬入 VM；`App` 只做执行器（`ApplyAppearance`/`ApplyLanguage`），启动时仅加载一次并注入构建参数；语言切换的界面刷新扇出（VM 字符串、控件、曲线）随语言意图一并完成，窗口只保留输入源 picker 的选中循环。
- **写回抑制 + 刷新串行化**：与预设页相同的抑制标志 + 刷新门（`ControlViewModel.cs` 预设区先例）。
- **状态文本只有一个写入源**：派生刷新不写 `AutoDimStatus`/`LoginStartupStatus` 的字段，只发通知；各流程写字段后调重建。例外：策略轮询线程的错误回调只写状态字段并发两条通知（注释标明），不从后台线程跑完整重建。
- **编辑草稿是投影的例外**：变暗亮度/超时编辑器脏时即草稿面，重建不覆盖；加载与保存失败是显式采用点，先强制回镜像再重建。
- **写入权威不转移**：自动变暗仍由 Core 的 `AutoDimPolicyService` persist-then-adopt 写盘，VM 只镜像；登录启动真源仍是系统注册表项，经 `ILoginStartupService` 读写。

## 改造成本与风险点

- 选项集合替换即选中回推：语言切换重建选项数组后必须按枚举值（不是记录相等——`AccentColorOption` 含 `IBrush`）在抑制下恢复选中，否则回推会误判为用户意图重复执行。
- 选项按语言只建一次：每次重建都新建画刷会破坏 `SelectedItem` 引用 identity，选中项无法高亮；用「上次建表语言」守卫。
- 同步重建在 setter 里执行：入口内部异常隔离 + 记日志，抛错不得阻断调用方后续初始化。
- 派生标志没有兜底订阅：全部依赖重建入口的统一通知；新增派生属性必须登记在统一通知方法里，禁止调用方零散补发（编辑器草稿 setters 只发脏标记驱动的 `CanApply*`，是明示的例外）。
- `SetField` 在非 setter 调用点必须显式传 `nameof(...)`。
- 构造器期 fire-and-forget 加载不得被用户动作抢跑：登录启动用「加载完成」标志门控开关，自动变暗沿用既有 load-completed 门控。

## 改造顺序（本次实际采用）

1. 先写零行为变化的特征测试把当前行为钉住（存储默认值与逐字段回退、登录加载/切换/失败回滚、变暗切换与应用回滚及编辑器回镜像）；
2. 再引入单一真值与重建入口替换三处范式，公开 setter 改意图语义，内部改走核心 setter；
3. 新增回归测试锁死本次事故形态（主题失败三处一致不落盘、加载期开关门控、脏编辑器在重建后存活、重建不覆盖状态文本）。

测试基建要点（供后续页面复用）：VM 需假后端/假登录服务/假外观执行器/临时目录存储；构造器 fire-and-forget 加载用内部任务缝（`LoginStartupLoadForTests`）等待；自动变暗走真实策略服务 + 内存假存储（保存失败可控），不走 UI 线程事件路径；外观执行器失败用抛错假件注入，不依赖无头 Avalonia 主题应用。
