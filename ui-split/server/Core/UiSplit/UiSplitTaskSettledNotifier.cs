using System;
using System.Linq;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Server;
using SpritePipeline.Core.Store;
using SpritePipeline.Core.Tasks;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 拆 UI 作业的任务终态联动（AGENTS §3）：生成任务进入终态后，若它是某个拆 UI 作业的尝试，
/// 向 SSE 播一条 scope=uisplit，前端据此失效回源作业列表与详情。
///
/// 作业行本身不因任务结束而变（进度从 tasks 现算），所以这里只做通知，不改作业状态。
/// ui-split 身份：任务记录带 ScreenId，按它列该 screen 的全部作业（不限版本：旧版本上的作业也可能仍有在途任务）。
/// </summary>
public sealed class UiSplitTaskSettledNotifier
{
    const string Module = "UiSplit";

    readonly IStudioStore _store;
    readonly EventHub _events;
    readonly Func<UiSplitService?> _service;

    /// <param name="service">
    /// 拆 UI 服务的解析器（应用里是懒装配的单例）。智能重建的移除步终态要经它推进（<see cref="UiSplitService.AdvanceRebuild"/>）。
    /// </param>
    public UiSplitTaskSettledNotifier(TaskRegistry tasks, IStudioStore store, EventHub events, Func<UiSplitService?> service)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        if (tasks == null) throw new ArgumentNullException(nameof(tasks));
        tasks.TaskSettled += OnTaskSettled;
    }

    void OnTaskSettled(GenerateRecord rec)
    {
        try { NotifyIfUiSplitTask(rec); }
        catch (Exception ex) { PipeLog.Error(Module, $"任务 {rec.TaskId} 终态联动失败: {ex.Message}", ex); }
    }

    /// <summary>
    /// 任务属于哪个拆 UI 作业就播哪个作业的 uisplit 事件。screen 范围 = 任务的 ScreenId；
    /// 只查该 screen 全部版本上的作业（不限当前版本：旧版本上的作业也可能仍有在途任务）。
    /// **从零出图的生图任务**（还没开作业）不挂在任何作业上：由 <see cref="UiSplitService.LandGeneratedVersion"/>
    /// 把成功的那张图落成新版本，再播 screens 事件（前端据此刷新版本列表）。
    /// </summary>
    public void NotifyIfUiSplitTask(GenerateRecord rec)
    {
        if (string.IsNullOrEmpty(rec.ScreenId)) return;
        // 先试着按「生图意图」落地（只认生图意图里记着的那个 taskId；不是生图任务立即返回 null）。
        if (_service() is { } generator && generator.LandGeneratedVersion(rec.ScreenId, rec.TaskId) is not null)
            PipeLog.Info(Module, $"任务 {rec.TaskId} 是生图任务，已落成新版本（screens）");

        var rows = _store.ListUiSplitJobs(rec.ScreenId);
        foreach (var row in rows)
        {
            var job = row.ToJob();
            if (!ReferencesTask(job, rec.TaskId)) continue;
            // 智能重建的移除步终态：先推进（写作业），再播事件，前端回源时看到的就是推进后的状态。
            if (job.Rebuilds.Any(r => r.Steps.Any(s => string.Equals(s.TaskId, rec.TaskId, StringComparison.Ordinal))))
            {
                if (_service() is { } svc) svc.AdvanceRebuild(rec.ScreenId, job.JobId, rec.TaskId);
                else PipeLog.Warn(Module, $"任务 {rec.TaskId} 是智能重建的移除步，但拆 UI 服务未装配，无法推进");
            }
            _events.Publish("uisplit", null, rec.ScreenId, taskId: job.JobId);
            PipeLog.Info(Module, $"任务 {rec.TaskId} 终态 → 作业 {job.JobId} 刷新（uisplit）");
        }
    }

    /// <summary>作业的元素尝试、作业级尝试或重建链是否挂着这个任务号。</summary>
    internal static bool ReferencesTask(UiSplitJob job, string taskId)
        => job.Elements.Any(e => e.Attempts.Any(a => string.Equals(a.TaskId, taskId, StringComparison.Ordinal)))
           || job.JobAttempts.Any(a => string.Equals(a.TaskId, taskId, StringComparison.Ordinal))
           || job.Rebuilds.Any(r => r.Steps.Any(s => string.Equals(s.TaskId, taskId, StringComparison.Ordinal)));
}
