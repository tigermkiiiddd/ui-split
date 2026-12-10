using System.Linq;
using System.Threading;
using SpritePipeline.Core.Server;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// EventHub.Drain 的 tasks 相邻合并键回归：不同屏（screenId 走 CanvasId 位）的事件不得互相吞掉；同屏同任务相邻才合并。
/// </summary>
public class EventHubDrainTest
{
    [Fact]
    public void Drain_KeepsAdjacentTasksEventsForDifferentScreens()
    {
        var hub = new EventHub();
        using var sub = hub.Subscribe(0, null, out _, out _);
        hub.Publish("tasks", null, "screenA", taskId: "t1");
        hub.Publish("tasks", null, "screenB", taskId: "t1");

        var list = sub.Drain();
        Assert.Equal(2, list.Count);
        Assert.Equal(new[] { "screenA", "screenB" }, list.Select(e => e.CanvasId).ToArray());
    }

    [Fact]
    public void Drain_CoalescesAdjacentTasksEventsForSameScreenAndTask()
    {
        var hub = new EventHub();
        using var sub = hub.Subscribe(0, null, out _, out _);
        hub.Publish("tasks", null, "screenA", taskId: "t1");
        hub.Publish("tasks", null, "screenA", taskId: "t1");

        var list = sub.Drain();
        Assert.Single(list);
        Assert.Equal(2, list[0].Seq);
    }
}
