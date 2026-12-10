using System;

namespace SpritePipeline.Core.Store;

/// <summary>
/// 新建任务记录时 taskId 已存在于共享库。taskId 由库原子分配、全进程唯一，撞号只能是分配机制被绕过或库被外部改坏——
/// 必须响亮失败，绝不覆盖那条既有记录（它属于另一个任务，其变体 id 嵌着同一个 taskId）。
/// </summary>
public sealed class TaskIdConflictException : InvalidOperationException
{
    public string TaskId { get; }

    public TaskIdConflictException(string taskId)
        : this(taskId, inner: null)
    {
    }

    public TaskIdConflictException(string taskId, Exception? inner)
        : base($"任务 id {taskId} 已存在于任务库，拒绝覆盖既有记录（taskId 必须由库原子分配、全进程唯一）", inner)
    {
        TaskId = taskId;
    }
}
