using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Config;

/// <summary>抠图的对象按钮（【】里的词需要用户换成具体内容）。</summary>
public sealed class CutoutPromptTarget
{
    public string Id { get; set; } = "";
    /// <summary>界面显示。</summary>
    public string Label { get; set; } = "";
    /// <summary>按钮悬停说明。</summary>
    public string Hint { get; set; } = "";
    /// <summary>【】里的词（placeholder=true 时是占位，用户要替换）。</summary>
    public string Word { get; set; } = "";
    /// <summary>true = 占位词（提交前拦下没换掉的）。</summary>
    public bool Placeholder { get; set; }
}

/// <summary>
/// 抠图预制提示词（单源 config/cutout_prompt_presets.json；前端弹窗与后端拼装共用，§13）。
/// 组合顺序（对齐教程四段结构）：①对象按钮 → ②贴身移除（可选）→ ③「去除遮挡并补全」复选框 → ④「保留阴影光影」复选框 → 固定后缀。
/// 拼装在前端（cutoutPrompts.ts），后端只出词库数据。
///
/// **加载失败不静默降级**：文件缺失/解析失败时 <see cref="LoadOrThrow"/> 抛错（路由如实回 500），
/// 只有空目录（文件在、但 targets 是空数组）才是合法的「词库为空」。
/// </summary>
public sealed class CutoutPromptCatalog
{
    static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        // config/*.json 是人当界面用的（手改 + 注释），与母产品同口径跳过注释与尾逗号。
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public IReadOnlyList<CutoutPromptTarget> Targets { get; }
    /// <summary>提示词结尾段（保持位置比例视角颜色材质…）。</summary>
    public string KeepTail { get; }
    /// <summary>「去除遮挡并补全」勾选时插在中间的话术。</summary>
    public string CompleteBody { get; }
    /// <summary>②贴身移除的子句模板（{item} 换成不要的东西名），空串 = 该功能退化为不提供。</summary>
    public string NearRemoveTemplate { get; }
    /// <summary>④「保留阴影光影」勾选时追加的话术。</summary>
    public string KeepShadowBody { get; }

    public CutoutPromptCatalog(IReadOnlyList<CutoutPromptTarget>? targets, string? keepTail, string? completeBody,
        string? nearRemoveTemplate = null, string? keepShadowBody = null)
    {
        Targets = targets ?? Array.Empty<CutoutPromptTarget>();
        KeepTail = keepTail ?? "";
        CompleteBody = completeBody ?? "";
        NearRemoveTemplate = nearRemoveTemplate ?? "";
        KeepShadowBody = keepShadowBody ?? "";
    }

    /// <summary>&lt;root&gt;/config/cutout_prompt_presets.json 的绝对路径（加载与诊断共用一处）。</summary>
    public static string PathOf(string root) => Path.Combine(root, "config", "cutout_prompt_presets.json");

    /// <summary>
    /// 从 &lt;root&gt;/config/cutout_prompt_presets.json 加载。文件缺失或解析失败 = 抛
    /// InvalidOperationException（带上路径与原因）——单源词库缺了就是链路断了，不拿内置镜像顶上（§13）。
    /// </summary>
    public static CutoutPromptCatalog LoadOrThrow(string root)
    {
        var path = PathOf(root);
        if (!File.Exists(path))
            throw new InvalidOperationException($"抠图提示词词库不存在: {path}（单源在 config/cutout_prompt_presets.json）");
        try
        {
            var doc = JsonSerializer.Deserialize<CutoutPromptCatalog>(File.ReadAllText(path), JsonOpts)
                ?? throw new InvalidOperationException("词库反序列化结果为 null");
            PipeLog.Info("CutoutPrompts",
                $"已加载抠图预制词 {doc.Targets.Count} 个 from {path}");
            return doc;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"抠图提示词词库解析失败 {path}: {ex.Message}", ex);
        }
    }
}
