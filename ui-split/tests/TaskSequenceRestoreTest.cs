using System;
using System.IO;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Store;
using UiSplitServer.Db;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// 恢复带入的 task_&lt;n&gt; 必须把任务序号推过 n：否则重部署后库内序号从 0 重来，
/// 新任务会分到 task_1 并撞上恢复进来的同名变体（variant id 嵌着 taskId）。
/// </summary>
public class TaskSequenceRestoreTest
{
    [Fact]
    public void Saving_restored_task_advances_sequence_past_it()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ui-split-taskseq-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var assets = new AssetStore(db, Path.Combine(dir, "assets"));

            // 全新库：序号为 0，恢复进来的是旧进程的 task_1 产物
            var restored = assets.Save("scr_a", "scr_a", "task_1", 0, new byte[] { 1 }, "png");

            // 之后的新任务必须拿到越过 1 的序号，而不是 task_1
            var next = ((IStudioStore)db).AllocateTaskSequence();
            Assert.True(next > 1, $"新任务序号 {next} 撞上了已恢复的 task_1");

            var fresh = assets.Save("scr_a", "scr_a", "task_" + next, 0, new byte[] { 2 }, "png");
            Assert.NotEqual(restored.ToString(), fresh.ToString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
