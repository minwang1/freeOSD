# freeOSD

[English](README.md)

freeOSD 是一个使用 **C#、.NET 10 和 Avalonia** 开发的桌面显示器控制软件。它通过 DDC/CI 调节显示器设置，并提供 Windows 显示模式、色彩管理和前台应用自动化功能。

## 开发初衷

freeOSD 面向两类需求：中低端显示器缺少实用的厂商控制软件；希望根据当前应用快速切换不同的显示器设置。在“预设与自动化”中保存应用对应的显示器方案。例如，一台同时支持 4K 和 1080p 的显示器，可以保存 1080p 高刷新率的 FPS 方案，以及 4K 低刷新率的桌面方案，再分别绑定应用。启用“自动应用预设中的分辨率和刷新率”后，前台应用切换时即可应用预设中的显示模式。此功能默认关闭；每次模式切换都有 15 秒自动回滚，并在读回目标模式后确认。

![freeOSD 主界面截图](docs/pic/Screenshot-main.png)

## 主要功能

- **显示器控制**：扫描可用显示器，并按设备报告的能力提供亮度、对比度、色彩预设和输入源控制。输入源切换会再次确认。
- **Windows 显示设置**：查询并设置 HDR、分辨率和刷新率。分辨率和刷新率采用独立操作；模式切换进入 15 秒试用，确认后保留，超时则尝试恢复。
- **预设与自动化**：保存和应用显示器预设（包含当前分辨率与刷新率）；可查看和修改已保存的设置项，并启用或禁用单项设置。可按前台程序切换预设，为未匹配规则的程序设置默认预设，并选择是否自动应用预设中的显示模式。自动切换显示模式有 15 秒回滚并验证读回结果；自动应用会跳过输入源。
- **色彩管理**：导入、应用及恢复 ICC/ICM 配置文件；提供 SDR RGB 校准，并通过 VCGT 生成独立的 ICC profile。HDR 开启时不应用 SDR VCGT 校准。
- **每日亮度/对比度/色温曲线**：按本地时钟在一天内自动调节亮度、对比度与色温；锚点之间使用跨午夜连续、不过冲的周期 PCHIP 插值，图表与调度器采样同一个函数。图表上的一条竖线标出“当前时刻”在曲线上的位置，时刻按该曲线自己的时区换算（自动曲线为配方时区，手动曲线为本机时区），跨过夏令时切换也不会错位。调度求值同样按曲线各自的时基逐条选钟，因此修改配方时区只移动自动曲线，手绘曲线不会整体平移；时区无法识别时退回本机时区并记录警告，调度不中断。调度状态只在结果变化时推送，不会每 30 秒把同一句话重复刷新。曲线按显示器分别保存在本地，重启后恢复。曲线文件不可用（空文件、格式错误、schema 未知、属于另一台显示器，或被占用/无权限而读不到）时页面不会中断也不会覆盖它：曲线仍按显示器当前数值显示并给出明确警告，原文件旁另存一份 `*.corrupt-<UTC>.json` 副本，之后每次保存都会被拒绝，直到用户自行处理该文件；首次使用（还没有文件）则按当前数值创建并写盘一次。曲线文件读不懂时不会走进死胡同：该状态存在期间曲线页只多出一张折叠卡片，卡片上有一个“重建曲线文件”按钮，点击后先确认，再把旧文件另存为 corrupt 副本、然后才写入界面上当前的曲线；副本写不成时什么都不动，原文件保持原样。“自动开关是否打开”“勾选了哪些通道参与自动曲线”与“锚点是否由自动生成”分开保存，所以重启后开关与勾选保持原状；手动曲线与自动曲线各存一份、互不覆盖，关掉自动开关就回到手动曲线；显式生成若一条曲线都没写成功，开关会自动关掉并说明原因，而不是停在“已开启”却什么都不控制的状态。通道列表本身是数据而不是界面代码：每个曲线通道是 Core 描述器表里的一行（标题、VCP 码、连续还是离散、配方范围与默认值、设备值换算、能力映射），页面、自动配方、持久化、调度与状态文本都遍历这张表，因此新增一个通道只改一行，不用在十几处 `if` 分支里各补一次。
- **自动亮度/对比度/色温曲线**：开启“自动曲线”后，freeOSD 依据该显示器的纬度、经度、IANA 时区和当天真实的日出日落时间生成勾选的通道曲线——白天更亮更冷、夜间更暗更暖，日出与日落两侧各有可配置的过渡时长。生成的锚点就是普通锚点，量化、采样与调度逻辑完全不变，只是多了来源标记。手动曲线与自动曲线分开保存：主开关打开且勾选了某个通道时，该通道使用自动曲线；主开关关闭或该通道未勾选时，使用它自己的手动曲线，手动曲线不会被自动生成覆盖。卡片上的勾选框逐个控制通道（“亮度”“对比度”“色温”三个），“重新生成”只为被勾选的通道生成，主开关关闭时整张卡片不可交互。自动曲线的其余参数收进一个默认折叠的“自动曲线参数”面板，展开后按固定行序排列（通道勾选框与“重新生成”、时区、纬度/经度、白天/夜间亮度、白天/夜间对比度、白天/夜间色温、早晨/傍晚过渡分钟），面板内输入框等宽并左对齐、标签列固定宽度，因此各列左边缘对齐；色温的白天/夜间值在显示器上报离散档位、且档位能读成真实 Kelvin 时改为下拉选择实际档位，档位缺失或读不出 Kelvin（含连续通道）时仍用文本输入框。自动主开关与这些勾选框都不会改动每条曲线自己的“启用”开关：该开关随手动曲线保存、决定通道是否被写入，因此给一个已关闭的通道勾选自动曲线，它仍然不会被写入。曲线带有“生成日期”（按配方时区计算），日期变化时自动重算；界面上的定时器每 5 分钟检查一次，因此跨过午夜、修改时区或从睡眠唤醒后都会按新的太阳位置重算。自动曲线仍然可以直接拖动修改，但修改不会静默生效：拖动后先成为草稿，页面上方浮出半透明提示浮层（不参与布局，下方内容不会跳动，文案指明是哪条曲线有未保存修改），可“保存为手动曲线”或“取消”（图表内 Ctrl+S / Esc 等价）；保存只处理有草稿的通道——保留当前形状、写入该通道自己的手动曲线，并取消该通道的勾选，此后它走手动曲线、不会被第二天重算覆盖，主开关与其他通道保持不变；取消则丢弃草稿、恢复该通道原本生效的曲线。极昼、极夜、取不到日出日落，或显示器的色温档位无法换算成真实 Kelvin 时，都会退化为一条常量曲线并给出明确说明，而不是生成半条曲线。过渡时长可填 5…240 分钟（下限与生成器同一个常量，填 0 会被拒绝并提示范围）；手动拖动时也不会把两个锚点挤到相距不足半分钟，在已有锚点附近点击只会选中它而不是叠出一个孪生点。
- **外观与托盘**：支持简体中文/繁体中文/英文/西班牙语/日语、跟随系统/浅色/深色主题、强调色、Windows 登录启动和系统托盘。

