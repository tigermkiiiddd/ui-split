using System.Threading;

namespace SpritePipeline.Core.Tasks;

/// <summary>一次生成任务的状态对象。线程安全读(用 lock 保护状态字段)。
/// 帧级预览（TaskFramePreview）只服务本地批处理通道（抠图/像素化），ui-split 不移植。</summary>
public sealed class GenerateTask
{
    readonly object _lock = new();
    TaskStatus _status = TaskStatus.Pending;
    string? _error;
    GenerateRecord? _record;

    public string TaskId { get; }
    public CancellationTokenSource Cts { get; } = new();

    public GenerateTask(string taskId) { TaskId = taskId; }

    public TaskStatus Status { get { lock (_lock) return _status; } }
    public string? Error { get { lock (_lock) return _error; } }
    public GenerateRecord? Record { get { lock (_lock) return _record; } }

    /// <summary>Submit 时挂上草稿记录(全部请求参数);后续状态迁移在这同一份上更新落盘。</summary>
    public void AttachDraft(GenerateRecord draft) { lock (_lock) _record = draft; }

    public void MarkRunning() { lock (_lock) _status = TaskStatus.Running; }
    /// <summary>回到排队相位(厂商 QUEUED):任务式通道轮询中按厂商相位回同步用。</summary>
    public void MarkPending() { lock (_lock) _status = TaskStatus.Pending; }
    public void MarkDownloading() { lock (_lock) _status = TaskStatus.Downloading; }
    public void MarkDone(GenerateRecord record) { lock (_lock) _status = TaskStatus.Done; _record = record; }
    public void MarkFailed(string error) { lock (_lock) { _status = TaskStatus.Failed; _error = error; } }
    public void MarkCancelled() { lock (_lock) _status = TaskStatus.Cancelled; }

    /// <summary>手动重试复位:清终态与错误回 Running——凭持久化 providerTaskId 重挂轮询前调用
    /// （任务式通道专属;同步通道无厂商 id 可续跑,只能重新生成新任务）。</summary>
    public void ResetForResume() { lock (_lock) { _status = TaskStatus.Running; _error = null; } }
}
