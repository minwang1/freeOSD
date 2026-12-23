# C# + Avalonia 跨平台迁移开发计划

## 1. 目标

开发 **C# + Avalonia** 桌面应用，目标平台为 Windows 和 Linux。界面依照 [`UI-DESIGN.md`](UI-DESIGN.md)。

首要目标是安全、可维护地覆盖显示器发现、DDC/CI 常用控制、预设和 OSD/VCP 识别。Windows 专属的刷新率、HDR、前台应用自动切换、登录启动等分别通过平台能力接口提供。Linux 支持先明确发行版/桌面/显示会话，再逐项实现，不能把“可编译”当作功能兼容。

## 2. 项目状态与约束

- 仓库已初始化 Git；活动代码全部位于根 `src/`。
- UI 规格位于 `UI-DESIGN.md`。Core 边界审查决策记录在 [`docs/core-contracts.md`](docs/core-contracts.md)。
- 当前开发环境可见 .NET SDK `10.0.403`。目标框架计划使用 `net10.0`；Avalonia 和其他 NuGet 包应采用明确版本并提交锁定/可重复还原配置。
- 初始 Avalonia 模板当前固定引用 Avalonia `12.1.4`，目标框架 `net10.0`；进入正式功能开发前需确认模板/包版本策略并保持所有 Avalonia 包版本一致。
- 用户要求将代码工作交由子代理实施、由主代理规划与监控；App/Core 脚手架和契约工作已完成。
- Avalonia UI 组件视觉层采用 TKCode.Arc `0.3.2-preview.2`，Avalonia 保持 `12.1.4`；使用 Arc 原生控件和 design tokens，包版本固定，需持续评估 preview 包稳定性。

## 3. 目标架构

```text
┌────────────────────────────────────────────┐
│ MonitorControl.App                          │
│ Avalonia UI + MVVM + composition root       │
└───────────────────┬────────────────────────┘
                    │ use cases / contracts
┌───────────────────▼────────────────────────┐
│ MonitorControl.Core                         │
│ domain models, profile logic, VCP workflows  │
│ capability abstractions, validation         │
└───────────▲──────────────────▲─────────────┘
            │                  │
┌───────────┴──────────┐ ┌─────┴────────────────┐
│ Platform.Windows     │ │ Platform.Linux        │
│ DXVA2, DisplayConfig │ │ DDC/CI, desktop APIs  │
│ focus/startup/tray   │ │ capability adapters  │
└──────────────────────┘ └──────────────────────┘
```

### 技术决策

| 领域 | 计划选择 | 说明 |
|---|---|---|
| UI | Avalonia + XAML，MVVM | 共享页面和 ViewModel；用 UI-DESIGN 分层，避免窗口代码直接执行设备 I/O。 |
| 语言/运行时 | C# / .NET 10 | 与当前已安装 SDK 匹配；最终发布策略需分别验证 Windows、Linux RID。 |
| 依赖方向 | App → Core ← 平台适配器 | Core 不引用 Avalonia、Windows API 或 Linux 命令行实现。 |
| 后台任务 | async/await、CancellationToken、每显示器串行命令队列 | 防止慢速设备操作冻结 UI 或并发写入。取消不得跳过恢复阶段。 |
| 配置与报告 | JSON DTO + 明确 schema version | 新 C# schema 是活动项目的数据契约；旧目录代码不作为格式定义来源。未来若要求迁移用户数据，单独定义并审查输入格式。 |
| Windows DDC/CI | 平台项目封装 DXVA2 P/Invoke | 移植当前发现物理显示器、能力读取、VCP 读写逻辑；原生句柄生命周期封装在 adapter 内。 |
| Linux DDC/CI | 独立 adapter；先做技术验证再定绑定策略 | 比较系统 `ddcutil` 调用与 `libddcutil` 绑定的可维护性、权限、设备选择和错误处理；明确 X11/Wayland 不影响 DDC 访问的边界。 |
| Linux 显示模式/HDR | 后续按桌面/协议能力实现 | 桌面环境和 compositor 差异大；没有经过验证的 API/权限路径时，不展示可操作开关。 |
| 日志 | 结构化、轮转、本地保存 | 控制读写诊断已写入本地日志；不得记录用户隐私或无关机器信息。 |

建议按如下解决方案拆项目；初始脚手架实施后可基于实际模板调整命名，但须维持依赖边界：

```text
MonitorControl.sln
src/
  MonitorControl.App/
  MonitorControl.Core/
  MonitorControl.Platform.Windows/
  MonitorControl.Platform.Linux/
tests/
  MonitorControl.Core.Tests/
  MonitorControl.Platform.Tests/
```

## 4. 功能范围与验收阶段

### P0：可运行骨架和核心契约

- 建立解决方案、Avalonia 桌面入口、主窗口、导航占位和 MVVM/依赖注入骨架。
- 定义显示器、VCP 能力/值、后端能力、操作进度、预设 DTO 和平台服务接口。
- 稳定契约前明确刷新率试用事务/恢复责任、VCP 错误语义、取消与恢复不变量、能力探测语义，以及 Profile 唯一写入来源；决策记录在 `docs/core-contracts.md`。
- 明确 `MonitorControl.App` 对平台后端的组合方式及无硬件时的空状态。
- 验收：项目结构和依赖箭头清楚；Core 可脱离 Avalonia 引用；应用可启动到 UI 壳（具体构建验证另行安排）。

### P1：Windows 后端与基础控制闭环

- 移植 Windows 显示器枚举、物理监视器句柄获取/释放、DDC/CI 能力读取、VCP 读写。
- 做扫描、刷新、亮度/对比度、RGB、色彩预设、输入源控制。
- 实现 UI 异步状态、能力驱动控件、错误提示、显示器切换和句柄重获。
- 对控制项能力读取、VCP 读写结果、模式验证/应用/读回/恢复记录本地诊断日志，便于分析实际设备响应。
- 对 Windows DDC/CI I2C 传输错误与校验和错误采用一次、250 毫秒延迟重试；单项 VCP 读取仍失败时只将对应曲线通道标为未知且禁止写入，其他已知通道继续运行；能力列表仍不可读时曲线调度保持暂停。完整控制快照仍要求全部必需读取成功。
- 输入源写入二次确认；所有硬件命令按显示器串行执行。
- 验收：与旧版基础控制行为一致；异常/断连时不崩溃、不泄露句柄；实机检查是发布前必需条件。

### P1.5：Windows 分辨率与刷新率设置（当前优先工作）

- 从当前显示器枚举可用显示模式，并保留完整 Windows 模式快照用于恢复。
- UI 将分辨率与刷新率作为独立选择器和独立应用操作；分辨率选项保持当前刷新率，刷新率选项保持当前分辨率。
- 用户明确选择并应用任一设置后，启动 15 秒试用；确认则提交，取消或超时则自动恢复原模式。
- 恢复失败必须可见并允许重试；应用级协调器负责计时和终态，不能由窗口倒计时承担安全责任。
- UI 仅在平台能力允许枚举和设置时展示操作；两组选项去重，避免混淆分辨率和刷新率。
- 验收：Windows 构建和模拟后端流程通过；真实屏幕切换、确认与超时恢复需在 Windows 实机验证。Linux 刷新率另在 P5 按指定桌面会话评估。

