# C# + Avalonia 跨平台迁移开发计划

## 1. 目标

开发 **C# + Avalonia** 桌面应用，目标平台为 Windows 和 Linux。界面依照 [`UI-DESIGN.md`](UI-DESIGN.md)。用户已明确 `python/` 不属于活动项目，计划后续删除；不得读取、运行、修改或依赖该目录。

首要目标是安全、可维护地覆盖显示器发现、DDC/CI 常用控制、预设和 OSD/VCP 识别。Windows 专属的刷新率、HDR、前台应用自动切换、登录启动等分别通过平台能力接口提供。Linux 支持先明确发行版/桌面/显示会话，再逐项实现，不能把“可编译”当作功能兼容。

## 2. 项目状态与约束

- 仓库已初始化 Git；活动代码全部位于根 `src/`。
- UI 规格位于 `UI-DESIGN.md`。Core 边界审查决策记录在 [`docs/core-contracts.md`](docs/core-contracts.md)。
- 当前开发环境可见 .NET SDK `10.0.403`。目标框架计划使用 `net10.0`；Avalonia 和其他 NuGet 包应采用明确版本并提交锁定/可重复还原配置。
- 初始 Avalonia 模板当前固定引用 Avalonia `12.1.4`，目标框架 `net10.0`；进入正式功能开发前需确认模板/包版本策略并保持所有 Avalonia 包版本一致。
- 用户要求将代码工作交由子代理实施、由主代理规划与监控；App/Core 脚手架和契约工作已完成。
- 不使用旧 Python 目录，也不将它纳入验收；目录删除由用户安排。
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
python/                         # 不属于活动项目；用户计划后续删除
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
- 对 Windows DDC/CI 无效命令瞬态错误采用有限延迟读回重试；耗尽后将控制值标记为未知，避免将旧读数显示为当前硬件值。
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
- RGB 流程稳定后再做：亮度/白点高级校准、基于可信测量元数据的 MHC2/HDR 实机兼容验证、多显示器独立 profile 生命周期。预设/自动化联动已实现但仍需实机验证。任何扩展都不得修改用户原 ICC 或跳过原 profile 恢复。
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
- `python/` 目录由用户后续删除；活动开发不依赖其内容。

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
| Avalonia 控制页 | 已实现，增量构建通过 | 基础 DDC/CI 控件接入 ViewModel；亮度/对比度行隐藏重复数值并使用剩余宽度；App 按平台选择 Windows adapter 或明确显示未实现平台错误；设备能力读取通过，硬件写入尚未验证。 |
| P2 预设管理 | 已实现，增量构建通过 | “预设与自动化”独立面板支持保存已确认 VCP 值、逐项读回验证应用和删除；存于用户数据目录版本化 JSON。刷新率已加入预设；HDR 在平台后端声明读写能力时按能力加入预设（写入即时生效，不设预设级回滚），并计入 SettingCount。 |
| P2 窗口状态 | 已实现，增量构建通过 | 启动恢复并在关闭时保存窗口尺寸、位置及最后打开面板；托盘、关闭到托盘和登录启动仍待实现。 |
| 外观主题设置 | 已实现，增量构建通过 | 设置页可切换跟随系统、浅色和深色主题，并选浅蓝/浅绿/浅橘/黑色强调色；均保存在 `%LOCALAPPDATA%\MonitorControl\appearance-settings.json`，旧版仅保存主题模式的文件仍可读取。 |
| P2 系统托盘 | 已实现，Windows 增量构建通过 | Avalonia TrayIcon 提供打开/退出；托盘初始化成功后关闭窗口隐藏到托盘，退出继续经过未确认显示模式恢复流程。Linux 托盘依赖桌面环境支持，尚未实机验证。 |
| P2 登录启动 | 已实现，待增量构建验证 | Windows 设置页通过当前用户 Run 项启用/关闭，无需管理员权限；Linux 明确显示不支持。 |
| P3 Windows HDR | 已实现，用户已验证切换生效 | 通过活动 DisplayConfig 路径和 HDR 专用状态接口查询/切换，写入后读回并记录诊断日志；旧版 Advanced Color/WCG 状态不再冒充 HDR。 |
| P3 Windows 应用自动切换 | 已实现首版，待 Windows 实机验证 | 已安装程序搜索选择、添加规则时使用上一个前台程序、逐程序规则、未命中默认预设、预设删除联动和版本化用户存储；自动切换开关状态跨启动恢复。自动应用逐项验证并跳过输入源 VCP 0x60；Linux 不支持。 |
| P3.5 Windows ICC/GPU 色彩 | RGB SDR VCGT 控件、临时 Gamma Ramp 预览、确认文件名后生成独立 profile、应用/读回/失败恢复及逐项删除入口已实现；单显示器 RGB 可见效果已由用户确认 | Gamma Ramp 预览受驱动限制；HDR/MHC2、多显示器、删除行为及预设/自动化联动仍待实机验证。 |
| RGB 预设与自动化联动 | 已实现代码路径，待增量构建和 Windows 实机验证 | 预设可存已应用 RGB 参数；手动和自动应用共用流程；按显示器身份与 VCGT/HDR 能力限制应用。旧 JSON 预设缺少该可选字段时兼容为无 RGB。 |
| 根目录 Git 忽略规则 | 已完成 | 已忽略 .NET `bin/obj`、IDE 文件及 Python 缓存/打包产物。 |
| Windows/Linux 后端 | 未开始 | 需契约冻结和后续分派。 |
| .NET 构建 | 已通过 | `dotnet build .\MonitorControl.sln --no-restore -m:1 -v:minimal`，临时设置 `AVALONIA_TELEMETRY_OPTOUT=1`；0 警告、0 错误。 |
| C# Core 契约检查 | 已通过 | `dotnet run --project .\tests\MonitorControl.Core.Tests\MonitorControl.Core.Tests.csproj`；5/5 检查通过。该项目是无第三方测试依赖的控制台检查器，不是 `dotnet test` 项目。 |
| Windows 实机验证 | 未执行 | 当前尚未检查物理显示器 P/Invoke 和写入行为。 |
