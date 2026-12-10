using System;
using System.Collections.Generic;
using System.Linq;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 元素分类的合法值表（单源，§13/§18）：写入校验（ui_split_plan add/update）与工具 schema 的 enum 都从这里取。
/// 每类的含义与处理方式见 ui-split skill `ref/02-element-categories.md`（测试读该表核对与这里一致）；
/// 处理判定分别在 <see cref="CutoutPromptRules"/>（抠图/文字）与 <see cref="UiSplitRoles"/>（取哪一部分）。
/// 缺省 = <see cref="Other"/>（按图片元素抠，name 写清是什么）。
/// </summary>
public static class ElementCategories
{
    /// <summary>缺省分类：说不清是什么时用它。</summary>
    public const string Other = "other";

    /// <summary>全部合法分类（顺序即 schema enum 顺序）。</summary>
    public static readonly IReadOnlyList<string> All = new[]
    {
        "text", "dynamic_text", "dynamic_number", "art_text", "icon", "ui",
        "panel", "character", "avatar", "progress", Other,
    };

    public static bool IsKnown(string? category) => category != null && All.Contains(category, StringComparer.Ordinal);
}
