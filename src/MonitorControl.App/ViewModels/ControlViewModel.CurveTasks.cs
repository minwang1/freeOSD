using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MonitorControl.App.Diagnostics;
using MonitorControl.App.Services;
using MonitorControl.App.ViewModels.Curve;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;
using MonitorControl.Core.Settings;
using CurvePageStatusEnum = MonitorControl.Core.Models.CurvePageStatus;

namespace MonitorControl.App.ViewModels;

public sealed partial class ControlViewModel
{
    /// <summary>上一次记录 <c>curve.set.published</c> 的集合签名；只在内容变化时记录，避免重复刷日志。</summary>
    private string? _lastCurveSetSignature;

    /// <summary>由 UI 线程发布的不可变任务快照集合；后台调度器只读此引用。</summary>
    private CurveScheduleSet _publishedCurveSet = CurveScheduleSet.Empty;

    /// <summary>
    /// 每台显示器的 Curve 候选代次。曲线停止/暂停/任务失效/显示器移除时先让代次前进，
    /// 再撤销候选：等锁期间已经通过 generation/暂停复核的旧写入会因此作废，
    /// 不会在撤销之后重新登记候选或覆盖新值。
    /// </summary>
    private readonly ConcurrentDictionary<MonitorId, long> _curveCandidateEpochs = new();

    private long CurveCandidateEpoch(MonitorId id) =>
        _curveCandidateEpochs.TryGetValue(id, out var epoch) ? epoch : 0;