DDC/CI 控制需要显示器和连接链路支持，并在显示器 OSD 中启用 DDC/CI。写入显示器控制值会立即生效。ICC profile 安装可能需要管理员权限。硬件能力会因显示器、显卡、驱动和连接方式而异；部分 Windows 硬件操作仍需在目标设备上验证。

监视器切换做了缓存以保持响应速度：每台显示器的能力响应会在本次会话中保留，并在重新扫描替换显示器列表后清空（跨越该次扫描的在途读取不会写回缓存）；读取完选中显示器的控制后，freeOSD 会在后台逐台预取其他已发现显示器的能力字符串与初始 VCP 值，不阻塞当前屏幕。DDC/CI 访问按显示器分别串行，因此一台显示器的后台预取不会拖慢另一台显示器的前台加载。完整 VCP 快照只在 5 秒内复用，选中显示器时据此重建控件而不再读取硬件。应用发起的任何写入（手动控制、预设自动化、每日曲线）与重新扫描都会立即让对应快照失效，因此在显示器自身 OSD 菜单中做的更改最多 5 秒后才会反映到界面。

## 支持平台

- **Windows**：当前主要硬件后端，提供 DDC/CI、HDR、显示模式、ICC/RGB 色彩管理、前台应用监控、托盘和登录启动；具体硬件组合仍需验证。
- **Linux**：应用采用跨平台 UI 和 Core 契约，但 Linux DDC/CI 及桌面集成功能尚未实现。当前不宣称 Linux 硬件功能可用。

## 下载与使用

