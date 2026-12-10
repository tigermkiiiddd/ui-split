using System;
using System.Collections.Generic;
using System.Linq;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 抠图提示词的硬规则（唯一判定，§18）：agent 抠图（ui_split_extract）与人手「AI 移除拆图」
/// （/api/editor/remove-split）共用这里的空值判定；文字元素的分类与逐字包含检查也只在这里。
/// 纯函数、零引擎依赖（Core）。
/// </summary>
public static class CutoutPromptRules
{
    /// <summary>
    /// 普通文字分类（ref/02）：纯文本 text、动态文本 dynamic_text、动态数值 dynamic_number。
    /// 不抠图：路线是「ui_split_edit 移除（prompt 空）→ ui_split_text 建文字图层」，extract 直接拒绝。
    /// </summary>
    public static readonly IReadOnlySet<string> PlainTextCategories =
        new HashSet<string>(StringComparer.Ordinal) { "text", "dynamic_text", "dynamic_number" };

    /// <summary>
    /// 图片字分类（艺术字 art_text）：走抠图，清单必须登记原文 text，抠图提示词必须逐字包含原文。
    /// </summary>
    public static readonly IReadOnlySet<string> ImageTextCategories =
        new HashSet<string>(StringComparer.Ordinal) { "art_text" };

    /// <summary>是否普通文字（不抠图）。</summary>
    public static bool IsPlainTextCategory(string? category)
        => category != null && PlainTextCategories.Contains(category);

    /// <summary>是否图片字（抠图 + 逐字原文检查）。</summary>
    public static bool IsImageTextCategory(string? category)
        => category != null && ImageTextCategories.Contains(category);

    /// <summary>抠图提示词是否为空/空白（空 = 拒绝；移除提示词不走这里，可空）。</summary>
    public static bool IsBlank(string? cutoutPrompt)
        => string.IsNullOrWhiteSpace(cutoutPrompt);

    /// <summary>
    /// 把登记原文拆成逐行检查的行：按 \n 切，去掉行首尾空白（含 \r），空行丢弃。
    /// 只做切行，不做字形近似、不做归一化（「×12」与「x12」视为不同）。
    /// </summary>
    public static IReadOnlyList<string> TextLines(string text)
        => text.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();

    /// <summary>
    /// 抠图提示词里缺失的原文行（逐字 Ordinal 包含判定）。返回空 = 每一行都逐字出现，放行。
    /// 多行文本每行都要出现，换行位置不要求一致。
    /// </summary>
    public static IReadOnlyList<string> MissingTextLines(string text, string cutoutPrompt)
        => TextLines(text)
            .Where(line => !cutoutPrompt.Contains(line, StringComparison.Ordinal))
            .ToList();
}