### P2：配置、预设和托盘生命周期

- 实现用户数据目录、JSON schema version、结构化日志、预设保存/应用/删除。
- Windows 预设保存当前分辨率和刷新率；前台应用规则可由用户显式启用显示模式自动应用。自动应用在 15 秒事务窗口内校验读回并确认，异常时依靠回滚；Linux 不宣称支持此行为。
- 兼容已识别自定义控件配置；自动化规则的 DTO 和规则引擎先跨平台抽象。
- 实现托盘、关闭窗口行为、窗口状态保存；登录启动按平台适配。
- 设置页提供全局“自动变暗”开关（默认关闭）及变暗亮度/空闲超时编辑器：偏好持久化到 `auto-dim-settings.json`，保存失败时开关回滚并显示状态；实际变暗经亮度输出覆盖网关（`BrightnessOutputOverrideGateway`）接入来源仲裁（rank 0），无候选时以变暗边缘读回的原始值快照恢复。Windows 已接线（待实机验证）；Linux 无全局指针能力。
- 验收：旧配置可导入或有明确迁移结果；应用预设部分失败时报告逐项结果；退出时不会中止必要的恢复工作。

### P3：Windows HDR 与自动切换

- 移植 HDR 查询/切换和状态复读验证。
- 移植前台应用识别、程序绑定、默认预设回退；自动应用预设不得切换输入源。
- 验收：失败和进程切换场景不会阻塞 UI；刷新率变更必有可靠回滚计时；功能在不支持的设备路径上正确降级。

### P3.5：Windows GPU 色彩校正（RGB SDR VCGT 首版实现中；MHC2/HDR 后续评估）

- RGB 调整是本阶段首要目标，与 DDC/CI RGB 增益分开：首版限定 SDR，生成独立 ICC 并通过 Windows 校准加载器应用 VCGT RGB 曲线；HDR/MHC2 暂缓，避免在缺少可信 ST.2086 显示器亮度元数据时生成误导性 profile。当前实机日志确认校准加载器开启、VCGT 能力受支持。
- 首版在设置页枚举活动显示器已关联的 ICC profile，支持导入、应用默认项和恢复原始默认 profile；备份持久化到当前用户数据目录。导入、应用和恢复已用 Windows 实机日志确认成功。
- ICC 只读解析已实现：校验文件头/标签边界，并报告 profile class、色彩空间、PCS、厂商/型号字段及 VCGT/MS00/MHC2 标签信息。VCGT 摘要识别公式/采样表结构、通道数、每通道采样点数和位宽；MHC2 摘要检查 LUT 点数、矩阵/LUT 数据块类型及边界。均不会读取校准数值，也不验证数值正确性或写入 profile。
- 活动显示器路径的只读能力探测已实现：查询 VCGT/MHC2 支持、MHC2 LUT/矩阵尺寸、系统级 WCS 校准管理加载器状态，并显示当前 HDR 状态；不修改显示状态。当前日志确认 VCGT/MHC2 查询成功且能力为支持、WCS 加载器开启、HDR 支持但关闭；实际校准曲线和画面效果仍未验证，且结果仍需在命名的 Windows/GPU/驱动矩阵中解释。
- 实施顺序：
  1. 定义 RGB 调整参数模型、默认中性值、范围/步进、输入校验和重置行为；UI 区分待应用值与当前已应用状态。
  2. 从首次应用前保存的原始显示器 profile 派生新的 profile 文件，保留原文件及原始 metadata，不直接覆盖源 ICC；写入每通道 VCGT 曲线和应用参数摘要并校验 ICC/tag table 边界。公式型 VCGT 和已有 MHC2 profile 暂不作为基底。
  3. 将生成的 profile 安装并关联为默认项；沿用现有备份，应用失败立即回滚并读回确认。中性值使用 identity VCGT 曲线。
  4. 加入取消/重置、重复应用、切换显示器和恢复原 profile 的状态处理；只允许逐项删除符合本应用标识的非活动 RGB profile，不删除用户导入 profile。
  5. 由用户在实际显示器上验证单通道及组合调整、恢复、HDR 开关影响，并用日志确认配置文件路径和关联读回；未验证的 GPU/驱动组合明确标为未支持/未验证。
- RGB 流程稳定后再做：亮度/白点高级校准、基于可信测量元数据的 MHC2/HDR 实机兼容验证。预设/自动化联动已实现但仍需实机验证。任何扩展都不得修改用户原 ICC 或跳过原 profile 恢复。
- 多显示器独立色彩文件生命周期已实现隔离（色彩文件按显示器隔离分支，见 `docs/color-monitor-isolation.md`）：生成文件与备份按稳定键身份令牌键控/溯源，他屏文件不可应用、采纳或删除；Windows 实机验证待办。
- 手动 RGB 生成已增加显式基底选择（色彩页“基底文件”下拉）：候选 = 本机文件夹配置 + 系统颜色目录中可作基底的已安装档案（合格判定与他机生成排除见 `docs/color-monitor-isolation.md`），选中即本次派生基底（三层自动选择已整体移除，无兜底）；未选禁用手动应用。预设/自动化沿用当前下拉选中的基底，未选或后台目标跳过。Windows 实机验证待办（重点：选 sRGB2014/校准档案作基底时生成文件结构、Dell 上矩阵型基底派生文件的加载结果）。
- 验收：Windows build 20348+；HDR 关闭且系统 VCGT 能力/校准加载器可用时，RGB 每通道及组合调整能生成独立 VCGT profile、应用并恢复原 profile，日志能确认目标设备和活动 profile；用户已确认颜色可见变化。HDR 下不应用 VCGT。RGB 可见效果在当前 Windows 显示器上已验证；MHC2/HDR 和多显示器效果仍未验证。
- RGB 参数及当前活动 ICC profile 已纳入保存预设和默认预设自动化路径；前台自动化日志记录规则命中或回退来源，并跳过输入源时不再将其误记为失败；滑块停止后尝试临时 Gamma Ramp 预览，点击应用后才生成带用户确认文件名的 profile；设置页提供单个生成 profile 删除，保护活动项/原始备份。仍需在用户环境验证 ICC/RGB 自动化、临时预览、删除、重启恢复和显示器切换行为。
- 技术评估见 [`docs/windows-gpu-color-correction-spike.md`](docs/windows-gpu-color-correction-spike.md)。

### P5：Linux 后端 MVP 和能力扩展

- 先选定 Linux 验证矩阵（建议至少记录发行版、桌面、X11/Wayland、显示器连接路径和权限）。
- 实现目标矩阵内的显示器枚举/DDC/CI 读写，并验证亮度、对比度及常见 VCP。
- 验证托盘、自动启动、前台应用跟踪、刷新率和 HDR 分别可支持的桌面/协议；每项单独能力声明。
- 若依赖系统 `ddcutil`，提供清晰的依赖检测、安装说明和权限错误文案；如采用原生绑定，记录库版本和打包策略。
- 验收：至少在目标 Linux 主机上完成真实显示器读写；文档明确已支持配置和已知限制。只通过 Linux 编译不算完成。