[Windows builds 工作流](.github/workflows/windows-native-aot.yml)会生成 Windows x64 构建产物。它们是 Actions artifacts，不是 GitHub Releases 页面上的长期发行包；artifact 保留 14 天。进入仓库 **Actions → Windows builds → 对应运行记录 → Artifacts** 下载。

| artifact | 内容 | 运行要求 |
|---|---|---|
| `freeOSD-win-x64-native-aot` | Native AOT 自包含原生程序，不附带 `.pdb` 调试符号 | Windows x64；无需单独安装 .NET Runtime |
| `freeOSD-win-x64-framework-dependent` | 框架依赖发布文件，不附带 `.pdb` 调试符号 | Windows x64；需安装兼容的 .NET 10 Runtime |

下载并解压后运行 `freeOSD.exe`。首次使用时，先在显示器菜单中开启 DDC/CI，再回到 freeOSD 重新扫描显示器。自动切换预设默认关闭，可在“预设与自动化”页面启用。

## 项目结构

```text
.github/workflows/                     Windows x64 Native AOT 与框架依赖发布
assets/                                 应用图标
docs/                                   技术文档、FAQ 和界面截图
src/MonitorControl.App/                 Avalonia 界面、导航、ViewModel 和应用组合
src/MonitorControl.Core/                跨平台模型、服务契约和用例
src/MonitorControl.Platform.Windows/    Windows DDC/CI、显示设置和系统集成
tests/MonitorControl.Core.Tests/        Core 硬件无关检查
MonitorControl.sln                      .NET 解决方案
```

依赖方向为 `App → Core ← Platform adapters`。Core 不依赖 Avalonia 或平台专属 API；平台功能通过 Core 契约提供。更多设计见 [`UI-DESIGN.md`](UI-DESIGN.md)、[`plan.md`](plan.md) 和 [`docs/core-contracts.md`](docs/core-contracts.md)。

## 开发环境与编译

- .NET SDK 10.0.x；当前项目目标框架为 `net10.0`。
- Native AOT 本地发布需要 Windows C++ 编译工具链，例如 Visual Studio 2022 的 **Desktop development with C++** 工作负载。GitHub Actions 使用 Windows 2022 runner。

在仓库根目录使用 PowerShell：

```powershell
$env:AVALONIA_TELEMETRY_OPTOUT = '1'
dotnet restore .\MonitorControl.sln
dotnet build .\MonitorControl.sln --no-restore -m:1 -v:minimal
dotnet run --project .\src\MonitorControl.App\MonitorControl.App.csproj
```

运行硬件无关的 Core 检查：

```powershell
dotnet run --project .\tests\MonitorControl.Core.Tests\MonitorControl.Core.Tests.csproj
```

本地发布 Windows x64 版本：

```powershell
# 自包含 Native AOT；目标机器无需安装 .NET Runtime
dotnet publish .\src\MonitorControl.App\MonitorControl.App.csproj -c Release -r win-x64 --self-contained true -p:PublishAot=true

# 框架依赖版本；目标机器需安装兼容的 .NET 10 Runtime
dotnet publish .\src\MonitorControl.App\MonitorControl.App.csproj -c Release -r win-x64 --no-self-contained
```

## 后续计划

- **Linux 后端**：实现 Linux 显示器发现和 DDC/CI，并针对明确的发行版、桌面环境及 X11/Wayland 会话验证；再逐项评估托盘、登录启动、刷新率和 HDR。
- **OSD/VCP 识别与诊断**：采集显示器 OSD 状态和 VCP 快照、比较状态差异、验证候选映射，并提供报告导入/导出和安全恢复流程。
- **进阶色彩管理**：评估 MHC2/HDR 校准、多显示器独立 profile 生命周期，以及更完整的亮度和白点校准。
- **硬件验证与发布**：扩大显示器、GPU 和驱动组合的实机验证；后续可根据发布需求增加正式 GitHub Release 和安装包。

这些项目尚未完成。当前实施状态和平台限制以 [`plan.md`](plan.md) 为准。

## 许可

本项目采用 [MIT License](LICENSE)，SPDX 标识符为 `MIT`。MIT 是 OSI 批准的宽松开源许可证。[许可证说明](https://opensource.org/license/mit)

## 致谢

感谢 [Avalonia UI](https://github.com/AvaloniaUI/Avalonia) 提供跨平台 .NET UI 框架，并感谢 [TKCode.Arc](https://github.com/AIDotNet/TKCode.Arc) 提供 Avalonia 控件和设计 token。
