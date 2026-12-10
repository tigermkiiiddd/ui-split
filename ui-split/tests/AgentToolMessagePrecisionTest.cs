using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SpritePipeline.Core.Agent;
using SpritePipeline.Core.UiSplit;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// agent 面向的工具报错与结果口径（精确到字段）：
/// 1) bbox 存在但形状不对：说清收到什么（kind + 原文）与要的对象形状；缺字段时点名字段；缺 bbox 仍说「缺 bbox」；
/// 2) 未识别的元素字段（如 class）明确报告，不静默丢弃；
/// 3) 提交类工具结果带 submitted=true 与统一的「提交 ≠ 成功」口径。
/// 判定函数均为公开静态（与生产同一份实现），不起整服务。
/// </summary>
public class AgentToolMessagePrecisionTest
{
    static JsonElement El(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    static string ErrorOf(string json, string who = "elements 里「顶部导航栏」")
    {
        var ex = Assert.Throws<InvalidOperationException>(() => UiSplitService.ReadBboxOrThrow(El(json), who));
        return ex.Message;
    }

    [Fact]
    public void ArrayBbox_SaysReceivedArrayAndExpectedObjectShape()
    {
        var msg = ErrorOf("{\"name\":\"顶部导航栏\",\"class\":\"x\",\"bbox\":[0,0,1920,90]}");

        Assert.Contains("收到数组 [0,0,1920,90]", msg);
        Assert.Contains("{\"x\":0,\"y\":0,\"w\":1920,\"h\":90}", msg);
        Assert.DoesNotContain("缺 bbox", msg);
    }

    [Fact]
    public void ObjectBboxMissingH_NamesTheMissingField()
    {
        var msg = ErrorOf("{\"name\":\"顶部导航栏\",\"bbox\":{\"x\":0,\"y\":0,\"w\":1920}}");

        Assert.Contains("缺字段 h", msg);
        Assert.DoesNotContain("缺字段 x", msg);
        Assert.DoesNotContain("缺字段 w", msg);
        Assert.DoesNotContain("缺 bbox", msg);
    }

    [Fact]
    public void ObjectBboxFieldWrongType_NamesFieldAndReceivedType()
    {
        var msg = ErrorOf("{\"bbox\":{\"x\":0,\"y\":0,\"w\":\"1920\",\"h\":90}}");

        Assert.Contains("字段 w 不是数字", msg);
        Assert.Contains("收到字符串 \"1920\"", msg);
    }

    [Fact]
    public void MissingBbox_StillSaysMissing()
    {
        var msg = ErrorOf("{\"name\":\"顶部导航栏\",\"category\":\"nav\"}");

        Assert.Contains("缺 bbox", msg);
        Assert.Contains("elements 里「顶部导航栏」", msg);
    }

    [Fact]
    public void NullBbox_ReportsNullNotSilentlyAccepted()
    {
        var msg = ErrorOf("{\"bbox\":null}");

        Assert.Contains("收到 null", msg);
    }

    [Fact]
    public void LongRawBbox_IsTruncated()
    {
        var nums = string.Join(",", Enumerable.Range(0, 60));
        var msg = ErrorOf("{\"bbox\":[" + nums + "]}");

        Assert.Contains("收到数组 [0,1,2", msg);
        Assert.Contains("…", msg);
        Assert.True(msg.Length < 400, "错误句过长，原文没有截断");
    }

    [Fact]
    public void ValidBbox_ReadsWithoutError()
    {
        var b = UiSplitService.ReadBboxOrThrow(El("{\"bbox\":{\"x\":3,\"y\":4,\"w\":10,\"h\":20}}"), "elements");

        Assert.Equal(3, b.X);
        Assert.Equal(4, b.Y);
        Assert.Equal(10, b.W);
        Assert.Equal(20, b.H);
    }

    [Fact]
    public void BboxExtraKey_IsRejected_AndPointsElementFieldsToElementLevel()
    {
        var msg = ErrorOf("{\"name\":\"头像外框\",\"bbox\":{\"x\":48,\"y\":32,\"w\":64,\"h\":64,\"z\":11}}", "新增元素「头像外框」");
        Assert.Contains("bbox 里只能有 x/y/w/h", msg);
        Assert.Contains("\"z\" 是元素字段，写在元素上", msg);
    }

    [Fact]
    public void SubmittedNote_SaysSubmissionIsNotSuccess()
    {
        Assert.Contains("只代表已提交排队", AgentTools.SubmittedNote);
        Assert.Contains("不代表生成成功", AgentTools.SubmittedNote);
    }
}
