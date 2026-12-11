# 预设页单向数据流改造经验

适用范围：`src/MonitorControl.App/ViewModels/ControlViewModel.cs` 预设属性区、`ControlViewModel.ProfilesAutomation.cs`、`MainWindow.axaml` 预设与自动化页。本文记录该页从「可变集合 + 双向绑定副作用」改为单向数据流的实际教训，供后续页面改造参照。

## 改造前的问题形态

- 派生状态被当存储维护：可见预设列表、默认预设解析结果都是各自持有的集合/字段，靠散落各处的 `RefreshVisibleProfiles`/`RefreshDefaultAutomationProfile` 两两调用保持一致，漏调一处即过期。
- 公开 setter 带副作用：`DefaultAutomationProfile` 的 setter 里做删除键值 + 落盘，`IsAutomationEnabled` 的 setter 里做应用/撤销 + 落盘。绑定回推（见下）会把"程序化刷新"误判成"用户意图"直接触发落盘。
- 集合 `Clear()` 触发选中回推：刷新时先清空 `VisibleProfiles`，绑定的 ListBox 通过 TwoWay 把 `SelectedProfile` 推成 null，刷新结束再重填，但选中已丢——表现为"加载后只有列表、右侧要点击一次才显示"。
- 属性通知名错误：非 setter 方法内调用 `SetField` 时 `CallerMemberName` 取到方法名，`DefaultAutomationProfile` 从不发自身通知，下拉框不刷新。
- 状态文本被派生刷新无条件覆盖：`RefreshVisibleProfiles` 里顺手写 `ProfileStatus`，切显示器即冲掉刚产生的错误信息。
- 加载顺序竞态：预设与规则两路加载并发启动，谁先完成谁先单独刷新，结果取决于时序；靠"后完成者再刷一次"兜底，但中间态可被用户看到。

## 采用的模型

- **真存储与派生严格分开**（代码注释写明分类）：真存储只有档案全量列表、规则、按机默认表、遗留默认名、自动化开关、编辑草稿、选中项、当前显示器；可见列表、解析后默认、设置项投影、全部 `Has*` 标志都是派生。
- **单一重建入口** `RefreshProfilesPageState`：捕获期望选中 → 重建可见集合 → 解析默认 → 恢复选中 → 非编辑时重建设置项 → 统一发派生通知。所有流程（加载、切屏、保存、删除、丢弃编辑）只调它，不再有成对刷新调用。
- **公开 setter 只表达意图**：`SelectedProfile`/`DefaultAutomationProfile`/`IsAutomationEnabled` 负责"用户动作"。内部一律走核心 setter（只写背衬+通知、不落盘），持久化只发生在意图路径和具名保存点。
- **写回抑制 + 刷新串行化**：重建期间用抑制标志吞掉绑定回推（同线程重入）；公开 setter 再与重建互斥（刷新门对象），后台线程重建进行中到达的用户意图排队等待而不是被吞。重建本身同步无 await，所以等待有界。
- **状态文本只有一个写入源**：派生刷新不写 `ProfileStatus`；计数与结果文案由各流程在重建后显式设置。
- **编辑草稿是投影的例外**：编辑中 `ProfileSettingItems` 就是草稿面，重建时不重建（保存时先退出编辑态再重建）；切屏时草稿档案保持选中，不因不可见被切走。

## 改造成本与风险点

- 选中恢复必须显式实现：清空前捕获期望选中、重填后恢复（记录值相等未必触发 setter 的重建，setter 守卫用引用变化判断，恢复赋值在被回推清零后必然触发）。
- 同步重建在 setter 里执行，抛错会阻断后续的显示器加载 kickoff——入口调用点要包异常隔离并记日志。
- 后台线程（加载完成回调）也会调重建入口；所有状态字段只应由重建入口写，禁止其他路径顺手改派生集合。
- 派生标志（`Has*`）没有 `CollectionChanged` 订阅兜底，全靠重建入口统一通知；新增派生属性时必须进统一通知方法，别在调用方零散补发。
- `SetField` 的属性名在非 setter 调用点必须显式传 `nameof(...)`。

## 改造顺序（本次实际采用）

1. 先写零行为变化的特征测试把当前行为钉住（切屏过滤、选中恢复、默认持久化、级联、自动化定向写入）；
2. 再引入单一重建入口替换成对刷新，公开 setter 改意图语义，内部改走核心 setter；
3. 新增回归测试锁死本次事故形态（重建不丢选中、不覆盖状态文本、编辑草稿存活、通知名正确）。

测试基建要点（供后续页面复用）：VM 构造需假后端/假前台监视器/临时目录存储；构造器 fire-and-forget 加载用内部任务缝等待；前台自动化走"开关置位→读当前前台"路径而非事件路径（事件入口依赖 Dispatcher）；无 Avalonia 应用时构造器内的 DispatcherTimer 已加守卫，见 `ControlViewModel.Curves.Auto.cs` 的 `StartCurveAutoClock`。