    /// <summary>
    /// 撤销该显示器上的全部 Curve 候选，让仲裁器回退到下一个有效来源。
    /// 必须在显示器门禁内执行：撤销会触发回退写入（真实 DDC/CI），
    /// 同一显示器上的其它操作不得与它并发。
    /// </summary>
    private async Task RevokeCurveCandidatesAsync(MonitorId monitorId, string reason)
    {
        // 先让代次前进再等锁：等锁期间通过的复核会因为代次变化而拦下旧曲线写入。
        _curveCandidateEpochs.AddOrUpdate(monitorId, 1, static (_, epoch) => epoch + 1);

        var gate = MonitorGate(monitorId);
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var removed = await _settings
                .RemoveSourceCandidatesAsync(monitorId, SettingSource.Curve, CancellationToken.None)
                .ConfigureAwait(false);
            if (removed.Count > 0)
            {
                DiagnosticLog.Write("INFO", "curve.candidates.revoked",
                    $"monitor={monitorId.Value}; reason={reason}; keys={removed.Count}");
            }
        }
        catch (Exception exception)
        {
            // 撤销失败不能拖垮调用方（曲线关闭、重新扫描、页面切换）：记录后由下一轮仲裁继续。
            DiagnosticLog.Write("ERROR", "curve.candidates.revoked.failed",
                $"monitor={monitorId.Value}; reason={reason}; errorType={exception.GetType().Name}; message={exception.Message}");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>撤销该显示器单个 VCP 项的 Curve 候选（例如用户关闭该曲线通道）。</summary>
    private async Task RevokeCurveCandidateAsync(MonitorId monitorId, byte code, string reason)
    {
        _curveCandidateEpochs.AddOrUpdate(monitorId, 1, static (_, epoch) => epoch + 1);

        var gate = MonitorGate(monitorId);
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var removed = await _settings.RemoveCandidateAsync(
                new SettingKey(monitorId, SettingId.Vcp(code)),
                SettingSource.Curve,
                CancellationToken.None).ConfigureAwait(false);
            if (removed.Outcome != MonitorControl.Core.Abstractions.SettingWriteOutcome.NoCandidate)
            {
                DiagnosticLog.Write("INFO", "curve.candidate.revoked",
                    $"monitor={monitorId.Value}; code=0x{code:X2}; reason={reason}; outcome={removed.Outcome}");
            }
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("ERROR", "curve.candidate.revoked.failed",
                $"monitor={monitorId.Value}; code=0x{code:X2}; reason={reason}; errorType={exception.GetType().Name}; message={exception.Message}");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>调度器每 tick 读取全部已发现显示器的曲线快照。</summary>
    public CurveScheduleSet GetCurveScheduleSet() => _publishedCurveSet;

    private void PublishCurveSet(CurveScheduleSet set) => _publishedCurveSet = set;

    /// <summary>后台写入路径用：一次性取出暂停原因与 generation，避免锁外读复合状态。</summary>
    private bool TryGetPageRuntimeState(MonitorId id, out CurveTaskPause pause, out long generation)
    {
        if (_curvePages.TryGet(id) is not { } state)
        {
            pause = CurveTaskPause.DocumentUnusable;
            generation = 0;
            return false;
        }

        pause = state.Pause;
        generation = state.Generation;
        return true;
    }

    /// <summary>
    /// 重新扫描后同步按显示器分区的曲线页面：撤掉已消失的显示器、淘汰身份变化的显示器，
    /// 为其余显示器补齐能力范围（能力未知时先暂停），并为没有缓存的显示器排队读取。
    ///
    /// 本方法只在 UI 线程调用（<see cref="RescanAsync"/>），因此 await 后仍停留在 UI 线程。
    /// </summary>
    private async Task SyncCurvePagesAsync(IReadOnlyList<MonitorDescriptor> discovered, long loadVersion)
    {
        var ids = discovered.Select(monitor => monitor.Id).ToHashSet();
        var removed = new List<MonitorId>();
        foreach (var page in _curvePages.All())
        {
            if (ids.Contains(page.MonitorId)) continue;

            CurveEffects.Evict(page.MonitorId);
            removed.Add(page.MonitorId);
        }

        // 同一 MonitorId 但身份字符串变了：旧文档属于另一台显示器，必须淘汰并分配新 Generation，
        // 否则重插后的页面会沿用旧文档，迟到的加载结果也会写进新页面。
        var identityChanged = new List<MonitorId>();
        foreach (var monitor in discovered)
        {
            if (_curvePages.TryGet(monitor.Id) is not { } page) continue;
            if (string.Equals(page.MonitorIdentity, monitor.Id.Value, StringComparison.Ordinal)) continue;

            CurveEffects.Evict(monitor.Id);
            identityChanged.Add(monitor.Id);
        }

        // 显示器消失或身份变化 = 该显示器的曲线任务已失效：撤销它的 Curve 候选，
        // 让仲裁器回退到下一个有效来源，而不是把旧曲线的值继续留在设备上。
        foreach (var id in removed)
            await RevokeCurveCandidatesAsync(id, "monitor-removed").ConfigureAwait(true);
        foreach (var id in identityChanged)
            await RevokeCurveCandidatesAsync(id, "monitor-identity-changed").ConfigureAwait(true);

        if (removed.Count > 0)
        {
            DiagnosticLog.Write("INFO", "curve.page.removed",
                $"monitors={string.Join(",", removed.Select(id => id.Value))}; reason=not-discovered");
        }

        if (identityChanged.Count > 0)
        {
            DiagnosticLog.Write("INFO", "curve.page.identity-changed",
                $"monitors={string.Join(",", identityChanged.Select(id => id.Value))}; reason=identity-mismatch");
        }

        foreach (var monitor in discovered)
        {
            if (loadVersion != Volatile.Read(ref _loadVersion)) return;

            if (_curvePages.TryGet(monitor.Id) is not { } page)
            {
                // 未命中：创建 Loading 状态并异步读取；读取期间当前页保持不变（不经过清空态）。
                _curvePages.GetOrAddLoading(monitor.Id, monitor.Id.Value);
                var captured = BuildCurvePageCapabilities(monitor, null);
                CurveEffects.RequestLoad(
                    monitor.Id,
                    monitor.Id.Value,
                    (generation, token) => LoadCurvePageDocumentAsync(monitor, captured, generation, token));
                continue;
            }

            if (page.LoadStatus == CurvePageStatusEnum.Loading) continue;

            // 重新扫描后能力可能已变化：拿到新范围就更新并恢复，拿不到就先按"能力未知"暂停。
            if (TryBuildRuntimeRanges(monitor.Id, out var ranges, out var kelvinCodes))
            {
                DispatchCurveAction(new CurveAction.CapabilitiesChanged(
                    monitor.Id, page.Generation, ranges.Values.ToArray(), kelvinCodes));
            }
            else
            {
                DispatchCurveAction(new CurveAction.CapabilitiesPending(monitor.Id, page.Generation));
            }
        }

        // 非选中显示器的能力范围由后台预取补齐；快照到达后 RefreshCurvePageRanges 会恢复任务。
        StartPrefetch();
        RebuildAndPublishCurveSet();
    }

    /// <summary>
    /// 能力快照到达后补齐/刷新范围。文档不可用的页面不恢复（一次能力读取不能证明文档可用）；
    /// 其余页面更新范围，若之前因"能力未知"暂停则恢复。
    /// </summary>
    private void RefreshCurvePageRanges(MonitorId id)
    {
        if (_curvePages.TryGet(id) is not { } page || !page.IsReady) return;
        if (!TryBuildRuntimeRanges(id, out var ranges, out var kelvinCodes)) return;

        DispatchCurveAction(new CurveAction.CapabilitiesChanged(
            id, page.Generation, ranges.Values.ToArray(), kelvinCodes));
    }

    /// <summary>由 VCP 快照写入路径调用（可能在后台线程）：转到 UI 线程再改页面状态。</summary>
    private void OnCurveRuntimeSnapshotStored(MonitorId id)
    {
        try
        {
            Dispatcher.UIThread.Post(() => RefreshCurvePageRanges(id));
        }
        catch (Exception exception)
        {
            // 关闭过程中无法投递：页面状态保持不变，下一轮同步会重试。
            DiagnosticLog.Write("WARN", "curve.page.refresh.post.failed",
                $"monitor={id.Value}; errorType={exception.GetType().Name}");
        }
    }

    /// <summary>
    /// 重建并发布全部页面的不可变快照集合。每个"文档可用且能力已知"的页面贡献一条快照；
    /// 暂停中的页面被跳过，因此调度器不会写它。
    /// </summary>
    private void RebuildAndPublishCurveSet()
    {
        var states = _curvePages.All();
        var snapshots = new List<CurveScheduleSnapshot>(states.Count);
        foreach (var state in states)
        {
            var snapshot = BuildRuntimeSnapshot(state);
            if (snapshot is not null) snapshots.Add(snapshot);
        }

        PublishCurveSet(new CurveScheduleSet(snapshots));

        // 诊断：按 monitorId 记录每台的来源模式、逐通道手动启用/自动勾选/有效来源与暂停状态。
        // 未就绪页面（读盘中的 Loading 占位状态没有通道槽位）只记状态摘要，见 DescribeRuntimeState。
        // 只在集合签名变化时记录，避免普通编辑/发布刷屏；两台屏幕可直接对比。
        var signature = string.Join("|", states.Select(state =>
            $"{state.MonitorId.Value}:auto={state.Settings.AutoEnabled};pause={state.Pause};loaded={state.IsReady};{DescribeRuntimeState(state)}"));
        if (signature == _lastCurveSetSignature) return;
        _lastCurveSetSignature = signature;
        var details = string.Join("|", states.Select(state =>
            $"{state.MonitorId.Value}(auto={state.Settings.AutoEnabled};pause={state.Pause};" +
            $"included={(state.IsReady && state.Pause == CurveTaskPause.None)};{DescribeRuntimeState(state)})"));
        DiagnosticLog.Write("INFO", "curve.set.published", $"snapshots={snapshots.Count}; monitors={details}");
    }

    /// <summary>
    /// 一台显示器的诊断串：就绪页面输出逐通道明细；未就绪页面（例如读盘中的 Loading 占位状态，
    /// 其 <see cref="CurveMonitorState.Settings"/> 还没有任何通道槽位）只输出状态摘要。
    /// 摘要足以定位问题，且不会触碰 <see cref="MonitorCurveSettings.Channel"/> 的 fail-fast 校验。
    /// </summary>
    private static string DescribeRuntimeState(CurveMonitorState state) =>
        state.IsReady
            ? DescribeReadyChannels(state.Settings)
            : $"loadStatus={state.LoadStatus};channels=pending";

    /// <summary>逐通道诊断串：手动启用、自动勾选（null=默认勾选）、有效曲线来源与生成日期。</summary>
    private static string DescribeReadyChannels(MonitorCurveSettings settings)
    {
        var parts = new List<string>(CurveChannels.All.Count);
        foreach (var definition in CurveChannels.All)
        {
            var manual = settings.ManualCurve(definition.Kind);
            var auto = settings.AutoSlot(definition.Kind);
            var effective = settings.EffectiveCurve(definition.Kind);
            parts.Add(
                $"{definition.Kind}:manualEnabled={manual.IsEnabled};" +
                $"{(auto is null ? "autoSelected=default-true" : $"autoSelected={auto.Selected}")};" +
                $"source={effective.Source};date={effective.AutoGeneratedDate ?? "<none>"}");
        }

        return string.Join(";", parts);
    }

    private CurveScheduleSnapshot? BuildRuntimeSnapshot(CurveMonitorState state)
    {
        if (!state.IsReady || state.Pause != CurveTaskPause.None) return null;

        // 每台显示器使用自己的来源模式；快照不读取 UI 当前选择的值。
        var settings = state.Settings;
        var channels = new List<CurveChannelSnapshot>(CurveChannels.All.Count);
        foreach (var definition in CurveChannels.All)
        {
            if (!state.Ranges.TryGetValue(definition.Kind, out var range)) return null;
            channels.Add(new CurveChannelSnapshot(definition.Kind, range, ConfirmedValueFor(state.MonitorId, definition)));
        }

        return new CurveScheduleSnapshot(state.MonitorId, settings, channels, settings.Auto?.TimeZoneId, state.Generation);
    }

    /// <summary>
    /// 调度去重的初始确认值：选中显示器优先用绑定控件的已确认值，其余显示器用未过期的 VCP 快照
    /// 里的初始值（没有就返回 null，调度器会在第一次 tick 写入并建立基准）。
    /// </summary>
    private uint? ConfirmedValueFor(MonitorId monitorId, CurveChannelDefinition definition)
    {
        if (definition.VcpCode is not { } code) return null;

        if (CurveMonitorId is { } selected && Equals(selected, monitorId))
        {
            var control = ContinuousControls.Concat(DiscreteControls).FirstOrDefault(item => item.Code == code);
            if (control is not null && control.TryGetConfirmedValue(out var confirmed)) return confirmed;
        }

        return TryPeekVcpValue(monitorId, code, out var value) ? value : null;
    }

    /// <summary>
    /// 跨天/时区变化/唤醒后，为所有非选中显示器刷新过期的自动曲线。选中显示器由
    /// <see cref="EnsureFreshCurves"/> 走 UI 路径；这里处理其余页面，保证后台持续执行的是今天的曲线。
    /// </summary>
    private void RefreshStalePageCurves()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var page in _curvePages.All())
        {
            if (CurveMonitorId is { } selected && Equals(selected, page.MonitorId)) continue;
            if (!page.IsReady || page.Pause != CurveTaskPause.None) continue;
            if (!TryRefreshPageCurves(page, now, out var updated)) continue;

            DispatchCurveAction(new CurveAction.DocumentEdited(page.MonitorId, page.Generation, updated));
        }
    }

