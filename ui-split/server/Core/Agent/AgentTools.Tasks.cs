using System;
using System.Text.Json;

namespace SpritePipeline.Core.Agent;

/// <summary>
/// ui_split_task_status：agent 自己查一次异步任务的成败（闹钟没响之前、或用户追问时）。
/// 宿主注入 <see cref="GetTaskStatus"/>：租户守卫在宿主一侧（它持有 Db 与租户），这里只做参数与应答形状。
/// </summary>
public sealed partial class AgentTools
{
    /// <summary>宿主注入：按 taskId 取任务状态视图；查不到或不属于本租户返回 null。</summary>
    public Func<string, object?>? GetTaskStatus { get; set; }

    string UiSplitTaskStatus(JsonElement args)
    {
        var taskId = RequireStr(args, "taskId").Trim();
        if (GetTaskStatus == null)
            throw new InvalidOperationException("任务状态查询未装配" + DeployIssue);
        var info = GetTaskStatus(taskId);
        if (info == null)
            return Err($"任务不存在：{taskId}。只能查本账号名下界面的任务，taskId 照提交时返回的原样带。");
        return Ok(new { ok = true, task = info });
    }
}
