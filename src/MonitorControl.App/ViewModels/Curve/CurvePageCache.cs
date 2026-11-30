using System;
using System.Collections.Generic;
using System.Linq;
using MonitorControl.Core.Models;

namespace MonitorControl.App.ViewModels.Curve;

/// <summary>
/// 按 <see cref="MonitorId"/> 分区的曲线页面状态缓存：曲线页唯一的已提交文档事实来源。
///
/// 切换显示器只是一次缓存命中：UI 线程直接换页，不读盘、不清空、不经过"开关关闭"的中间态。
/// 未命中时才创建 Loading 状态并交给 <see cref="CurveEffectRunner"/> 读取。
///
/// 每台显示器有一个单调递增的 <see cref="CurveMonitorState.Generation"/>：显示器消失或身份变化时
/// 由 <see cref="Evict"/> 分配新版本，因此重插后的显示器不会复用旧版本，迟到的加载/保存结果会被
/// 归约器按版本拒绝。
///
/// 所有方法都是线程安全的（内部锁只保护字典，不执行 I/O、不回调外部代码）。
/// </summary>
public sealed class CurvePageCache
{
    private readonly object _gate = new();
    private readonly Dictionary<MonitorId, CurveMonitorState> _pages = new();
    private long _generationSeed;

    /// <summary>读取一台显示器的当前状态；没有缓存时返回 null。</summary>
    public CurveMonitorState? TryGet(MonitorId id)
    {
        lock (_gate)
        {
            return _pages.TryGetValue(id, out var state) ? state : null;
        }
    }

    /// <summary>读取一台显示器当前的 Generation，用于给异步动作绑定版本。</summary>
    public bool TryGetGeneration(MonitorId id, out long generation)
    {
        lock (_gate)
        {
            if (_pages.TryGetValue(id, out var state))
            {
                generation = state.Generation;
                return true;
            }

            generation = 0;
            return false;
        }
    }

    /// <summary>
    /// 取一台显示器的状态，没有则以 Loading 状态创建（分配新的 Generation）。
    /// 已有状态时原样返回，因此重复请求是幂等的。
    /// </summary>
    public CurveMonitorState GetOrAddLoading(MonitorId id, string identity)
    {
        lock (_gate)
        {
            if (_pages.TryGetValue(id, out var existing)) return existing;

            var state = CurveMonitorState.CreateLoading(id, identity, ++_generationSeed);
            _pages[id] = state;
            return state;
        }
    }

    /// <summary>
    /// 校验 MonitorId + Generation 后原子归约并替换。返回是否发生了变化；
    /// 动作被拒绝或没有实际变化时 <paramref name="updated"/> 为当前状态。
    /// </summary>
    public bool TryUpdate(CurveAction action, out CurveMonitorState? previous, out CurveMonitorState? updated)
    {
        lock (_gate)
        {
            if (!_pages.TryGetValue(action.MonitorId, out var current))
            {
                previous = null;
                updated = null;
                return false;
            }

            var next = CurveStateReducer.Reduce(current, action);
            previous = current;
            updated = next;
            if (ReferenceEquals(next, current)) return false;

            _pages[action.MonitorId] = next;
            return true;
        }
    }

    /// <summary>
    /// 淘汰一台显示器：从缓存移除并返回新的单调递增 Generation。
    /// 调用方不需要用返回值做别的事——它只是让"重插不复用旧版本"这一点在类型上成立。
    /// </summary>
    public long Evict(MonitorId id)
    {
        lock (_gate)
        {
            _pages.Remove(id);
            return ++_generationSeed;
        }
    }

    /// <summary>只保留给定显示器；用于重新扫描后清理已消失的页面。</summary>
    public void RetainOnly(IEnumerable<MonitorId> ids)
    {
        lock (_gate)
        {
            var keep = ids.ToHashSet();
            foreach (var id in _pages.Keys.Where(id => !keep.Contains(id)).ToList())
            {
                _pages.Remove(id);
            }
        }
    }

    /// <summary>全部页面的不可变快照；调度发布与诊断都读它，不读单个页面。</summary>
    public IReadOnlyList<CurveMonitorState> All()
    {
        lock (_gate)
        {
            return _pages.Values.ToArray();
        }
    }
}