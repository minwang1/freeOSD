using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Settings;

namespace MonitorControl.Core.Tests;

/// <summary>
/// 无硬件的设置归属契约检查（docs/setting-ownership-implementation-plan.md）：
/// 只有前台应用自动化与曲线参与仲裁；手动命令一次性直写且不保留候选；
/// 每个“显示器 + 设置项”独立仲裁；失败不得伪装成功；没有自动化候选时
/// 不合成手动回退；显示模式试用失败恢复该来源此前已确认的值。
/// </summary>
internal static class SettingArbitrationTests
{
    private static readonly MonitorId MonitorA = new("A");
    private static readonly MonitorId MonitorB = new("B");

    private static readonly SettingKey BrightnessA = new(MonitorA, SettingId.Vcp(0x10));
    private static readonly SettingKey ContrastA = new(MonitorA, SettingId.Vcp(0x12));
    private static readonly SettingKey BrightnessB = new(MonitorB, SettingId.Vcp(0x10));
    private static readonly SettingKey ModeA = new(MonitorA, SettingId.DisplayMode);

    private static readonly SettingValue Mode1080 = SettingValue.DisplayMode(
        new DisplayModePreference(1920, 1080, 32, 60, 1, 0, 0));

    private static readonly SettingValue Mode1440 = SettingValue.DisplayMode(
        new DisplayModePreference(2560, 1440, 32, 60, 1, 0, 0));

