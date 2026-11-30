using System;
using System.Collections.Generic;

namespace MonitorControl.Core.Models;

/// <summary>
/// 曲线页对一台显示器的加载可用性。与 <see cref="CurveSaveStatus"/> 分开：保存失败绝不使文档不可用，
/// 只有"读不懂/打不开"才让该显示器的曲线写入停下。
/// </summary>
public enum CurvePageStatus
{
    /// <summary>文档还在读取；界面按显示器当前数值显示，不接受已提交文档的变更。</summary>
    Loading,

    /// <summary>文档可用（已读取，或首次使用按当前数值创建）。</summary>
    Ready,

    /// <summary>文档不可用（损坏/读不懂/打不开）；不覆盖原文件，也不写入该显示器。</summary>
    Unusable
}

/// <summary>一台显示器曲线文档的保存状态。</summary>
public enum CurveSaveStatus
{
    /// <summary>内存中的文档与磁盘一致。</summary>
    Clean,

    /// <summary>有已提交但未落盘的变更。</summary>
    Dirty,

    /// <summary>最近一次保存失败；内存态与调度快照保持有效，下一次变更或显式重试会再次排队。</summary>
    Failed
}

/// <summary>为什么一台显示器的曲线任务当前不写入硬件。</summary>
public enum CurveTaskPause
{
    /// <summary>文档与能力范围都可用，调度器可以写入。</summary>
    None,

    /// <summary>还没有该显示器的能力/VCP 快照，范围未知；快照到达后自动恢复。</summary>
    CapabilitiesUnknown,

    /// <summary>曲线文档不可用（损坏/读不懂/属于别的显示器）；不覆盖原文件，也不写入。</summary>
    DocumentUnusable
}

/// <summary>
/// 一台显示器的曲线文档、能力范围与后台任务状态的完整快照。任何变更都产生新实例，
/// 集合字段在构造/归约时复制成私有副本，因此调用方保留的实例永远不会被后续变更改写。
///
/// 这是曲线页唯一的已提交文档事实来源：界面渲染、调度器发布与持久化写入都读它。
/// 图表拖动中的临时点、配方输入文本与焦点等纯交互态不属于这里。
/// </summary>
/// <param name="MonitorId">这台显示器的身份。</param>
/// <param name="MonitorIdentity">载入时观察到的身份字符串；身份变化时缓存会淘汰旧状态并分配新 Generation。</param>
/// <param name="LoadStatus">文档加载可用性。</param>
/// <param name="LoadError">加载失败的技术原因（只进日志）。</param>
/// <param name="CanRebuild">
/// 是否允许用当前曲线重建这份读不懂的文件（由 <see cref="CurveLoadResult.CanRebuild"/> 派生）。
/// 只有确认坏掉的文档才为真；"完好但读不懂"与"打不开"都必须保持原样。
/// </param>
/// <param name="SaveStatus">保存状态。</param>
/// <param name="SaveError">最近一次保存失败的技术原因（只进日志）。</param>
/// <param name="Settings">已提交的曲线文档（槽位、配方、来源模式）。</param>
/// <param name="Ranges">各通道的能力范围。</param>
/// <param name="KelvinCodes">色温档位到开尔文的映射。</param>
/// <param name="Pause">后台任务暂停原因。</param>
/// <param name="Generation">缓存分配的单调递增版本；过期动作与迟到结果据此被拒绝。</param>
/// <param name="Revision">已提交文档每次变化递增；保存结果必须匹配才会改变保存状态。</param>
public sealed record CurveMonitorState(
    MonitorId MonitorId,
    string MonitorIdentity,
    CurvePageStatus LoadStatus,
    string? LoadError,
    bool CanRebuild,
    CurveSaveStatus SaveStatus,
    string? SaveError,
    MonitorCurveSettings Settings,
    IReadOnlyDictionary<CurveControlKind, CurveDeviceRange> Ranges,
    IReadOnlyDictionary<uint, double> KelvinCodes,
    CurveTaskPause Pause,
    long Generation,
    long Revision)
{
    /// <summary>文档可用（已读取或已创建）。</summary>
    public bool IsReady => LoadStatus == CurvePageStatus.Ready;

    /// <summary>
    /// 自动/手动来源模式是否可切换。草稿是 App 的编辑态，不进入这里，因此由 App 再叠加
    /// "没有未保存草稿"这一项（见 <c>ControlViewModel.CanToggleCurveAuto</c>）。
    /// </summary>
    public bool CanToggleAuto => LoadStatus == CurvePageStatus.Ready;

    /// <summary>该显示器自己的自动/手动来源模式。</summary>
    public bool IsAutoEnabled => Settings.AutoEnabled;

    /// <summary>该通道的手动曲线。</summary>
    public CurveSettings ManualCurve(CurveControlKind kind) => Settings.ManualCurve(kind);

    /// <summary>该通道的自动槽；null 表示从未生成（按默认勾选处理）。</summary>
    public CurveAutoSlot? AutoSlot(CurveControlKind kind) => Settings.AutoSlot(kind);

    /// <summary>该通道当前生效的曲线：自动模式开启且勾选时为自动曲线，否则为手动曲线。</summary>
    public CurveSettings EffectiveCurve(CurveControlKind kind) => Settings.EffectiveCurve(kind);

    /// <summary>该通道是否被写入（只取手动槽的开关，自动模式不会反选通道）。</summary>
    public bool IsChannelEnabled(CurveControlKind kind) => Settings.ManualCurve(kind).IsEnabled;

    /// <summary>该通道当前是否走自动曲线。</summary>
    public bool IsAutoSelected(CurveControlKind kind) => Settings.IsAutoSelected(kind);

    /// <summary>创建一台显示器的 Loading 状态；Generation 由缓存分配，不从 0 重新开始。</summary>
    public static CurveMonitorState CreateLoading(MonitorId monitorId, string monitorIdentity, long generation) =>
        new(
            monitorId,
            monitorIdentity,
            CurvePageStatus.Loading,
            null,
            false,
            CurveSaveStatus.Clean,
            null,
            new MonitorCurveSettings(monitorIdentity, [], new CurveAutoSettings(), false),
            new Dictionary<CurveControlKind, CurveDeviceRange>(),
            new Dictionary<uint, double>(),
            CurveTaskPause.CapabilitiesUnknown,
            generation,
            0);
}

