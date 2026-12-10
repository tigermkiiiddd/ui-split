using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Config;

/// <summary>
/// 生图风格词库（单源 = &lt;root&gt;/config/style_presets.json，§13）。
/// 前端经 GET /api/style-presets 取同一份；选中结果存图层的 styleTags（英文 prompt 关键词数组）。
///
/// **加载失败不静默降级**：文件缺失/解析失败时 <see cref="LoadOrThrow"/> 抛错（路由如实回 500）；
/// 文件在、categories 为空数组才是合法的「词库为空」。
/// </summary>
public sealed class StylePresetCatalog
{
    static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        // config/*.json 是人当界面用的（手改 + 注释），与母产品同口径跳过注释与尾逗号。
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public IReadOnlyList<StylePresetCategory> Categories { get; }

    public StylePresetCatalog(IReadOnlyList<StylePresetCategory>? categories)
    {
        Categories = categories ?? Array.Empty<StylePresetCategory>();
    }

    /// <summary>&lt;root&gt;/config/style_presets.json 的绝对路径（加载与诊断共用一处）。</summary>
    public static string PathOf(string root) => Path.Combine(root, "config", "style_presets.json");

    /// <summary>
    /// 从 &lt;root&gt;/config/style_presets.json 加载。文件缺失或解析失败 = 抛 InvalidOperationException
    /// （带上路径与原因）——单源词库缺了就是链路断了，不拿前端写死的第二份顶上（§13）。
    /// </summary>
    public static StylePresetCatalog LoadOrThrow(string root)
    {
        var path = PathOf(root);
        if (!File.Exists(path))
            throw new InvalidOperationException($"生图风格词库不存在: {path}（单源在 config/style_presets.json）");
        try
        {
            var dto = JsonSerializer.Deserialize<RootDto>(File.ReadAllText(path), JsonOpts)
                ?? throw new InvalidOperationException("词库反序列化结果为 null");
            var catalog = new StylePresetCatalog(dto.Categories);
            var tags = 0;
            foreach (var c in catalog.Categories) tags += c.Tags.Count;
            PipeLog.Info("StylePreset", $"已加载风格词库 {catalog.Categories.Count} 类 / {tags} 词 from {path}");
            return catalog;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"生图风格词库解析失败 {path}: {ex.Message}", ex);
        }
    }

    sealed class RootDto
    {
        public List<StylePresetCategory>? Categories { get; set; }
    }
}

public sealed class StylePresetCategory
{
    public string Id { get; set; } = "";
    /// <summary>界面显示（中文）。</summary>
    public string Label { get; set; } = "";
    public List<StylePresetTag> Tags { get; set; } = new();
}

public sealed class StylePresetTag
{
    public string Id { get; set; } = "";
    /// <summary>界面显示（中文）。</summary>
    public string Label { get; set; } = "";
    /// <summary>提交进 prompt / 存 styleTags 的英文关键词。</summary>
    public string Prompt { get; set; } = "";
}
