using System;
using System.Text.Json.Nodes;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// <c>screens.layout_json</c> 的唯一读写入口（§18 单一实现）：强类型 <see cref="MossLayoutDoc"/>
/// （左上原点像素 <c>rect:{x,y,w,h}</c> + 稳定元素 <c>id</c>）。
///
/// 彻底移除无类型 <c>JsonObject</c> 与草稿 <c>bbox:[x1,y1,x2,y2]</c> 逻辑；
/// 模型输入形态（中心原点 <c>yxyx</c> + 白名单 6 键）由 <see cref="SpritePipeline.Core.Providers.MossLayoutTranslator.ToModelJson"/> 单点机械翻译产出。
/// 生图簿记（最近任务/产物/提交原文）不在这里，见 <see cref="SpritePipeline.Core.Store.ScreenGenerateState"/>。
/// </summary>
public static class ScreenLayout
{
    /// <summary>空版面（还没有任何生图意图）。</summary>
    public static MossLayoutDoc Empty() => MossLayoutDoc.Empty();

    /// <summary>
    /// 读版面。库里为空 = 空版面；存了但不合法（非 JSON / 不是合法 MossLayoutDoc）= 直接抛错、说清哪里不对。
    /// 不静默兜成空版面（§20 不吞错）；读出自动规范化补齐缺省 id。
    /// </summary>
    public static MossLayoutDoc Read(string? json) => MossLayoutDoc.Read(json);

    /// <summary>序列化为 camelCase 紧凑单行 JSON（中文直出，不转义 <c>\uXXXX</c>）。</summary>
    public static string Serialize(MossLayoutDoc doc) => MossLayoutDoc.Serialize(doc);

    /// <summary>
    /// 判定一份 JSON 节点是否是合法 <see cref="MossLayoutDoc"/>。合法返回 null；否则返回精确错误句。
    /// 路由写入与读取共用这一处判据。
    /// </summary>
    public static string? ProblemOf(JsonNode? node) => MossLayoutDoc.ProblemOf(node);

    /// <summary>返回修改画布尺寸后的新 <see cref="MossLayoutDoc"/>（纯函数，不改原对象）。</summary>
    public static MossLayoutDoc SetCanvas(MossLayoutDoc doc, int w, int h)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (w < 0 || h < 0)
            throw new InvalidOperationException($"画布尺寸不能为负：收到 {w}x{h}");
        return doc with { Width = w, Height = h };
    }
}