    /// <summary>
    /// 若该显示器自己的自动模式开启且一台任务的可调度配置已过期，按该显示器自己的配方/时区/范围
    /// 生成今天的曲线。<paramref name="updated"/> 返回新文档；调用方负责发 <see cref="CurveAction.DocumentEdited"/>。
    /// 手动曲线与草稿不受影响。
    /// </summary>
    private bool TryRefreshPageCurves(CurveMonitorState state, DateTimeOffset now, out MonitorCurveSettings updated)
    {
        updated = state.Settings;
        // 来源模式是该显示器自己的配置；其他显示器的开关不会影响它。
        if (!state.IsReady || state.Pause != CurveTaskPause.None || !state.IsAutoEnabled) return false;

        var settings = state.Settings;
        var recipe = settings.Auto ?? new CurveAutoSettings();
        if (!CurveTimeZone.TryResolve(recipe.TimeZoneId, out var zone)) return false;

        var localDate = new CurveClock(zone, now).LocalDate;
        var generatedDate = localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var solar = SolarCalculator.Compute(localDate, recipe.Latitude, recipe.Longitude, zone);
        var resolver = CreateKelvinResolver(state.KelvinCodes);

        var changed = false;
        foreach (var definition in CurveChannels.All)
        {
            // 选择语义必须与 UI 载入一致（Auto 槽为 null 表示"从未生成"，默认勾选）；
            // 只有显式 Selected=false 才跳过。生成后写入 Selected=true，选择状态随之持久化。
            if (settings.AutoSlot(definition.Kind) is { Selected: false }) continue;
            if (!state.Ranges.TryGetValue(definition.Kind, out var range) || !range.IsSupported) continue;
            if (definition.RequiresDeviceResolver && resolver is null) continue;

            var existing = settings.AutoSlot(definition.Kind);
            if (existing?.Curve is { Source: CurveSource.AutoSolar, AutoGeneratedDate: var date } &&
                string.Equals(date, generatedDate, StringComparison.Ordinal))
            {
                continue;
            }

            var built = CurveAutoBuilder.Build(recipe, definition, range, solar, resolver);
            if (built.Warning != CurveAutoBuildWarning.None) continue;

            var curve = new CurveSettings(
                // 自动槽里的 IsEnabled 仅为文档自洽；生效曲线始终取手动槽的开关。
                settings.ManualCurve(definition.Kind).IsEnabled,
                built.Points.Count > 0 ? built.Points[0].Value : 0,
                built.Points,
                CurveSource.AutoSolar,
                generatedDate);
            settings = settings.WithChannel(
                definition.Kind,
                new CurveChannelSlot(definition.Kind, settings.ManualCurve(definition.Kind), new CurveAutoSlot(true, curve)));
            changed = true;
        }

        if (!changed) return false;
        updated = settings;
        return true;
    }