    public static async Task PriorityOrderIsAutomationOverCurve()
    {
        var dispatcher = new RecordingDispatcher();
        var coordinator = new SettingCoordinator(dispatcher);

        await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.Curve, SettingValue.Raw(20));
        await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.ApplicationAutomation, SettingValue.Raw(90));

        var resolved = Require(coordinator, BrightnessA);
        Assert(resolved.WinnerSource == SettingSource.ApplicationAutomation,
            $"胜出者应为应用自动化，实际 {resolved.WinnerSource}。");
        Assert(resolved.BaseTarget?.TryGetRaw(out var raw) == true && raw == 90,
            "基础目标应为自动化值 90。");
        Assert(dispatcher.Writes.Last().Source == SettingSource.ApplicationAutomation,
            "最后一次写入应以应用自动化来源执行。");
    }

    public static async Task LowerPriorityUpdateIsMaskedAndWritesNothing()
    {
        var dispatcher = new RecordingDispatcher();
        var coordinator = new SettingCoordinator(dispatcher);

        await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.ApplicationAutomation, SettingValue.Raw(90));
        var before = dispatcher.Writes.Count;

        var result = await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.Curve, SettingValue.Raw(20));

        Assert(result.Outcome == SettingWriteOutcome.Masked,
            $"低优先级更新应被压住，实际 {result.Outcome}。");
        Assert(dispatcher.Writes.Count == before, "被压住的更新不得触达写入器。");
        Assert(Require(coordinator, BrightnessA).WinnerSource == SettingSource.ApplicationAutomation,
            "胜出者不应改变。");
    }

    public static async Task AutomationReplacementLeavesNoStaleFields()
    {
        var dispatcher = new RecordingDispatcher();
        var coordinator = new SettingCoordinator(dispatcher);

        await coordinator.ReplaceSourceCandidatesAsync(
            MonitorA,
            SettingSource.ApplicationAutomation,
            new List<SettingCandidate>
            {
                new(BrightnessA, SettingValue.Raw(90)),
                new(ContrastA, SettingValue.Raw(40)),
            });

        var replaced = await coordinator.ReplaceSourceCandidatesAsync(
            MonitorA,
            SettingSource.ApplicationAutomation,
            new List<SettingCandidate> { new(BrightnessA, SettingValue.Raw(95)) });

        Assert(replaced[ContrastA].Outcome == SettingWriteOutcome.NoCandidate,
            $"被撤销且无低优先级候选的键应返回 NoCandidate，实际 {replaced[ContrastA].Outcome}。");
        Assert(!coordinator.TryGetResolved(ContrastA, out var dropped) || !dropped.HasCandidate,
            "撤销后不得残留上一份自动化的候选。");
        Assert(dispatcher.Writes.Count(pair => pair.Key == ContrastA) == 1,
            "撤销不得再次写入设备。");
        Assert(Require(coordinator, BrightnessA).BaseTarget?.TryGetRaw(out var raw) == true && raw == 95,
            "保留字段应更新为新候选值。");
    }

    public static async Task CurveChannelRemovalOnlyAffectsItsOwnKey()
    {
        var dispatcher = new RecordingDispatcher();
        var coordinator = new SettingCoordinator(dispatcher);

        await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.Curve, SettingValue.Raw(20));
        await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.ApplicationAutomation, SettingValue.Raw(90));
        await coordinator.PublishCandidateAsync(ContrastA, SettingSource.Curve, SettingValue.Raw(25));

        await coordinator.RemoveCandidateAsync(BrightnessA, SettingSource.Curve);

        var brightness = Require(coordinator, BrightnessA);
        Assert(brightness.WinnerSource == SettingSource.ApplicationAutomation,
            $"曲线撤销后应由应用自动化接管，实际 {brightness.WinnerSource}。");
        Assert(brightness.BaseTarget?.TryGetRaw(out var raw) == true && raw == 90,
            "接管后写入的应是自动化值。");
        Assert(dispatcher.Writes.Last(pair => pair.Key == BrightnessA).Value.TryGetRaw(out var written) && written == 90,
            "最后一个写入值应为自动化值 90。");
        Assert(Require(coordinator, ContrastA).WinnerSource == SettingSource.Curve,
            "其它通道的曲线候选不得被撤销。");
    }

    public static async Task MonitorsAndSettingsStayIndependent()
    {
        var dispatcher = new RecordingDispatcher();
        var coordinator = new SettingCoordinator(dispatcher);

        await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.ApplicationAutomation, SettingValue.Raw(11));
        await coordinator.PublishCandidateAsync(ContrastA, SettingSource.Curve, SettingValue.Raw(41));
        await coordinator.PublishCandidateAsync(BrightnessB, SettingSource.ApplicationAutomation, SettingValue.Raw(71));

        Assert(Require(coordinator, BrightnessA).BaseTarget?.TryGetRaw(out var a) == true && a == 11,
            "A 的亮度应为自动化值。");
        Assert(Require(coordinator, ContrastA).BaseTarget?.TryGetRaw(out var c) == true && c == 41,
            "A 的对比度应为曲线值。");
        Assert(Require(coordinator, BrightnessB).WinnerSource == SettingSource.ApplicationAutomation,
            "B 的亮度应由应用自动化胜出。");
        Assert(dispatcher.Writes.Count == 3,
            $"三个独立键应各写一次，实际 {dispatcher.Writes.Count} 次。");
    }

    public static async Task ConcurrentUpdatesConvergeToTheLatestWinner()
    {
        var dispatcher = new RecordingDispatcher();
        var coordinator = new SettingCoordinator(dispatcher);

        var tasks = Enumerable
            .Range(1, 24)
            .Select(value => coordinator.PublishCandidateAsync(
                BrightnessA,
                SettingSource.ApplicationAutomation,
                SettingValue.Raw((uint)value)))
            .ToArray();
        await Task.WhenAll(tasks);

        var resolved = Require(coordinator, BrightnessA);
        var lastWrite = dispatcher.Writes.Last().Value;
        uint target = 0;
        Assert(resolved.BaseTarget is not null && resolved.BaseTarget.TryGetRaw(out target),
            "并发更新后仍应有胜出目标。");
        Assert(lastWrite.TryGetRaw(out var written) && written == target,
            $"最终设备值 {written} 与胜出目标 {target} 不一致。");
        Assert(dispatcher.Writes.Count == 24,
            $"每次发布都应串行写入一次，实际 {dispatcher.Writes.Count} 次。");
    }

    public static async Task WriteFailureIsReportedAndNeverFaked()
    {
        var dispatcher = new RecordingDispatcher { Outcome = (_, _) => SettingWriteOutcome.Failed };
        var coordinator = new SettingCoordinator(dispatcher);

        var failed = await coordinator.PublishCandidateAsync(
            BrightnessA,
            SettingSource.ApplicationAutomation,
            SettingValue.Raw(90));

        Assert(failed.Outcome == SettingWriteOutcome.Failed,
            $"写入失败必须如实返回，实际 {failed.Outcome}。");
        Assert(!string.IsNullOrWhiteSpace(failed.Message), "失败必须带原因，供界面显示。");
        Assert(!failed.Succeeded, "失败不得被当作成功。");

        dispatcher.Outcome = null;
        var recovered = await coordinator.PublishCandidateAsync(
            BrightnessA,
            SettingSource.ApplicationAutomation,
            SettingValue.Raw(30));

        Assert(recovered.Outcome == SettingWriteOutcome.Applied, "后续写入应正常进行。");
        Assert(dispatcher.Writes.Last().Value.TryGetRaw(out var raw) && raw == 30,
            "恢复后应写入新的胜出值。");
    }

    public static async Task OutputOverrideIsAppliedAfterTheWinnerAndNeverWins()
    {
        var dispatcher = new RecordingDispatcher();
        var coordinator = new SettingCoordinator(dispatcher);

        await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.ApplicationAutomation, SettingValue.Raw(50));
        await coordinator.SetOutputOverrideAsync(BrightnessA, OutputOverride.BrightnessPercent(20));

        var resolved = Require(coordinator, BrightnessA);
        Assert(resolved.WinnerSource == SettingSource.ApplicationAutomation,
            $"覆盖不得改变胜出者，实际 {resolved.WinnerSource}。");
        Assert(resolved.IsOverridden, "覆盖后最终输出应与基础目标不同。");
        Assert(resolved.OutputValue?.TryGetPercent(out var percent) == true && percent == 20,
            "最终输出应为覆盖的亮度百分比。");
        Assert(dispatcher.Writes.Last().Source == SettingSource.ApplicationAutomation,
            "写入仍以胜出来源执行。");
        Assert(dispatcher.Writes.Last().Value.TryGetPercent(out var written) && written == 20,
            "写入器收到的应是覆盖后的输出值。");
        var writesBeforeCurve = dispatcher.Writes.Count;

        // 曲线优先级低于应用自动化：加入曲线候选后胜出者不变，但输出覆盖仍在其之后生效。
        await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.Curve, SettingValue.Raw(30));

        var withCurve = Require(coordinator, BrightnessA);
        Assert(withCurve.WinnerSource == SettingSource.ApplicationAutomation,
            $"应用自动化应压住曲线，实际 {withCurve.WinnerSource}。");
        Assert(withCurve.IsOverridden, "覆盖不得因候选变化而失效。");
        Assert(withCurve.OutputValue?.TryGetPercent(out var curvePercent) == true && curvePercent == 20,
            "最终输出仍应为覆盖的亮度百分比。");
        // 输出值没有变化（仍是覆盖的 20%）：设备已经持有该值，不需要再写一次硬件。
        Assert(dispatcher.Writes.Count == writesBeforeCurve,
            "覆盖值未变时不得产生多余的硬件写入。");

        await coordinator.ClearOutputOverrideAsync(BrightnessA);
        var cleared = Require(coordinator, BrightnessA);
        Assert(!cleared.IsOverridden, "清除覆盖后应回到基础目标。");
        Assert(cleared.BaseTarget?.TryGetRaw(out var appRaw) == true && appRaw == 50,
            "清除覆盖后应回到应用自动化的基础目标值。");
        Assert(dispatcher.Writes.Last().Source == SettingSource.ApplicationAutomation,
            "回落到基础目标时写入应以新的胜出来源执行。");
        Assert(dispatcher.Writes.Last().Value.TryGetRaw(out var clearedWritten) && clearedWritten == 50,
            "写入器收到的应是应用自动化的基础目标值 50。");
    }

    public static async Task RemovingTheLastCandidateWritesNothing()
    {
        var dispatcher = new RecordingDispatcher();
        var coordinator = new SettingCoordinator(dispatcher);

        await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.ApplicationAutomation, SettingValue.Raw(10));
        var result = await coordinator.RemoveCandidateAsync(BrightnessA, SettingSource.ApplicationAutomation);

        Assert(result.Outcome == SettingWriteOutcome.NoCandidate,
            $"没有候选时应返回 NoCandidate，实际 {result.Outcome}。");
        Assert(!result.Succeeded, "没有候选不得被当作成功。");
        Assert(dispatcher.Writes.Count == 1, "撤销最后一个候选不得再写设备。");
    }

    public static async Task ReplacingWithAnEmptyCandidateSetClearsTheSource()
    {
        var dispatcher = new RecordingDispatcher();
        var coordinator = new SettingCoordinator(dispatcher);

        await coordinator.ReplaceSourceCandidatesAsync(
            MonitorA,
            SettingSource.ApplicationAutomation,
            new List<SettingCandidate>
            {
                new(BrightnessA, SettingValue.Raw(90)),
                new(ContrastA, SettingValue.Raw(40)),
            });
        var writesAfterFirstReplace = dispatcher.Writes.Count;

        // 目标配置不存在时也要调用替换：空列表必须撤销该来源在这台显示器上的全部旧字段。
        var results = await coordinator.ReplaceSourceCandidatesAsync(
            MonitorA,
            SettingSource.ApplicationAutomation,
            new List<SettingCandidate>());

        Assert(results.Count == 2, $"空替换应覆盖两个旧键，实际 {results.Count} 个。");
        Assert(results[BrightnessA].Outcome == SettingWriteOutcome.NoCandidate,
            "无低优先级候选时应返回 NoCandidate。");
        Assert(!coordinator.TryGetResolved(BrightnessA, out var brightness) || !brightness.HasCandidate,
            "亮度不得残留候选。");
        Assert(!coordinator.TryGetResolved(ContrastA, out var contrast) || !contrast.HasCandidate,
            "对比度不得残留候选。");
        Assert(dispatcher.Writes.Count == writesAfterFirstReplace, "空替换不得再写设备。");
    }

    public static async Task DisablingAutomationFallsBackToCurve()
    {
        var dispatcher = new RecordingDispatcher();
        var coordinator = new SettingCoordinator(dispatcher);

        await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.Curve, SettingValue.Raw(20));
        await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.ApplicationAutomation, SettingValue.Raw(90));

        var removed = await coordinator.RemoveSourceCandidatesAsync(SettingSource.ApplicationAutomation);

        Assert(removed.Count == 1 && removed[0] == BrightnessA,
            "关闭自动化应撤销该键的自动化候选。");
        var resolved = Require(coordinator, BrightnessA);
        Assert(resolved.WinnerSource == SettingSource.Curve,
            $"自动化撤销后应由曲线接管，实际 {resolved.WinnerSource}。");
        Assert(resolved.BaseTarget?.TryGetRaw(out var raw) == true && raw == 20,
            "接管后应写入曲线的最新目标值。");
        Assert(dispatcher.Writes.Last(pair => pair.Key == BrightnessA).Value.TryGetRaw(out var written) && written == 20,
            "最后一个写入值应为曲线值 20。");

        var removedCurve = await coordinator.RemoveCandidateAsync(BrightnessA, SettingSource.Curve);
        Assert(removedCurve.Outcome == SettingWriteOutcome.NoCandidate,
            "撤销最后一个自动化候选应返回 NoCandidate，不得合成手动回退。");
    }

    public static async Task AutomationWithoutFallbackLeavesNoCandidate()
    {
        var dispatcher = new RecordingDispatcher();
        var coordinator = new SettingCoordinator(dispatcher);

        await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.ApplicationAutomation, SettingValue.Raw(90));
        var writesBeforeRemoval = dispatcher.Writes.Count;

        var removed = await coordinator.RemoveSourceCandidatesAsync(SettingSource.ApplicationAutomation);

        Assert(removed.Count == 1, "应撤销该自动化候选。");
        Assert(!coordinator.TryGetResolved(BrightnessA, out var resolved) || !resolved.HasCandidate,
            "没有其它自动化来源时不得残留候选，也不得伪造手动基线。");
        Assert(dispatcher.Writes.Count == writesBeforeRemoval, "无候选时不得再写设备。");
    }

    public static async Task DisplayModeCandidateIsRemovedWithItsSource()
    {
        var dispatcher = new RecordingDispatcher();
        var coordinator = new SettingCoordinator(dispatcher);

        await coordinator.PublishCandidateAsync(ModeA, SettingSource.ApplicationAutomation, Mode1080);
        Assert(Require(coordinator, ModeA).WinnerSource == SettingSource.ApplicationAutomation,
            "显示模式候选应生效。");

        // 试用失败/取消/超时回滚时只撤销这一个键，不能影响其它设置。
        var removed = await coordinator.RemoveCandidateAsync(ModeA, SettingSource.ApplicationAutomation);

        Assert(removed.Outcome == SettingWriteOutcome.NoCandidate,
            $"撤销显示模式候选应返回 NoCandidate，实际 {removed.Outcome}。");
        Assert(!coordinator.TryGetResolved(ModeA, out var resolved) || !resolved.HasCandidate,
            "显示模式不得残留候选。");
        Assert(dispatcher.Writes.Count == 1, "撤销显示模式候选不得再写设备。");
    }

    public static async Task ManualOneShotWritesWithoutCandidateAndDoesNotBlockAutomation()
    {
        var dispatcher = new RecordingDispatcher();
        var coordinator = new SettingCoordinator(dispatcher);

        await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.ApplicationAutomation, SettingValue.Raw(50));
        var writesAfterAutomation = dispatcher.Writes.Count;

        var manual = await coordinator.SubmitManualAsync(BrightnessA, SettingValue.Raw(30));

        Assert(manual.Outcome == SettingWriteOutcome.Applied, "手动命令应立即直写设备。");
        Assert(dispatcher.Writes.Last().Source == SettingSource.Manual,
            "手动写入应以 Manual 来源调用写入器。");
        Assert(dispatcher.Writes.Count == writesAfterAutomation + 1,
            "手动命令不得留下额外写入。");
        Assert(!coordinator.TryGetCandidate(BrightnessA, SettingSource.Manual, out _),
            "手动命令不得登记为候选。");
        Assert(Require(coordinator, BrightnessA).WinnerSource == SettingSource.ApplicationAutomation,
            "手动命令不得改变当前自动化胜出者。");

        // 下一次自动化事件的目标与上一次自动化目标相同；手动写入已作废已应用值缓存，
        // 因此仍必须重新下发，不能被误判为 Unchanged。
        var next = await coordinator.PublishCandidateAsync(
            BrightnessA,
            SettingSource.ApplicationAutomation,
            SettingValue.Raw(50));

        Assert(next.Outcome == SettingWriteOutcome.Applied,
            $"手动写入后的自动化刷新应重新下发，实际 {next.Outcome}。");
        Assert(dispatcher.Writes.Last().Value.TryGetRaw(out var raw) && raw == 50,
            "自动化刷新应把设备值重新写回 50。");
    }

    public static async Task ManualWriteFailureStillInvalidatesAutomationCache()
    {
        var dispatcher = new RecordingDispatcher { Outcome = (_, _) => SettingWriteOutcome.Failed };
        var coordinator = new SettingCoordinator(dispatcher);

        await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.ApplicationAutomation, SettingValue.Raw(50));
        var manual = await coordinator.SubmitManualAsync(BrightnessA, SettingValue.Raw(30));

        Assert(manual.Outcome == SettingWriteOutcome.Failed, "手动写入失败必须如实返回。");

        dispatcher.Outcome = null;
        var next = await coordinator.PublishCandidateAsync(
            BrightnessA,
            SettingSource.ApplicationAutomation,
            SettingValue.Raw(50));

        Assert(next.Outcome == SettingWriteOutcome.Applied,
            $"手动失败后的自动化刷新仍应重新下发，实际 {next.Outcome}。");
    }

    public static async Task ManualSourceCannotEnterArbitration()
    {
        var coordinator = new SettingCoordinator(new RecordingDispatcher());

        await AssertThrowsAsync<ArgumentException>(() =>
            coordinator.PublishCandidateAsync(BrightnessA, SettingSource.Manual, SettingValue.Raw(10)));
        await AssertThrowsAsync<ArgumentException>(() =>
            coordinator.ReplaceSourceCandidatesAsync(
                MonitorA,
                SettingSource.Manual,
                new[] { new SettingCandidate(BrightnessA, SettingValue.Raw(10)) }));
        await AssertThrowsAsync<ArgumentException>(() =>
            coordinator.RemoveCandidateAsync(BrightnessA, SettingSource.Manual));
    }

    public static async Task OutputOverrideWithoutBaseCandidateReturnsNoCandidate()
    {
        var dispatcher = new RecordingDispatcher();
        var coordinator = new SettingCoordinator(dispatcher);

        var result = await coordinator.SetOutputOverrideAsync(BrightnessA, OutputOverride.BrightnessPercent(20));

        Assert(result.Outcome == SettingWriteOutcome.NoCandidate,
            $"只有输出覆盖时不得解引用空胜者，实际 {result.Outcome}。");
        Assert(!result.Succeeded, "没有基础候选不得被当作成功。");
        Assert(dispatcher.Writes.Count == 0, "没有基础候选时不得派发硬件写入。");
        Assert(!coordinator.TryGetResolved(BrightnessA, out _), "不应留下仲裁结果。");
    }

    /// <summary>
    /// 替换候选并做显示模式试用时，试用失败（取消/超时/失败）必须恢复该来源此前已确认的值。
    /// </summary>
    public static async Task FailedTrialRestoresThePreviousCandidate()
    {
        var dispatcher = new RecordingDispatcher
        {
            Outcome = (_, value) =>
                value.TryGetDisplayMode(out var mode) && mode.Width == 2560
                    ? SettingWriteOutcome.Failed
                    : SettingWriteOutcome.Applied,
        };
        var coordinator = new SettingCoordinator(dispatcher);

        await coordinator.PublishCandidateAsync(ModeA, SettingSource.ApplicationAutomation, Mode1080);
        Assert(dispatcher.Writes.Last().Value.TryGetDisplayMode(out var first) && first.Width == 1920,
            "首个显示模式应先写到设备上。");

        var results = await coordinator.ReplaceSourceCandidatesAsync(
            MonitorA,
            SettingSource.ApplicationAutomation,
            new[] { new SettingCandidate(ModeA, Mode1440) });

        Assert(results[ModeA].Outcome == SettingWriteOutcome.Failed,
            "试用失败必须如实返回失败，不得伪装成功。");
        var resolved = Require(coordinator, ModeA);
        Assert(resolved.WinnerSource == SettingSource.ApplicationAutomation,
            $"试用失败后应由该来源此前已确认的值继续生效，实际 {resolved.WinnerSource}。");
        Assert(resolved.BaseTarget?.TryGetDisplayMode(out var restored) == true && restored.Width == 1920,
            "应恢复此前已确认的 1920 模式。");
        Assert(dispatcher.Writes.Last().Value.TryGetDisplayMode(out var last) && last.Width == 1920,
            "回滚必须真的把旧值写回设备，而不是只改仲裁结果。");
    }

    /// <summary>
    /// 该来源此前没有候选时，失败的试用必须撤销新候选，不得伪造手动回退。
    /// </summary>
    public static async Task FailedTrialWithoutPreviousCandidateLeavesNoCandidate()
    {
        var dispatcher = new RecordingDispatcher
        {
            Outcome = (_, value) =>
                value.TryGetDisplayMode(out var mode) && mode.Width == 2560
                    ? SettingWriteOutcome.Failed
                    : SettingWriteOutcome.Applied,
        };
        var coordinator = new SettingCoordinator(dispatcher);

        var results = await coordinator.ReplaceSourceCandidatesAsync(
            MonitorA,
            SettingSource.ApplicationAutomation,
            new[] { new SettingCandidate(ModeA, Mode1440) });

        Assert(results[ModeA].Outcome == SettingWriteOutcome.Failed, "试用失败必须如实返回失败。");
        Assert(!coordinator.TryGetResolved(ModeA, out var resolved) || !resolved.HasCandidate,
            "没有旧候选可恢复时不得残留候选，也不得伪造手动基线。");
        Assert(dispatcher.Writes.Count == 1, "失败试用只应产生一次失败的硬件写入。");
    }

    /// <summary>跨显示器撤销某来源：只影响该显示器，其它显示器的候选保持不变。</summary>
    public static async Task RemovingOneMonitorSourceKeepsOtherMonitors()
    {
        var dispatcher = new RecordingDispatcher();
        var coordinator = new SettingCoordinator(dispatcher);

        await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.Curve, SettingValue.Raw(30));
        await coordinator.PublishCandidateAsync(BrightnessB, SettingSource.Curve, SettingValue.Raw(40));

        var removed = await coordinator.RemoveSourceCandidatesAsync(MonitorA, SettingSource.Curve);

        Assert(removed.Count == 1 && removed[0].Equals(BrightnessA),
            "撤销必须只返回该显示器上被撤销的键。");
        Assert(coordinator.TryGetResolved(BrightnessB, out var kept) && kept.WinnerSource == SettingSource.Curve,
            "另一台显示器的曲线候选不得被牵连。");
        Assert(!coordinator.TryGetResolved(BrightnessA, out var cleared) || !cleared.HasCandidate,
            "该显示器的曲线撤销后不得残留候选或合成手动值。");
    }

    /// <summary>高优先级来源仍拥有该键时，撤销被压住的曲线候选不得产生写入。</summary>
    public static async Task CurveRemovalUnderAHigherSourceWritesNothing()
    {
        var dispatcher = new RecordingDispatcher();
        var coordinator = new SettingCoordinator(dispatcher);

        await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.ApplicationAutomation, SettingValue.Raw(90));
        await coordinator.PublishCandidateAsync(BrightnessA, SettingSource.Curve, SettingValue.Raw(20));
        var writesBeforeRemoval = dispatcher.Writes.Count;

        var removed = await coordinator.RemoveCandidateAsync(BrightnessA, SettingSource.Curve);

        Assert(removed.Outcome == SettingWriteOutcome.Unchanged,
            $"高优先级仍生效时撤销曲线应返回 Unchanged，实际 {removed.Outcome}。");
        Assert(dispatcher.Writes.Count == writesBeforeRemoval,
            "高优先级输出未变化时不应为撤销曲线写设备。");
        Assert(Require(coordinator, BrightnessA).WinnerSource == SettingSource.ApplicationAutomation,
            "应用自动化应继续生效。");
    }

    private static ResolvedSetting Require(SettingCoordinator coordinator, SettingKey key)
    {
        Assert(coordinator.TryGetResolved(key, out var resolved), $"缺少 {key} 的仲裁结果。");
        return resolved;
    }

    private static async Task AssertThrowsAsync<TException>(Func<Task> action)
        where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException)
        {
            return;
        }
        catch (Exception other)
        {
            throw new InvalidOperationException(
                $"期望 {typeof(TException).Name}，实际 {other.GetType().Name}。", other);
        }

        throw new InvalidOperationException($"期望 {typeof(TException).Name}，但没有抛出异常。");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>记录写入并按需返回失败的调度器替身。</summary>
    private sealed class RecordingDispatcher : ISettingWriteDispatcher
    {
        public List<(SettingKey Key, SettingSource Source, SettingValue Value)> Writes { get; } = new();

        public Func<SettingKey, SettingValue, SettingWriteOutcome>? Outcome { get; set; }

        public Task<SettingWriteResult> DispatchAsync(
            SettingKey key,
            SettingSource source,
            SettingValue value,
            CancellationToken cancellationToken = default)
        {
            Writes.Add((key, source, value));
            var outcome = Outcome?.Invoke(key, value) ?? SettingWriteOutcome.Applied;
            return Task.FromResult(new SettingWriteResult(
                outcome,
                outcome == SettingWriteOutcome.Failed ? "模拟写入失败。" : null,
                value));
        }
    }
}