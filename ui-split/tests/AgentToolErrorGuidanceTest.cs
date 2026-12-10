using System.Text.Json;
using System.Threading.Tasks;
using SpritePipeline.Core.Agent;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// agent 工具报错的文本口径：错误原文保留前导短语，并说清出错的是什么。
/// 注：并非每条报错都能在此单测覆盖（多数需要完整 UiSplitService 装配），这里只锁可低成本触发的一条。
/// </summary>
public class AgentToolErrorGuidanceTest
{
    static string ErrorOf(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        return doc.RootElement.GetProperty("error").GetString() ?? "";
    }

    [Fact]
    public async Task UiSplitStatus_WithoutService_ReportsDeployWiringError()
    {
        // 未装配 UiSplitService 时，ui_split_status 直接报装配缺失（部署问题，与 screenId 无关）。
        var tools = new AgentTools();
        var result = await tools.ExecuteAsync("ui_split_status", "{\"screenId\":\"scr_nope\"}");

        var error = ErrorOf(result);
        Assert.StartsWith("拆 UI 服务未装配", error);
    }
}