    /// <summary>从 VCP 快照（能力 + 初始值）构造一台显示器的通道范围与 Kelvin 码表。</summary>
    private bool TryBuildRuntimeRanges(
        MonitorId id,
        out IReadOnlyDictionary<CurveControlKind, CurveDeviceRange> ranges,
        out IReadOnlyDictionary<uint, double> kelvinCodes)
    {
        ranges = UnknownRanges("能力范围未知");
        kelvinCodes = new Dictionary<uint, double>();
        if (!TryPeekCurveVcpSnapshot(id, out var snapshot) || snapshot is null) return false;

        var features = GetAdvertisedFeatures(snapshot.Capabilities);
        var built = new Dictionary<CurveControlKind, CurveDeviceRange>(CurveChannels.All.Count);
        foreach (var definition in CurveChannels.All)
        {
            uint? current = null;
            uint? maximum = null;
            if (definition.VcpCode is { } code)
            {
                if (snapshot.Values.TryGetValue(code, out var value))
                {
                    current = value.Current;
                    maximum = value.Maximum;
                }

                if (maximum is null && features.TryGetValue(code, out var feature))
                {
                    maximum = feature.MaximumValue;
                }
            }

            built[definition.Kind] = definition.MapRange(snapshot.Capabilities, current, maximum);
        }

        if (CurveChannels.ColorTemperature.VcpCode is { } temperatureCode &&
            features.TryGetValue(temperatureCode, out var temperatureFeature))
        {
            kelvinCodes = ReadKelvinCodes(temperatureFeature);
        }

        ranges = built;
        return snapshot.Capabilities.VcpFeatures.Count > 0;
    }

