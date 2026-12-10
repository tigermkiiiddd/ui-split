using System.Text.RegularExpressions;

namespace SpritePipeline.Core.Store;

/// <summary>
/// 恢复/导入带入的 task_&lt;n&gt; 把任务序号推过 n（只增不减）。资产 id 与作业里的任务号（尝试、重建步骤）共用这一个解析口径。
/// 非 task_&lt;n&gt; 形（如 ref_ 内容寻址）不占序号，忽略。
/// </summary>
public static class TaskIdSequence
{
    static readonly Regex Pattern = new(@"^task_(\d+)$");

    public static void AdvancePast(IStudioStore store, string? taskId)
    {
        if (taskId == null) return;
        var match = Pattern.Match(taskId);
        if (match.Success) store.AdvanceTaskSequenceTo(long.Parse(match.Groups[1].Value));
    }
}