### P6：发布、升级与旧实现退役

- 配置 Windows 与 Linux 发布产物、图标、应用标识、配置目录、崩溃/日志策略。
- 分别测量安装包大小、启动时间和打开/托盘后台内存；按实际数据选择框架打包选项。
- 更新 README 为新安装、运行、平台支持和故障排除说明。

## 5. 开发工作包与并行分工

主代理职责：维护架构和验收边界、分解任务、避免共享文件冲突、审查子代理提交的变更、解决接口冲突、更新计划与风险状态。子代理职责：只修改被分配的模块，提交清楚的文件清单、行为说明和未执行的验证项；不得自称已验证未运行的功能。

### 已分派的启动工作

| 工作包 | 执行者 | 范围/输出 | 依赖与边界 | 状态 |
|---|---|---|---|---|
| A. Avalonia App 脚手架 | 子代理 `avalonia_scaffold` | `MonitorControl.sln` 与 `src/MonitorControl.App/` 的最小 Avalonia UI 壳、导航占位 | 只负责 App 和 solution；不做硬件访问 | 已完成；解决方案构建通过 |
| B. Core 契约 | 子代理 `core_contracts` | `src/MonitorControl.Core/` 的显示器、VCP、可选平台能力、进度/结果及预设模型/接口 | 未修改 App/solution | 已完成；构建与契约检查通过 |
| C. Core 契约稳定与试用协调器 | 子代理 `core_contracts` | Typed 后端错误、能力来源、唯一 Profile VCP 值、刷新率试用事务和协调器 | 仅改 Core | 已完成；构建与契约检查通过 |

两项完成后主代理检查了命名/依赖边界，并将 Core 项目加入 solution、给 App 添加 Core 项目引用。之后已完成解决方案构建和 C# Core 契约检查，详见“当前验证记录”。

### 后续工作包建议

| 顺序 | 工作包 | 推荐拆分方式 |
|---|---|---|
| C | Windows DDC/CI adapter | 单独子代理负责 Windows 项目；先冻结 Core 契约再开始，避免与 UI 改动冲突。 |
| D | 基础控制 ViewModels 与页面 | 子代理负责控制页 VM 和视图，另一个子代理可独立负责共用状态/组件，文件归属先约定。 |
| E | 预设与 JSON 迁移 | 子代理负责配置服务/DTO/迁移器；不同时改 App 页面。 |
| F | Windows 显示配置与自动化 | 刷新率按当前 P1.5 优先实现；HDR 与前台应用监控分别拆分 adapter 工作包，依赖 P1。 |
| G | VCP 识别与报告 | Core 算法/报告格式和 Avalonia 视图分开；测试流程的恢复安全由主代理重点审查。 |
| H | Linux DDC/CI 技术 spike | 子代理提交可复现的依赖/权限/设备发现评估和最小 adapter；先限目标发行版，不并行承诺全桌面支持。 |
| I | Linux 桌面功能 | 按桌面能力拆分托盘/启动/焦点/显示模式；每项说明协议限制和实机环境。 |
| J | 发布与性能测量 | 单独工作包测 Windows/Linux 包体、空闲内存、后台内存及冷启动；不以估算替代结果。 |

### 当前并行实施（P1）

| 工作包 | 执行者 | 文件范围 | 验收重点 | 状态 |
|---|---|---|---|---|
| W1. Windows DXVA2 DDC/CI | 子代理 `windows_ddcci` + 主代理集成 | 新建 `src/MonitorControl.Platform.Windows/`；已加入 solution 和 App project reference | 发现显示器、解析声明 VCP、读取/写入、typed errors、句柄安全释放、同设备操作串行 | 已完成；构建、显示器发现和能力读取通过；硬件写入待验证 |
| W2. 控制页 | 子代理 `control_page` + 主代理集成 | `MainWindow` XAML/code-behind、`ViewModels/`、App composition | 按能力显示基础控件、异步扫描/读写、空/加载/错误状态 | 已完成；构建通过，Windows UI 实际启动验证通过 |

两项已返回。主代理审查跨项目 API 与启动组合后，解决方案构建和 5 项 Core 契约检查均通过；Windows UI 已启动并读到当前 Generic PnP Monitor 的能力，硬件写入和 Linux 验证仍未执行。

每个后续代码工作包开工前，主代理在子代理任务中明确允许改动路径、接口版本、禁止改动路径、验收条件和是否允许构建/测试。并行代理不得同时修改同一 XAML、项目文件或 solution 文件。

## 6. 建议顺序与依赖

```text
P0 App/Core 壳与契约
             ↓
P1 Windows DDC/CI + 控制页 ──────────────┐
             ↓                           │
P2 配置/预设/托盘                       │ 可并行做 Linux 技术 spike（只调研/隔离实现）
             ↓                           │
P3 HDR/自动切换                         │
             ↓                           │
P4 OSD 识别/报告                        │
             └─────────────┬─────────────┘
                           ↓
P5 Linux MVP 与明确支持矩阵
                           ↓
P6 发布、性能与旧实现退役
```

不建议一开始并行迁移所有 UI 页面；Core 契约和控制读写闭环稳定后，再按页面/服务拆分，可以减少重写。

## 7. 验收与完成定义

一个阶段只有满足以下各项才标记完成：

1. 代码位于约定项目，平台依赖没有渗入 Core 或 Avalonia ViewModel。
2. 对应功能与旧版行为/`UI-DESIGN.md` 需求一致；差异和降级明确记录。
3. 错误、断连、设备不支持和恢复失败都有可理解的用户反馈。
4. 执行了用户要求或工作包明确授权的验证，并如实记录环境、命令和结果；未执行则标注待验证。
5. 涉及设备写入、刷新率、自动恢复的功能有硬件风险检查；对应平台实机验证完成前不得标记生产就绪。
6. 文档、配置 schema 和平台支持说明与代码相符。

## 8. 风险与应对

| 风险 | 影响 | 应对 |
|---|---|---|
| Linux 显示栈/权限差异 | 某些环境无法发现或访问 DDC/CI | 先限定验证矩阵；依赖检测和权限诊断清楚；显示能力由 adapter 声明。 |
| P/Invoke 与物理监视器生命周期 | 句柄泄漏、失效或误写 | RAII/`SafeHandle` 封装；串行访问；显示模式变化后重获句柄；集中审查释放路径。 |
| 恢复操作中应用退出/断连 | 显示器设置留在测试状态 | VCP 测试和刷新率操作使用不可被普通取消打断的恢复段；退出流程等待安全恢复或明确报告。 |
| 旧配置与报告格式演进 | 用户配置丢失 | schema version、备份原文件、旧格式 fixture/转换审查；不静默覆盖。 |
| 自动切换平台不可移植 | 功能体验不一致 | Core 规则引擎与前台应用源分开；按环境能力提供，不伪装全平台支持。 |
| 误把编译成功当兼容 | Linux/硬件问题晚发现 | 分开记录编译、单测、平台运行、实机 DDC/CI 验证四类结果。 |
| 框架/包版本漂移 | 构建不可复现 | 固定包版本、提交 NuGet 配置/lock 策略，CI 采用明确 SDK。 |

