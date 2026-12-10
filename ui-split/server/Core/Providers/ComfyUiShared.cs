using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using SpritePipeline.Core.UiSplit;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// ComfyUI 工作流模板读写的共用工具（原是 ComfyUiVideoProvider 的 internal 静态段，
/// 提取成独立静态类，签名逐字保留）。节点定位**只认 class_type，不认 id**。
/// 本地 ComfyUI 图片 Provider 已随 ui-split 裁撤，存留的消费方是拆 UI 的贴回口径读取
/// （<see cref="UiSplit.UiSplitService.ReadRemoveSplitCropRestore"/>）。
/// </summary>
internal static class ComfyUiShared
{
    // ── 本地拆图链的固定口径（原魔搭拆图引擎随身常量，云通道拆除后归本地链） ──

    /// <summary>移除链提示词缺省：训练集 52/65 同串「移除图像中的绿色区域」，生产固定串零自由度。</summary>
    public const string RemovePromptDefault = "移除图像中的绿色区域";

    /// <summary>抠图链提示词必填（与 engine.ensure_cutout_trigger 的空白校验同口径；**不加触发词**——
    /// 自训 v9 LoRA 的训练字幕无触发词，已退役的第三方 LoRA 触发词也绝不能再回来）。
    /// 提示词原样透传：改写上游内容就是兜底补丁（§20），agent 写什么模型就读什么。</summary>
    public static string RequireCutoutPrompt(string? cutoutPrompt)
    {
        var trimmed = (cutoutPrompt ?? "").Trim();
        if (trimmed.Length == 0)
            throw new InvalidOperationException("抠图链提示词必填（CutoutPrompt 空 = 模型不知道抠什么）");
        return trimmed;
    }

    /// <summary>
    /// 遮罩区 = 拆层框四边外扩（GH_MaskCropV2 口径，与 web `expandCropBox` 逐位一致）：
    /// e = trunc(短边 × (factor−1))，每边各外扩 e，超出图边的部分截掉。factor=1 → 遮罩区 = 拆层框。
    /// 表达式顺序别改（浮点要与 Python int() / web 逐位一致）。送模型与贴回共用这一块（同一次计算，不另算第二份）。
    /// </summary>
    public static BboxMask.Box ExpandMask(BboxMask.Box bbox, int width, int height, double factor)
    {
        var e = (int)(Math.Min(bbox.W, bbox.H) * (factor - 1.0)); // (int) 截断朝零 = Python int()
        var top = Math.Min(e, bbox.Y);
        var bottom = Math.Min(e, height - (bbox.Y + bbox.H - 1) - 1);
        var left = Math.Min(e, bbox.X);
        var right = Math.Min(e, width - (bbox.X + bbox.W - 1) - 1);
        return new BboxMask.Box(bbox.X - left, bbox.Y - top, bbox.W + left + right, bbox.H + top + bottom);
    }

    // ── 工作流模板读写(JsonNode 可变 DOM) ──

    internal static JsonObject LoadWorkflowTemplate(string path)
    {
        var json = File.ReadAllText(path);
        var root = JsonNode.Parse(json)?.AsObject() ?? throw new InvalidOperationException("ComfyUI 模板解析失败: " + path);
        // 导出器两种形态:顶层 = 节点 dict,或顶层.prompt = 节点 dict。统一返回节点 dict。
        return root.ContainsKey("prompt") && root["prompt"] is JsonObject promptObj ? promptObj : root;
    }

    // ── 按 class_type 定位 ──

    internal static KeyValuePair<string, JsonObject>? FindNode(JsonObject nodes, string classType)
    {
        foreach (var (id, n) in nodes)
        {
            if (n is JsonObject obj && obj["class_type"]?.GetValue<string>() == classType)
                return new KeyValuePair<string, JsonObject>(id!, obj);
        }
        return null;
    }

    /// <summary>
    /// 读移除贴回节点（自建 SpriteSplitFinishRemove 的 expand_pct/feather_pct，或旧版 GH_CropRestore 的
    /// 「遮罩扩展百分比」「遮罩羽化百分比」）的贴回参数。
    /// 拆 UI 贴回口径的唯一数值来源（不在 UiSplit 里写死第二份）。两个节点不同值、缺字段、找不到节点 = null（调用方如实报错）。
    /// </summary>
    internal static UiSplit.CropRestoreMask? ReadCropRestoreMask(JsonObject nodes)
    {
        double? expand = null, feather = null;
        var count = 0;
        foreach (var (_, n) in nodes)
        {
            if (n is not JsonObject obj) continue;
            var cls = obj["class_type"]?.GetValue<string>();
            if (cls != "SpriteSplitFinishRemove" && cls != "GH_CropRestore") continue;
            if (obj["inputs"] is not JsonObject inputs) return null;
            var e = cls == "SpriteSplitFinishRemove"
                ? ReadNumber(inputs["expand_pct"])
                : ReadNumber(inputs["遮罩扩展百分比"]);
            var f = cls == "SpriteSplitFinishRemove"
                ? ReadNumber(inputs["feather_pct"])
                : ReadNumber(inputs["遮罩羽化百分比"]);
            if (e == null || f == null) return null;
            if (count > 0 && (expand != e || feather != f)) return null;
            expand = e;
            feather = f;
            count++;
        }
        return count == 0 ? null : new UiSplit.CropRestoreMask(expand!.Value, feather!.Value);
    }

    static double? ReadNumber(JsonNode? node)
    {
        if (node == null) return null;
        try
        {
            if (node is JsonValue v)
            {
                if (v.TryGetValue<double>(out var d)) return d;
                if (v.TryGetValue<int>(out var i)) return i;
                if (v.TryGetValue<long>(out var l)) return l;
            }
        }
        catch { /* 连接数组不是数字 */ }
        return null;
    }
}