/// <summary>
/// 一次曲线状态变更。每条动作都带目标 <see cref="MonitorId"/> 与创建时观察到的
/// <see cref="Generation"/>；归约前统一校验，身份不符或版本过期的动作被原样忽略。
/// </summary>
public abstract record CurveAction(MonitorId MonitorId, long Generation)
{
    /// <summary>文档开始读取（Effect 的触发信号，不改变已提交状态）。</summary>
    public sealed record PageLoading(MonitorId Id, long Version) : CurveAction(Id, Version);

    /// <summary>文档读取完成；<see cref="State"/> 必须是同一 MonitorId/Generation 的完整状态。</summary>
    public sealed record PageLoaded(MonitorId Id, long Version, CurveMonitorState State) : CurveAction(Id, Version);

    /// <summary>文档读取失败：该显示器进入 Unusable，但文件不被改写。</summary>
    public sealed record PageLoadFailed(MonitorId Id, long Version, string Reason) : CurveAction(Id, Version);

    /// <summary>重新扫描后能力可能已变化：先暂停，等新快照到达再恢复。</summary>
    public sealed record CapabilitiesPending(MonitorId Id, long Version) : CurveAction(Id, Version);

    /// <summary>
    /// 能力快照到达：更新范围（以及可选的 Kelvin 码表）并解除"能力未知"暂停。
    /// Kelvin 码表与范围来自同一份快照，因此一起传入，避免状态树出现两份能力来源。
    /// </summary>
    public sealed record CapabilitiesChanged(
        MonitorId Id,
        long Version,
        IReadOnlyList<CurveDeviceRange> Ranges,
        IReadOnlyDictionary<uint, double>? KelvinCodes = null) : CurveAction(Id, Version);

    /// <summary>设置该显示器自己的自动/手动来源模式。</summary>
    public sealed record SetAutoEnabled(MonitorId Id, long Version, bool Value) : CurveAction(Id, Version);

    /// <summary>勾选/取消勾选一个通道参与自动曲线。</summary>
    public sealed record ToggleChannel(MonitorId Id, long Version, CurveControlKind Kind, bool Value)
        : CurveAction(Id, Version);

    /// <summary>写入/关闭一个通道（只属于手动槽）。</summary>
    public sealed record ChannelEnabledChanged(MonitorId Id, long Version, CurveControlKind Kind, bool Value)
        : CurveAction(Id, Version);

    /// <summary>应用一份解析成功的自动曲线配方。</summary>
    public sealed record RecipeChanged(MonitorId Id, long Version, CurveAutoSettings Recipe) : CurveAction(Id, Version);

    /// <summary>
    /// 图表提交后的整体文档替换：自动生成、草稿保存为手动曲线、重建曲线文件等都走这里。
    /// 这些结果在 App 侧计算（需要图表/能力/太阳位置），Core 只负责校验版本并记录变更。
    /// </summary>
    public sealed record DocumentEdited(MonitorId Id, long Version, MonitorCurveSettings Settings)
        : CurveAction(Id, Version);

