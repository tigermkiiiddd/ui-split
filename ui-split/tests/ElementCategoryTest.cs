using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using SpritePipeline.Core.Agent;
using SpritePipeline.Core.UiSplit;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// 元素分类的单源口径（§13/§16/§18）：合法值表 <see cref="ElementCategories"/> 是唯一出处；
/// 写入校验拒绝表外值、schema enum 与 skill 分类表都必须与它逐项一致（防声明/实现/文档漂移）。
/// </summary>
public class ElementCategoryTest
{
    static readonly string[] Expected =
    {
        "text", "dynamic_text", "dynamic_number", "art_text", "icon", "ui",
        "panel", "character", "avatar", "progress", "other",
    };

    static JsonElement El(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void CodeList_IsTheElevenDocumentedValues()
    {
        Assert.Equal(Expected, ElementCategories.All);
        Assert.Equal(ElementCategories.Other, "other");
    }

    [Theory]
    [InlineData("UI_Bar")]
    [InlineData("AvatarFrame")]
    [InlineData("CharacterPortrait")]
    [InlineData("")]
    [InlineData("Text")]
    public void UnknownCategory_IsRejected_AndNamesTheValidList(string bad)
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            UiSplitService.CategoryArg(El($"{{\"category\":{JsonSerializer.Serialize(bad)}}}")));
        Assert.Contains($"\"{bad}\"", ex.Message);
        foreach (var v in Expected) Assert.Contains(v, ex.Message);
    }

    [Fact]
    public void NonStringCategory_IsRejected()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => UiSplitService.CategoryArg(El("{\"category\":3}")));
        Assert.Contains("number", ex.Message);
    }

    [Fact]
    public void EachOfTheElevenValues_IsAccepted()
    {
        foreach (var v in Expected)
            Assert.Equal(v, UiSplitService.CategoryArg(El($"{{\"category\":\"{v}\"}}")));
    }

    [Fact]
    public void MissingOrNullCategory_ReturnsNull_SoAddDefaultsToOther()
    {
        Assert.Null(UiSplitService.CategoryArg(El("{\"name\":\"x\"}")));
        Assert.Null(UiSplitService.CategoryArg(El("{\"category\":null}")));
    }

    [Fact]
    public void Schema_AddAndUpdate_CategoryEnum_EqualsCodeList()
    {
        var fn = AgentToolSchema.GetFunction("ui_split_plan");
        Assert.NotNull(fn);
        var root = JsonSerializer.SerializeToElement(fn);
        var props = root.GetProperty("parameters").GetProperty("properties");
        foreach (var branch in new[] { "add", "update" })
        {
            var catEnum = props.GetProperty(branch).GetProperty("items").GetProperty("properties")
                .GetProperty("category").GetProperty("enum")
                .EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Equal(ElementCategories.All, catEnum);
        }
    }

    [Fact]
    public void SkillCategoryTable_EqualsCodeList()
    {
        var md = Path.Combine(UiSplitRoot(), "config", "agent_skills", "ui-split-pipeline", "ref", "02-element-categories.md");
        var values = File.ReadAllLines(md)
            .Select(l => Regex.Match(l, @"^\|[^|]*\|\s*`([a-z_]+)`\s*\|"))
            .Where(m => m.Success && m.Groups[1].Value != "category") // 表头行
            .Select(m => m.Groups[1].Value)
            .ToList();
        Assert.Equal(ElementCategories.All, values);
    }

    static string UiSplitRoot()
    {
        for (var probe = new DirectoryInfo(Path.GetDirectoryName(typeof(ElementCategoryTest).Assembly.Location)!);
             probe != null;
             probe = probe.Parent)
        {
            var candidate = Path.GetFullPath(Path.Combine(probe.FullName, "ui-split"));
            if (Directory.Exists(Path.Combine(candidate, "server"))
                && Directory.Exists(Path.Combine(candidate, "config", "agent_skills")))
                return candidate;
            if (Directory.Exists(Path.Combine(probe.FullName, "server"))
                && Directory.Exists(Path.Combine(probe.FullName, "config", "agent_skills")))
                return probe.FullName;
        }
        throw new InvalidOperationException("找不到 ui-split 应用根");
    }
}