    private static IReadOnlyDictionary<CurveControlKind, CurveDeviceRange> UnknownRanges(string reason)
    {
        var ranges = new Dictionary<CurveControlKind, CurveDeviceRange>(CurveChannels.All.Count);
        foreach (var definition in CurveChannels.All)
        {
            ranges[definition.Kind] = new CurveDeviceRange(
                definition.Kind,
                IsSupported: false,
                Minimum: 0,
                Maximum: 0,
                CurrentValue: 0,
                DiscreteValues: [],
                UnsupportedReason: reason,
                HasCapabilityData: false);
        }

        return ranges;
    }

    private static MonitorCurveSettings CreateDefaultCurveSettings(
        string monitorIdentity,
        IReadOnlyDictionary<CurveControlKind, CurveDeviceRange> ranges)
    {
        var slots = new List<CurveChannelSlot>(CurveChannels.All.Count);
        foreach (var definition in CurveChannels.All)
        {
            slots.Add(new CurveChannelSlot(
                definition.Kind,
                CurveSettings.Create(false, ranges[definition.Kind].CurrentValue)));
        }

        return new MonitorCurveSettings(monitorIdentity, slots, new CurveAutoSettings(), false);
    }

    private static string DescribeRuntimeChannels(IReadOnlyDictionary<CurveControlKind, CurveDeviceRange> ranges)
    {
        var parts = new List<string>(CurveChannels.All.Count);
        foreach (var definition in CurveChannels.All)
        {
            var range = ranges.TryGetValue(definition.Kind, out var value)
                ? value
                : new CurveDeviceRange(definition.Kind, false, 0, 0, 0, [], "missing", false);
            parts.Add($"{definition.Kind}:supported={range.IsSupported};capabilityKnown={range.HasCapabilityData}");
        }

        return string.Join(";", parts);
    }
}