## 9. 当前进度记录

| 项目 | 状态 | 备注 |
|---|---|---|
| C# + Avalonia 方向 | 已决定 | 用户选择。 |
| UI 页面规格 | 已有初稿 | 参照 `UI-DESIGN.md`，迁移时根据实际平台能力微调。 |
| 新 `AGENTS.md` 与本计划 | 本次建立 | 记录新的项目指南和迁移步骤。 |
| 根目录 README | 已更新 | 描述 C# 迁移状态、结构、验证命令和当前平台限制。 |
| Avalonia App scaffold | 已完成，构建通过 | 主窗口含显示器选择、侧边导航、控制页空状态和状态栏；导航/扫描目前是占位。 |
| Core contracts | 已完成，构建与契约检查通过 | 已有 monitor backend、平台显示设置和 operation progress contracts，以及 monitor/VCP/profile DTO。 |
| App → Core 引用整合 | 已完成 | Core 已登记进 solution，App csproj 已增加项目引用；完整解决方案构建通过。 |
| Core 契约审查与稳定 | 已完成，构建与契约检查通过 | Core DTO/接口与刷新率试用协调器已实现。 |
| Windows 分辨率与刷新率 | 已实现，待硬件切换验证 | 两项独立选择/应用、模式变更类型校验、15 秒试用、确认/回滚与退出保护已接入；当前机器枚举通过，尚未实际切换显示模式。 |
| Core 试用协调器 | 已完成，契约检查通过 | 期限任务独立于窗口，确认/取消/超时串行处理，恢复失败可观察和重试；正常异步退出时尝试恢复未确认试用。 |
| Windows DDC/CI adapter | 已实现，构建通过，待实机验证 | DXVA2 发现/能力/读写初版已加入 solution；物理显示器句柄按操作重获并以 SafeHandle 释放，同设备访问串行。 |
| 显示器型号识别与编号/识别浮层 | 已实现代码，待 Windows 实机验证 | Windows 后端保持原有 DXVA2 物理显示器枚举与 `MonitorId` 生成不变，先用 `QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS)` 把 GDI 源名映射到目标名，读取 `monitorFriendlyDeviceName` 与设备路径中的厂商/产品代码；当该名称为空或 `Generic PnP Monitor` 等占位符时，按目标设备实例路径读取 `HKLM\SYSTEM\CurrentControlSet\Enum\DISPLAY\…\Device Parameters\EDID`，用纯函数 `MonitorEdid` 解析 `0xFC` 名称描述符与厂商/产品代码（校验 EDID 头部、版本、描述符长度与可打印 ASCII），解析失败或注册表不可读时保持无型号并回退 DXVA2 描述，显示器发现不会失败，也不输出序列号。Core 新增 `MonitorPlacement`/`NumberedMonitor`、纯函数 `MonitorNumbering`（先左后右、再从上到下，位置全相同时用显示名、物理序号兜底；编号只存在于本次发现，不持久化）与 `MonitorModelName`（占位符判定）。App 选择器标签为本地化“显示器 N · 型号”（英文 `Display N · …`、西语 `Pantalla N · …`、日语 `ディスプレイ N · …`、繁中 `顯示器 N · …`），无真实型号时才回退描述；型号优先级为“已有真实 Windows/EDID 型号 → DDC 能力字符串 `model(...)`（复用 `LoadMonitorDataAsync` 已读到的 `RawCapabilities`，纯函数 `MonitorCapabilityModel` 解析，支持可选 `Model:` 标签、忽略空白、拒绝空值/占位符/超长/嵌套括号，不额外发起 DDC/CI 事务）→ 描述兜底”，`Generic PnP Monitor`/`PnP Monitor` 不会覆盖 DDC 型号；补齐型号时只替换选择器中的描述符（`MonitorId`、选中项、配置身份不变，不触发重复加载或递归能力读取）；`识别显示器` 用同一份编号映射在每个屏幕上显示无边框、置顶、5 秒自动关闭的临时 Avalonia 窗口，主窗口关闭时清理；镜像输出共享同一逻辑桌面区域，浮层在该区域只画一次。已加入 EDID/能力字符串/编号/占位符回退的硬件无关检查（本次未运行）。 |
| Avalonia 控制页 | 已实现，增量构建通过 | 基础 DDC/CI 控件接入 ViewModel；亮度/对比度行隐藏重复数值并使用剩余宽度；App 按平台选择 Windows adapter 或明确显示未实现平台错误；设备能力读取通过，硬件写入尚未验证。控制页单向数据流重构已完成（`RefreshControlPageState` 单一重建入口、滑块/离散/模式选择草稿与读回采用分离、派生通知收敛，见 `docs/control-page-unidirectional-data-flow.md`；worktree `control-unidirectional`，硬件写入仍待 Windows 实机验证）。 |
| P2 预设管理 | 已实现，增量构建通过 | “预设与自动化”独立面板支持保存已确认 VCP 值、逐项读回验证应用和删除；存于用户数据目录版本化 JSON。刷新率已加入预设；HDR 在平台后端声明读写能力时按能力加入预设（写入即时生效，不设预设级回滚），并计入 SettingCount。 |
| P2 窗口状态 | 已实现，增量构建通过 | 启动恢复并在关闭时保存窗口尺寸、位置及最后打开面板；托盘、关闭到托盘和登录启动仍待实现。 |
| 外观主题设置 | 已实现，增量构建通过 | 设置页可切换跟随系统、浅色和深色主题，并选浅蓝/浅绿/浅橘/黑色强调色；均保存在 `%LOCALAPPDATA%\MonitorControl\appearance-settings.json`，旧版仅保存主题模式的文件仍可读取。 |
| P2 系统托盘 | 已实现，Windows 增量构建通过 | Avalonia TrayIcon 提供打开/退出；托盘初始化成功后关闭窗口隐藏到托盘，退出继续经过未确认显示模式恢复流程。Linux 托盘依赖桌面环境支持，尚未实机验证。 |
| P2 登录启动 | 已实现，待增量构建验证 | Windows 设置页通过当前用户 Run 项启用/关闭，无需管理员权限；Linux 明确显示不支持。 |
| 设置页自动变暗开关与“悬停说明控件” | 已实现 UI、持久化与运行时接线（仲裁输出覆盖网关），待 Windows 实机验证 | 设置页新增全局“自动变暗”开关（默认关闭），标题右侧紧跟一个“问号在圆圈内”的小型帮助图标（间距约 4 DIP）：新增可复用控件 `Controls/HoverHelp`（悬停说明控件）本身即该图标，只有鼠标悬停图标或键盘聚焦图标才弹出说明（悬停标题/开关不触发，`Esc` 关闭），同时写入 `AutomationProperties.HelpText`/`Name`；弹层内边距四边 3 DIP，卡片内只保留状态行、不常驻说明文字。悬浮窗生命周期交给 Avalonia 原生 `ToolTip`/`ToolTipService`（悬停延迟、指针离开、焦点变化、`Esc`），不再用手动 `Flyout` + 指针命中判断——后者会因弹层打开瞬间 owner 收到“合成”`PointerExited`、而指针又不在偏移弹层上，形成“关闭→重开”的周期闪烁，加延迟只改变周期。图标与弹层颜色取 Arc token（`Surface`/`BorderSubtle`/`TextSecondary`/`SurfaceRaised`），随浅深色主题适配；token 在 `AttachedToVisualTree` 时绑定，避免启动期取不到 Arc 资源。开关 `OneWay` 绑定 `AutoDimSettings.Enabled`，经 `AutoDimSettingsStore` 读写 `auto-dim-settings.json`；保存失败时开关保持上一个值并显示本地化状态（`AutoDimSettingsSaveException` 语义不变），文案走 5 个语言包。Windows 组合已具备 `WindowsPointerMonitor`（指针 + 缓存布局）与布局 provider，但仓库中不存在 `IBrightnessOutputOverrideGateway` 的实现或来源仲裁协调器（只有接口与测试 fake），网关已由 `BrightnessOutputOverrideGateway` 实现（候选路径走协调器 `OutputOverride`，无候选时快照恢复），App 组合已构造 `WindowsPointerMonitor` 与 `AutoDimPolicyService` 并置 `AutoDimAvailability.Available`；卡片另有变暗亮度/空闲超时编辑器（经策略服务校验后持久化）。Linux 显示平台不支持。硬件行为仍待 Windows 实机验证。控件用法与约定已写入 `UI-DESIGN.md`（§8、§11、§13）。 |
| P3 Windows HDR | 已实现，用户已验证切换生效 | 通过活动 DisplayConfig 路径和 HDR 专用状态接口查询/切换，写入后读回并记录诊断日志；旧版 Advanced Color/WCG 状态不再冒充 HDR。 |
| P3 Windows 应用自动切换 | 已实现首版，待 Windows 实机验证 | 已安装程序搜索选择、添加规则时使用上一个前台程序、逐程序规则、未命中默认预设、预设删除联动和版本化用户存储；自动切换开关状态跨启动恢复。自动应用逐项验证并跳过输入源 VCP 0x60；Linux 不支持。 |
| P3.5 Windows ICC/GPU 色彩 | RGB SDR VCGT 控件、临时 Gamma Ramp 预览、确认文件名后生成独立 profile、应用/读回/失败恢复及逐项删除入口已实现；单显示器 RGB 可见效果已由用户确认 | Gamma Ramp 预览受驱动限制；HDR/MHC2、多显示器、删除行为及预设/自动化联动仍待实机验证。 |
| RGB 预设与自动化联动 | 已实现代码路径，待增量构建和 Windows 实机验证 | 预设可存已应用 RGB 参数；手动和自动应用共用流程；按显示器身份与 VCGT/HDR 能力限制应用。旧 JSON 预设缺少该可选字段时兼容为无 RGB。 |
| 预设/自动化按显示器隔离 | 已实现（worktree `fix/profile-monitor-isolation`），构建与契约检查通过，待 Windows 双显示器实机验证 | 身份只用 `MonitorId` 槽位字符串（与曲线/仲裁/自动调光同一键，不改其构造故零影响）：统一谓词 `ProfileMonitorMatching` 收口五类字段门控（含此前无门控的 VCP），预设列表按选中显示器过滤；规则与默认预设按槽位作用域（规则文件 schema 5 兼容 v1–v4 并在首次升级备份旧文件；预设保持 schema 1），前台事件经 `AutomationTargetResolver` 按预设归属槽位解析目标、只撤销未命中的显示器。接受的语义：面板换槽后预设不再匹配、同槽位换面板继承该槽位预设（与曲线现行语义一致）。契约检查通过（含归属谓词/解析器/存储迁移检查）；双显示器手工回归清单见计划文件 Verification，尚未实机执行。 |
| 每日亮度/对比度/色温曲线 | 已实现代码，App 增量构建通过（0 错误，仅 NU1900 离线警告），待 Windows 实机验证 | 左侧独立“曲线”导航与页面（上亮度、中对比度、下色温，各独立开关；每张卡片左侧为时间/数值坐标轴图表、右侧为该曲线的锚点列表：每行显示锚点本地时间与设备实际值，行尾为 22 DIP 紧凑删除图标按钮，行高约 40 DIP 且行间留有间距，空列表显示简洁占位）。曲线形状：`CurveEvaluator.Sample` 采用每天循环的形状保持三次插值（周期 PCHIP / Fritsch–Carlson），经过每个锚点原值、跨午夜切线连续、局部极值处切线为 0，因此不过冲到端点值之外；采样前把落在第一个锚点之前的时间抬升到“前一天最后一个锚点绕回”的那一段，因此曲线在左右边缘与 24:00 都连续、没有水平外延的平台段和边缘折角；图表与调度器共用该函数，写硬件前仍由 `ToWritable` 吸附（色温只写设备上报离散选项，亮度与对比度只写设备范围内整数）。色温等离散通道的 y 轴不再显示“最小/中点/最大”的中间值，而是把设备真实上报的每个选项按真实 VCP 值换算的 y 位置画短刻度并标注可读值（选项多时等距抽稀、最多约 5 个且尽量保留最高的那个可读选项）；连续通道（亮度、对比度）仍显示最大/中点/最小三刻度。读不出真实色温的选项（厂商自定值如 0x0B，或只给出“暖色/用户预设”这类描述）在 y 轴上整个去掉刻度与标签，不写替代文字；整组都读不出时该图 y 轴不显示横向网格与标签。拖动锚点时锚点旁显示半透明坐标提示窗（HH:mm + 设备值，使用量化后的锚点值而非弹簧中间位置），贴边时翻转或夹在绘图区内、不裁切不遮锚点，释放/捕获丢失即消失。列表行与图上锚点共用 `CurveChartViewModel.SelectedPointIndex`（-1 为未选中），选中行使用专属柔和选中样式（`AccentSubtle` 底色 + 常规前景，不沿用全局深色 `AccentStrong`），图上锚点光晕高亮，锚点移动后行内时间与数值立即更新，增删/排序/删除选中点或删除选中点之前的项后选择不漂移。能力策略：`CurveCapabilityMapper` 用 `CurveDeviceRange.HasCapabilityData` 区分“显示器明确不提供该控件”与“DDC/CI 能力列表读取失败（能力未知）”；曲线与锚点始终绘制（能力未知时按已保存锚点自身的数值范围显示），删除只改本地曲线设置因而始终可用，新增/拖动仍要求已知可写范围，未知时开关仍可切换但调度器不写入（`CurveTarget.CanWrite` 仍为 false）。色温标签：`CurveDisplayLabels` 作为唯一 formatter（y 轴/列表/拖动提示/调度状态共用），优先用显示器能力字符串的描述，其次 Kelvin 映射（0x04/0x05/0x06/0x08；0x0B 是显示器自定值而非标准色温码，故不设 Kelvin 标签），未知厂商码显示“自定义色温 0xNN”，只改文字不改 VCP 值、能力列表、持久化与写入值。y 轴额外用 `IsKelvinReading` 判断某项是否真能读成色温（标签中出现“数字 + K”），读不出的选项直接不画刻度和标签，避免把厂商码包装成温度。交互：短点击空白处新增锚点；空白处水平拖动（水平主导且超过约 6 DIP）平移时间窗并夹在 0–1440−span，不平移既有锚点也不新增锚点；明显竖直拖动取消新增；按在锚点上只选择（可编辑时拖动）；滚轮缩放；中键/右键平移；图上竖线标出当前时刻（按该曲线所在时区换算：自动曲线用配方时区，手动曲线用本机本地时间；每秒检查、整分钟变化才重绘，时区名无法识别时退回本机本地时间）；拖拽带弹性视觉吸附但调度值不随动画漂移；启用时用项目主题色高亮；关闭开关仍可编辑。按本地每日时钟循环采样，仅在目标值变化时通过现有每显示器串行门限写入 VCP 0x10/0x12/0x14。曲线按显示器持久化（版本化 JSON、原子写入、坏文件回退），调度器随应用生命周期启停，窗口隐藏到托盘后继续工作，进程退出停止。Windows DDC/CI；Linux 无 DDC/CI 后端，不支持也不声称支持。 |
| 曲线页状态树（UDF）与按显示器保存 | 已实现代码并新增 Core 契约检查，待增量构建与 Windows 实机验证 | 曲线页改为单一权威状态：`CurveMonitorState` + 纯归约 `CurveStateReducer`（Core，不依赖 Avalonia），副作用集中在 `CurveEffectRunner`；页面状态按 `MonitorId` 缓存并带单调 `Generation`，动作与迟到的加载/保存结果都要校验身份与 Generation；保存改为每显示器一条串行队列（防抖与 Flush 共用），旧写入不可能覆盖新版本写入。修复切换显示器时曲线页状态与“自动曲线”开关不同步（开关停在上一台、页面出现“未加载”中间态）的问题：载入哪一台就从该台的状态恢复开关、勾选、图表与草稿，切换前先落盘当前台。保存失败保留内存态、`Dirty` 与调度快照，仅该台提示失败并可重试；加载失败/文档不可用只暂停该台任务。持久化仍是 schema 6、按显示器身份分文件，无格式迁移；曲线页状态与纯归约的契约见 `docs/core-contracts.md`。硬件无关验证为 `tests/MonitorControl.Core.Tests` 的 `CurvePageReduceTests`（状态转移、切换隔离、持久化等价、淘汰重插、派生属性、加载合并、保存失败与串行写入、Flush 失败可重试）；未做真机/ Linux 验证。 |
| 自动亮度/对比度/色温曲线（按位置生成） | 已实现代码，App 增量构建通过（0 错误，仅 NU1900 离线警告），待 Windows 实机验证 | 新增“自动曲线”卡片（自动开关、经纬度、IANA 时区、白天/夜间亮度百分比与色温 Kelvin、日出/日落过渡分钟数、摘要/状态/校验文本）。太阳位置：`SolarCalculator`（Core，无第三方依赖）按 NOAA 算法计算当地太阳正午、日出、日落、民用晨光/昏影（90.833°/96°），结果直接换算为当地钟表分钟数，因此 23/25 小时的夏令时日本身正确；太阳正午用小时级前推搜索并跳过夏令时无效时刻，极昼/极夜分别报告 `PolarDay`/`PolarNight`。生成：`CurveAutoBuilder` 把配方 + `SolarDay` 展开成普通锚点（`00:00` 为夜间值，日出/日落两侧按过渡窗口取点，相邻锚点最小间隔 5 分钟），再由既有 PCHIP 采样与 `ToWritable` 量化路径生效——调度器、持久化与写入逻辑完全不变。退化路径：极昼 → 全天白天值；极夜/无日出日落 → 全天夜间值；过渡窗口重叠 → 正午对称三点；色温档位无法反查 Kelvin → 色温曲线标记 `ColorTemperatureUnavailable` 并跳过（亮度不受影响）。色温反查复用 `CurveDisplayLabels.TryParseKelvin`/`TryGetKelvin`，只接受可读成 Kelvin 的真实档位，未知厂商码（如 0x0B）一律拒绝。手动编辑语义（按用户要求）：自动模式下仍可拖动/删除/新增锚点，但修改进入草稿（`CurveChartViewModel.IsDirty` + 草稿基线），曲线页顶部浮出半透明草稿浮层（不参与布局，页面不会跳动）并提供“保存为手动曲线 / 取消”，图表内 Ctrl+S / Esc 等价；保存 → 曲线转为 `CurveSource.Manual`、该通道取消勾选、生成日期清空，防止次日重算覆盖用户形状；取消 → 恢复草稿基线、自动曲线原样保留。重算时机：启用自动模式、点击“按位置重新生成”、配方变更（700 ms 防抖）、加载显示器时生成日期与配方时区当天不一致、以及 5 分钟 UI 线程 `DispatcherTimer`（跨午夜/改时区/唤醒）；重算只在 UI 线程更新本地曲线与调度快照，不写硬件，且存在未保存草稿时跳过。持久化迁移：`CurveSettingsStore` schema 1 → 2，新增 `auto` 配方与 `source`/`autoGeneratedDate`（`JsonStringEnumConverter` 使 `CurveSource` 往返）；schema 1 旧文件按“无自动配方的手动曲线”读取并原样升版写回，不丢失既有锚点。位置来源：Windows 定位需要把 TFM 切到 `net10.0-windows10.0.x`（影响整个 App），本期不做，改由用户手工填写经纬度与时区；后续只替换位置来源，配方/生成/调度不变。Linux 无 DDC/CI 后端，不支持也不声称支持。修复轮次（代码审查后）：调度器与“日期是否变化”判定都按 `CurveSource` 逐条选择时基——手动曲线始终按本机时区求值、自动曲线才用配方时区，改配方时区不再整体平移手绘曲线；曲线 JSON 读取失败时清空两条曲线并暂停调度、给出“读取曲线设置失败”而不是带着半初始化状态继续写硬件；过渡时长下限统一为 5 分钟（输入框与生成器共用 `MinBlendMinutes`，`Build` 的非法参数 catch 收窄为 `ArgumentException`/`FormatException`/`OverflowException`）；拖动锚点不足 0.5 分钟间距时拒绝，点击已有锚点改为选中；调度状态只在结果变化时推送；`Dispose` 释放草稿防抖定时器并解绑曲线事件；`SolarCalculator.FillGaps` 的缺口回填从逐点前后搜索改为两次线性扫描（等距结果不变）。严重/高危修复轮次（第二次代码审查）：曲线 JSON 读取拆成 `Missing`/`Loaded`/`Failed` 三种结果——首次使用按当前数值创建并写盘，能解析（含 schema 1/2 兼容）按保存值加载，不可用（空/格式错误/schema 未知/身份不符/占用无权限）保留原文件、另存 `*.corrupt-<UTC>.json` 副本并按当前数值显示，且**永不覆盖**该文件（保存前重新解析磁盘文档，解析失败即拒绝保存）；用户提示不回显异常原文；曲线文档升到 schema 3 并新增 `AutoEnabled`，把“自动开关”与“锚点是否由自动生成（`CurveSource.AutoSolar`）”分开持久化，重启后开关保持原状，旧文档按 `AutoEnabled=false` 读取；显式生成写不出任何曲线时静默关闭自动开关并说明原因（后台跨天重算保持开关等待重试）；`CurveEvaluator.Normalize` 超限裁剪改为确定性算法——首尾锚点永不删除、按线性插值误差从小到大移除内部锚点（并列取更早时刻），不再依赖插入顺序，结果稳定可复现；锚点达到 256 上限时拒绝新增并提示，不再静默丢弃已有锚点；曲线写入改为先在 UI 线程取目标显示器/控件、拿到门限后再校验一次当前选择并复制目标值，避免在持有每显示器门限时 `Dispatcher` 同步等待 UI 线程造成与控制页写入互相死锁，也不再跨线程读取 `SelectedMonitor` 绑定列表。曲线文件不可用时新增唯一恢复入口：`CanResetCurveFile` 控制一张折叠卡片与 `ResetCurveFileCommand`，经确认对话框调用 `ICurveSettingsStore.ReplaceUnusableAsync`（先另存 `*.corrupt-<UTC>.json` 副本，成功后才写新文档；副本写不成则整体拒绝、原文件不变），普通 `SaveAsync` 仍永不覆盖不可解析文档，成功后重发快照并撤下入口。双通道双槽轮次（schema 4）：自动曲线卡片新增“亮度”“色温”两个勾选框（`arc:Checkbox`），“按位置重新生成”改名为“重新生成”，主开关关闭时卡片内所有可交互元素禁用（主开关自身在存在草稿时禁用）；手动曲线与自动曲线按通道分开存储（`CurveAutoSlot` = 勾选状态 + 曲线，`null` 表示从未生成），生效曲线 = 主开关打开且勾选 ? 自动 : 手动，持久化与调度快照只读槽位、不再从图表 `Capture()`；勾选变化只重算被勾选通道并刷新对应图表；保存草稿只写有草稿通道的手动曲线并取消该通道勾选，主开关与另一通道保持不变；每个通道的“启用”开关只属于手动槽、与自动模式无关（生效曲线一律取手动槽的 `IsEnabled`），自动曲线的开关与勾选都不会重新启用用户已关闭的通道；schema 3 及更早文件首次加载时用当天自动曲线填充两个槽位并按 schema 4 写回（旧文件没有独立的手动曲线，此前已被自动生成覆盖的手动形状无法恢复）。通道集合已改为数据驱动：每个通道在 `CurveChannels` 描述器表里占一行（标题、VCP 码、连续/离散、配方范围与白天/夜间默认值、设备值换算、能力映射、`UnavailableWarning`），页面卡片、自动配方、持久化、调度与状态文本全部遍历该表；持久化 schema 升到 5，除两个历史通道仍用各自的 JSON 字段外，其余通道统一放进 `Channels` 字典（键为通道名），因此新增第三个通道（例如对比度）不需要改 XAML、存储层或任何 `kind == …` 分支；对比度通道（VCP 0x12、连续百分比、位于亮度与色温之间）已按此路径加入。本轮 UI 变更：自动曲线卡片顶部常驻标题、说明与“启用”开关（存在未保存草稿时禁用），其余参数收进默认折叠的“自动曲线参数”折叠面板（`arc:Accordion`），展开后行序固定为 7 行（通道勾选框 + “重新生成”、时区、纬度/经度、白天/夜间亮度、白天/夜间对比度、白天/夜间色温、早晨/傍晚过渡分钟），生成摘要与状态/校验/位置合理性文本固定在面板下方；面板内输入框等宽（180 DIP）并左对齐、标签列固定 140 DIP、列间距 20 DIP，因此各列左边缘对齐；色温白天/夜间值在显示器 `0x14` 上报离散档位且档位能读成真实 Kelvin 时改为下拉选择实际档位，档位缺失、读不出 Kelvin 或通道连续时回退为文本输入框。自动/手动来源模式是每台显示器自己的设置：权威值在该显示器曲线文档的 `AutoEnabled`（schema 6），载入哪一台就恢复哪一台，切换只改当前显示器的文档/运行时，其他显示器的任务保持各自模式；没有选中显示器时开关关闭且禁用。schema 1–5 旧文档读取时模式一律迁移为 false（不继承旧的全局开关），锚点、配方与勾选保留并写回 schema 6，新显示器默认 false。应用级后台调度与来源模式正交：全部已发现显示器都是持续后台任务，启动/重新扫描后按 `MonitorId` 建立运行时（文档 + 能力范围 + generation），调度器每 tick 遍历全部快照，写入按快照 `MonitorId` + 通道 VCP 码定位并通过每显示器锁，不依赖 `SelectedMonitor` 或绑定控件；文档不可用/能力未知的任务安全暂停，快照到达后恢复；重新扫描只移除已消失的显示器并推进 generation，在途写入在门限后校验失败即跳过。 |
| VCP 快照缓存与后台预取 | 已实现代码，待增量构建与 Windows 实机验证 | Windows 后端按 `MonitorId` 缓存成功且非空的能力响应（含 `RawCapabilities`，仅在发现流程成功替换路由表后清空，空响应不缓存，读取跨越扫描（route epoch 变化）时也不写回）；App 另存完整 VCP 快照（能力 + 初始 VCP 码的值，单调时钟 5 秒 TTL，部分/失败读取不缓存）。选中显示器时优先用未过期快照重建控件、跳过能力与 VCP 硬件读取；其余已发现显示器在后台逐个预取，按显示器分别加锁（同一显示器读写串行、不同显示器互不阻塞；前台选择/扫描期间不发起新请求），不更新绑定控件与状态。手动写入、自动应用预设、曲线调度写入前均作废对应快照；重新扫描在开始时清空全部快照，并在发现成功替换路由之后、加载该次扫描自己的选中显示器之前再次清空以推进 generation（失败扫描保留已有列表，不做第二次清空）；读取期间被作废的提交按 generation 拒绝，过期清理只删除同一实例。外部 OSD 改动最多 5 秒后可见。未运行构建/测试，未做实机验证。 |
| 设置来源优先级仲裁 | 已实现，增量构建通过（0 错误，2 个 NU1900 离线警告），待 Windows 实机验证 | Core 新增 `SettingKey`/`SettingId`/`SettingValue`（含 `OutputOverride`、`ResolvedSetting`）/`SettingSource`/`SettingPriority`/`SettingArbitrator`/`SettingCoordinator` 与 `ISettingWriter`/`ISettingWriteDispatcher`/`SettingWriteDispatcher`：只有前台应用自动化（rank 1）与曲线（rank 2）参与仲裁，rank 0 为“不活动显示器变暗”（输出覆盖实现随自动变暗合并落地，见上行）；比较只在仲裁器内完成（纯函数、无 I/O、无锁），调用方不传优先级数字，未用责任链。每个 `(MonitorId, SettingId)` 独立信号量串行化，锁顺序为 显示器门 → 协调器键锁 → 设备 I/O，协调器从不取显示器门。VCP/HDR/RGB 增益/ICC/显示模式统一为类型化写入器，全部硬件写入只经协调器；显示模式仍走 15 秒试用/确认/回滚，且刻意不持显示器门（由 `_displayModeApplyGate` 串行），`ApplyProfileDisplayModeAsync` 已删除、只保留一份试用实现。手动控件与显式应用预设改为 `SubmitManualAsync` 一次性直接写入，不创建 `SettingSource.Manual` 候选；写入后无论结果如何都移除该键的 `_applied`，下一次自动刷新不会因“目标相同”被跳过。预设自动应用改为“整份候选替换”（`ReplaceSourceCandidatesAsync`），切换预设不残留上一份字段；曲线通道移除只影响自己的键；写失败按失败回报，不伪装成功、不静默回退；输出覆盖在胜出之后应用。已加入 21 项仲裁契约检查，随 111 项硬件无关契约检查以 `--no-restore --no-build` 运行通过（0 失败）；精确 `dotnet run --project .\tests\MonitorControl.Core.Tests\MonitorControl.Core.Tests.csproj` 在当前 worktree 仍报 `生成失败。请修复生成错误并重新运行。`（0 错误），未将其视为通过。曲线关闭/暂停/任务失效/显示器换屏时撤销该显示器的 Curve 候选（写入前按候选代次复核，旧曲线写入不会在撤销后重新登记候选或覆盖新值）；来源替换后写入失败会恢复该来源此前已确认的候选值，原先没有候选则撤销新候选。 |
| 多语言界面（简体中文/繁体中文/英文/西班牙语/日语） | 已实现，待增量构建与实机验证 | 语言清单与词条表改为数据驱动：`LanguageCatalog` 提供全部 `LanguagePack`（`Texts` 精确词条 + `Fragments` 词组级回退 + `ListSeparator` 列表分隔符），`LocalizationService` 只解析当前语言包，XAML 与调用点不变。新增一种语言 = `UiLanguage` 枚举成员 + `LanguageCodes` 持久化代码常量 + 一个语言包文件 + 目录注册一行；选择器、持久化与格式化调用点均不需要按语言分支。已移除全部 `== UiLanguage.English ? … : …` 二元分支与 `Localize2` 兼容壳；持久化改用 `zh-Hans`/`zh-Hant`/`en`/`es`/`ja`，并兼容旧枚举名（`Chinese`/`English`/`TraditionalChinese`）与地区变体。 |
| 根目录 Git 忽略规则 | 已完成 | 已忽略 .NET `bin/obj`、IDE 文件|
| 色彩管理页单向数据流（UDF） | 已实现（worktree `refactor/color-page-unidirectional`），增量构建通过，契约检查 264/264，待 Windows 实机验证 | 按设置/预设页轻量模式：快照+选中/草稿/已应用镜像为真存储，单一重建入口 `RefreshColorManagementPageState`，意图 setter + 核心 setter + 写回抑制/epoch；load/inspect/apply/import/restore/delete 全部代次守卫（含提交后复查、`_hasOriginal` 赋值复查、检查捕获含显示器身份、快照与状态文案最终发布、加载期用户选择保留、过期检查恢复默认状态、旧屏预览恢复失败不盖新屏文案），切显示器按 Id 或显示名变化同步重置，检查采纳不再覆盖脏草稿/不再调度预览，弹窗期切屏中止操作。详见 `docs/color-page-unidirectional-data-flow.md`。硬件手工清单（拖动预览→应用→恢复、HDR 门控、双屏 A→B→A、带待定预览退出）未执行。 |
| 色彩文件显示器隔离 | 已实现（worktree `feat/color-monitor-isolation`，基于色彩页 UDF 分支），增量构建通过，契约检查 301/301，待 Windows 实机验证 | 服务接口改传 `DisplayColorTarget` 并按稳定键校验目标（目标侧 join 支持克隆拓扑，枚举残缺时唯一候选回退）；备份库 v2 按 `MonitorId.Value` 键控（旧按显示名文件不迁移、明确弃置；损坏抛错拒绝覆盖）；生成文件名与 `mcRG` v2 嵌入同一身份哈希（旧 v1 不采纳增益，仅当前活动基底与删除清理两处legacy例外）；应用/导入/删除/基底/采纳/预设捕获溯源门（fail-closed）；双胞胎与槽位回退沿既有语义。「恢复原配置」功能经复审后整体删除，备份仅保留基底选择与删除保护。详见 `docs/color-monitor-isolation.md`。Windows 双屏实机清单未执行。 |
| RGB 基底文件下拉（显式基底） | 已实现（同上 worktree），增量构建通过，契约检查 301/301（含新增 10 项、移除 2 项旧三层用例；保存命名改为保留原名+重名数字后缀+弹窗默认选扩展名前文本；删除改为仅移除本机私有文件夹副本：不触碰系统 COLOR 目录、不要求 WCS 关联、不受备份保护集限制），待 Windows 实机验证 | 色彩页 RGB 卡片新增基底下拉：候选枚举本机文件夹 + 系统颜色目录全部可作基底档案（`IsUsableBaseCandidate`：`CanAcceptBase` + 本机/无溯源 + 生成命名归属），同名本地优先；选中基底经 `SettingValue` 的 `BaseProfilePath` 透传到平台，三层自动选择已移除：基底必填直接派生（其余门槛不变）；未选禁用手动应用，切屏清空；预设/自动化沿用当前下拉基底，未选或后台目标跳过。 |
| Windows/Linux 后端 | 未开始 | 需契约冻结和后续分派。 |
| .NET 构建 | 已通过 | `$env:AVALONIA_TELEMETRY_OPTOUT = '1'`；`dotnet build .\MonitorControl.sln --no-restore -m:1 -v:minimal`；0 错误，2 个 NU1900 离线警告。 |
| C# Core 契约检查 | 已通过（无 build 运行） | `dotnet run --project .\tests\MonitorControl.Core.Tests\MonitorControl.Core.Tests.csproj --no-restore --no-build`；111/111 检查通过。精确命令 `dotnet run --project .\tests\MonitorControl.Core.Tests\MonitorControl.Core.Tests.csproj` 在当前 worktree 报 `生成失败。请修复生成错误并重新运行。`（0 错误），未通过；该项目是无第三方测试依赖的控制台检查器，不是 `dotnet test` 项目。 |
| Windows 实机验证 | 未执行 | 当前尚未检查物理显示器 P/Invoke 和写入行为。 |

## 10. 待办（后续通过交互方法规避）

- 重扫途中报错时清旧控件的判定目前用控件归属作代理（空控件/部分加载会误判），且失败分支不重建预设页状态；切屏途中报错同理。后续改为显式比较扫描前选中与当前选中，并以交互提示（明确失败状态+重新扫描入口）规避，不再用控件代理推断。
- 无键（遗留形态）自动化规则在档案被删后不被级联清理，与同名双胞胎共存时按名解析到幸存档案——已知限制，见 `KeyOfRule` 注释。