    /// <summary>保存成功；只有匹配当前 Revision 的结果才清除 Dirty。</summary>
    public sealed record SaveSucceeded(MonitorId Id, long Version, long SavedRevision) : CurveAction(Id, Version);

    /// <summary>保存失败；保留内存态与调度快照，只记录错误。</summary>
    public sealed record SaveFailed(MonitorId Id, long Version, long SavedRevision, string Reason)
        : CurveAction(Id, Version);
}

/// <summary>
/// 曲线状态的纯归约器：校验身份/版本，返回新状态，不做 I/O、不碰 Dispatcher、不写日志。
/// 未识别的动作、身份不符或版本过期的动作都原样返回入参状态（引用相同），调用方据此判断"没有变化"。
/// </summary>
public static class CurveStateReducer
{
    /// <summary>把一次动作归约到一台显示器的状态上。</summary>
    public static CurveMonitorState Reduce(CurveMonitorState state, CurveAction action)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(action);

        if (action.MonitorId != state.MonitorId || action.Generation != state.Generation) return state;

        return action switch
        {
            CurveAction.PageLoading => state,
            CurveAction.PageLoaded x => AcceptLoaded(state, x.State),
            CurveAction.PageLoadFailed x => state with
            {
                LoadStatus = CurvePageStatus.Unusable,
                LoadError = x.Reason,
                CanRebuild = false,
                Pause = CurveTaskPause.DocumentUnusable
            },
            CurveAction.CapabilitiesPending => PendingCapabilities(state),
            CurveAction.CapabilitiesChanged x => AcceptCapabilities(state, x.Ranges, x.KelvinCodes),
            CurveAction.SetAutoEnabled x => MarkDirty(state, WithAutoEnabled(state, x.Value)),
            CurveAction.ToggleChannel x => MarkDirty(state, WithChannelSelection(state, x.Kind, x.Value)),
            CurveAction.ChannelEnabledChanged x => MarkDirty(state, WithChannelEnabled(state, x.Kind, x.Value)),
            CurveAction.RecipeChanged x => MarkDirty(state, WithRecipe(state, x.Recipe)),
            CurveAction.DocumentEdited x => MarkDirty(state, WithDocument(state, x.Settings)),
            CurveAction.SaveSucceeded x when x.SavedRevision == state.Revision => state with
            {
                SaveStatus = CurveSaveStatus.Clean,
                SaveError = null
            },
            CurveAction.SaveFailed x when x.SavedRevision == state.Revision => state with
            {
                SaveStatus = CurveSaveStatus.Failed,
                SaveError = x.Reason
            },
            _ => state
        };
    }

    /// <summary>文档读取完成：整体接受新状态（包括不可用/可重建结论）。</summary>
    private static CurveMonitorState AcceptLoaded(CurveMonitorState state, CurveMonitorState loaded)
    {
        if (loaded.MonitorId != state.MonitorId || loaded.Generation != state.Generation) return state;

        return state with
        {
            LoadStatus = loaded.LoadStatus,
            LoadError = loaded.LoadError,
            CanRebuild = loaded.CanRebuild,
            SaveStatus = loaded.SaveStatus,
            SaveError = loaded.SaveError,
            Settings = CopyDocument(loaded.Settings),
            Ranges = CopyRanges(loaded.Ranges),
            KelvinCodes = CopyKelvinCodes(loaded.KelvinCodes),
            Pause = loaded.Pause,
            Revision = loaded.Revision
        };
    }

    /// <summary>能力未知：文档不可用的任务保持暂停，一次能力读取不能证明文档可用。</summary>
    private static CurveMonitorState PendingCapabilities(CurveMonitorState state) =>
        state.LoadStatus != CurvePageStatus.Ready || state.Pause == CurveTaskPause.DocumentUnusable
            ? state
            : state with { Pause = CurveTaskPause.CapabilitiesUnknown };

    /// <summary>能力快照到达：更新范围；文档可用的任务恢复可调度。</summary>
    private static CurveMonitorState AcceptCapabilities(
        CurveMonitorState state,
        IReadOnlyList<CurveDeviceRange> ranges,
        IReadOnlyDictionary<uint, double>? kelvinCodes)
    {
        var pause = state.LoadStatus == CurvePageStatus.Ready && state.Pause != CurveTaskPause.DocumentUnusable
            ? CurveTaskPause.None
            : state.Pause;

        return state with
        {
            Ranges = CopyRanges(ranges),
            KelvinCodes = kelvinCodes is null ? state.KelvinCodes : CopyKelvinCodes(kelvinCodes),
            Pause = pause
        };
    }

    private static CurveMonitorState WithAutoEnabled(CurveMonitorState state, bool value) =>
        state.Settings.AutoEnabled == value
            ? state
            : state with { Settings = state.Settings with { AutoEnabled = value } };

    /// <summary>
    /// 勾选状态只存在自动槽里。从未生成过自动曲线的通道按"默认勾选"处理，文档里没有可写的勾选位，
    /// 因此对它取消勾选不改变已提交文档（与旧实现一致，界面只在当前页保留该选择）。
    /// </summary>
    private static CurveMonitorState WithChannelSelection(CurveMonitorState state, CurveControlKind kind, bool value)
    {
        if (state.AutoSlot(kind) is not { } slot || slot.Selected == value) return state;

        return state with
        {
            Settings = state.Settings.WithChannel(
                kind,
                new CurveChannelSlot(kind, state.Settings.ManualCurve(kind), slot with { Selected = value }))
        };
    }

    private static CurveMonitorState WithChannelEnabled(CurveMonitorState state, CurveControlKind kind, bool value)
    {
        var manual = state.Settings.ManualCurve(kind);
        if (manual.IsEnabled == value) return state;

        var updated = new CurveSettings(value, manual.BaseValue, manual.Points, manual.Source, manual.AutoGeneratedDate);
        return state with
        {
            Settings = state.Settings.WithChannel(kind, new CurveChannelSlot(kind, updated, state.Settings.AutoSlot(kind)))
        };
    }

    private static CurveMonitorState WithRecipe(CurveMonitorState state, CurveAutoSettings recipe)
    {
        if (state.Settings.Auto is { } current && current.Equals(recipe)) return state;

        return state with { Settings = state.Settings with { Auto = recipe } };
    }

    private static CurveMonitorState WithDocument(CurveMonitorState state, MonitorCurveSettings settings)
    {
        if (state.Settings.Equals(settings)) return state;

        return state with { Settings = CopyDocument(settings) };
    }

    /// <summary>
    /// 已提交文档变化：Revision 递增并标记为待保存。没有任何实际变化的动作（引用相同）不递增，
    /// 否则一次无效的勾选/输入会把每次保存都变成"永远有未保存修改"。
    /// </summary>
    private static CurveMonitorState MarkDirty(CurveMonitorState state, CurveMonitorState changed)
    {
        if (ReferenceEquals(changed, state)) return state;

        return changed with { SaveStatus = CurveSaveStatus.Dirty, Revision = state.Revision + 1 };
    }

    private static IReadOnlyDictionary<CurveControlKind, CurveDeviceRange> CopyRanges(
        IReadOnlyDictionary<CurveControlKind, CurveDeviceRange>? ranges) =>
        ranges is null ? new Dictionary<CurveControlKind, CurveDeviceRange>() : new Dictionary<CurveControlKind, CurveDeviceRange>(ranges);

    private static IReadOnlyDictionary<CurveControlKind, CurveDeviceRange> CopyRanges(
        IReadOnlyList<CurveDeviceRange> ranges)
    {
        var copy = new Dictionary<CurveControlKind, CurveDeviceRange>(ranges.Count);
        foreach (var range in ranges) copy[range.Kind] = range;
        return copy;
    }

    private static IReadOnlyDictionary<uint, double> CopyKelvinCodes(IReadOnlyDictionary<uint, double>? codes) =>
        codes is null ? new Dictionary<uint, double>() : new Dictionary<uint, double>(codes);

    /// <summary>
    /// 复制文档的槽位与锚点列表。只声明 <c>IReadOnly*</c> 不算不可变：调用方仍持有原始列表，
    /// 因此这里复制一层，保证状态树里的实例不会被外部后续修改。
    /// </summary>
    private static MonitorCurveSettings CopyDocument(MonitorCurveSettings settings)
    {
        var slots = new List<CurveChannelSlot>(settings.Channels.Count);
        foreach (var slot in settings.Channels)
        {
            slots.Add(new CurveChannelSlot(slot.Kind, CopyCurve(slot.Manual), CopyAutoSlot(slot.Auto)));
        }

        return new MonitorCurveSettings(settings.MonitorIdentity, slots, settings.Auto, settings.AutoEnabled);
    }

    private static CurveAutoSlot? CopyAutoSlot(CurveAutoSlot? slot) =>
        slot is null ? null : new CurveAutoSlot(slot.Selected, CopyCurve(slot.Curve));

    private static CurveSettings CopyCurve(CurveSettings curve)
    {
        var points = new CurvePoint[curve.Points.Count];
        for (var index = 0; index < points.Length; index++) points[index] = curve.Points[index];

        return new CurveSettings(curve.IsEnabled, curve.BaseValue, points, curve.Source, curve.AutoGeneratedDate);
    }
}
