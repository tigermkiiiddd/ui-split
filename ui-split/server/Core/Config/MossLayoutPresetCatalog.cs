using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Config;

/// <summary>词表条目：value 存进画布 JSON，label 是界面中文，phrase 是拼进提示词的英文。</summary>
public sealed class MossLayoutPresetEntry
{
    public string Value { get; set; } = "";
    public string Label { get; set; } = "";
    public string Phrase { get; set; } = "";
    /// <summary>出血格标记（形状词表专用）：出血格编译时跳过边框短语。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Bleed { get; set; }
    /// <summary>风格词表专用：整图媒介标签（summary.meta 缺省来源）。</summary>
    public IReadOnlyList<string>? Meta { get; set; }
}

public sealed class MossLayoutSnippets
{
    public string PanelCount { get; set; } = "";
    public string ReadingOrder { get; set; } = "";
    public string TextLock { get; set; } = "";
    public string BubbleRule { get; set; } = "";
    public string NoLettering { get; set; } = "";
    /// <summary>气泡文字竖排句（根 vertical 缺省=竖排，参考 page.vertical 同口径）。</summary>
    public string TextVertical { get; set; } = "";
    public string TextHorizontal { get; set; } = "";
}

/// <summary>
/// MOSS layout 词库（单源 = &lt;repoRoot&gt;/config/moss_layout_presets.json）：
/// 画风 / 分格形状 / 边框 / 机位 / 气泡 五组词表 + summary 句式模板。
/// 词条结构学参考实现（manga-studio config/manga.mjs）：{ value 存JSON, label 界面中文, phrase 提示词英文 }。
/// 编译时把 item 的结构字段（shape/frame/camera/bubble/font）解析成短语拼进 caption，并把结构字段剥离
/// （官方白名单外字段拒收）；前端经 GET /api/moss-layout-presets 取同一份做下拉。
/// 扩展/自定义 = 直接改这份 JSON：按文件 mtime 缓存，改动在下次出图即生效（无需重启）。
/// </summary>
public sealed class MossLayoutPresetCatalog
{
    static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    static (string Path, DateTime Mtime, MossLayoutPresetCatalog Catalog)? _cache;
    static string? _lastRepoRoot;

    public IReadOnlyList<MossLayoutPresetEntry> Styles { get; }
    public IReadOnlyList<MossLayoutPresetEntry> Shapes { get; }
    public IReadOnlyList<MossLayoutPresetEntry> Frames { get; }
    public IReadOnlyList<MossLayoutPresetEntry> Cameras { get; }
    public IReadOnlyList<MossLayoutPresetEntry> Bubbles { get; }
    public MossLayoutSnippets Snippets { get; }

    public MossLayoutPresetCatalog(
        IReadOnlyList<MossLayoutPresetEntry>? styles = null,
        IReadOnlyList<MossLayoutPresetEntry>? shapes = null,
        IReadOnlyList<MossLayoutPresetEntry>? frames = null,
        IReadOnlyList<MossLayoutPresetEntry>? cameras = null,
        IReadOnlyList<MossLayoutPresetEntry>? bubbles = null,
        MossLayoutSnippets? snippets = null)
    {
        Styles = styles ?? Array.Empty<MossLayoutPresetEntry>();
        Shapes = shapes ?? Array.Empty<MossLayoutPresetEntry>();
        Frames = frames ?? Array.Empty<MossLayoutPresetEntry>();
        Cameras = cameras ?? Array.Empty<MossLayoutPresetEntry>();
        Bubbles = bubbles ?? Array.Empty<MossLayoutPresetEntry>();
        Snippets = snippets ?? new MossLayoutSnippets();
    }

    /// <summary>按 repoRoot 取词库；按文件 mtime 缓存——文件改动即换新（可扩展/可自定义，热生效）。</summary>
    public static MossLayoutPresetCatalog Get(string repoRoot)
    {
        _lastRepoRoot = repoRoot;
        var path = string.IsNullOrWhiteSpace(repoRoot)
            ? ""
            : Path.Combine(repoRoot, "config", "moss_layout_presets.json");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new MossLayoutPresetCatalog();
        var mtime = File.GetLastWriteTimeUtc(path);
        if (_cache is { } hit && hit.Path == path && hit.Mtime == mtime) return hit.Catalog;
        var catalog = LoadFromFile(path);
        _cache = (path, mtime, catalog);
        return catalog;
    }

    /// <summary>热读取：按上次 Get 的 repoRoot 重新检查文件（config 改动即换新，API 下拉与编译共用同一份）。</summary>
    public static MossLayoutPresetCatalog GetFresh() => Get(_lastRepoRoot ?? "");

    public static MossLayoutPresetCatalog LoadFromFile(string path)
    {
        try
        {
            var json = File.ReadAllText(path);
            var doc = JsonSerializer.Deserialize<MossLayoutPresetCatalog>(json, JsonOpts);
            return doc ?? new MossLayoutPresetCatalog();
        }
        catch (Exception ex)
        {
            PipeLog.Warn("MossLayoutPresets", $"词库解析失败，本词表组按空处理: {ex.Message}");
            return new MossLayoutPresetCatalog();
        }
    }

    /// <summary>按词表解析 value → phrase；value 缺失/词表无此项返回 null（调用方跳过该短语）。</summary>
    public static string? PhraseOf(IReadOnlyList<MossLayoutPresetEntry> list, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return list.FirstOrDefault(e => e.Value == value)?.Phrase is { Length: > 0 } p ? p : null;
    }

    /// <summary>词表条目是否带 bleed 标记（出血格跳过边框短语）。</summary>
    public static bool IsBleed(IReadOnlyList<MossLayoutPresetEntry> list, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        return list.FirstOrDefault(e => e.Value == value)?.Bleed ?? false;
    }
}
