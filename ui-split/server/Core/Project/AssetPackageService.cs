using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkiaSharp;
using SpritePipeline.Core.Canvases;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Store;
using SpritePipeline.Core.UiSplit;

namespace SpritePipeline.Core.Project;

/// <summary>
/// 素材包（导出给游戏工程用）的唯一业务实现：一次下载一个 zip，内含
/// <c>&lt;界面名&gt;.psd</c>（美术用，前端 ag-psd 生成后随请求上传）+ <c>index.json</c>（引擎用清单）+
/// <c>assets/NNNN_&lt;层名&gt;.png</c>（每层一张独立 PNG）。
///
/// 为什么 PSD 由前端生成、后端打包（而不是后端造 PSD）：PSD 每层的像素此刻只在浏览器的 canvas 缓冲里
/// （草稿像素块是编辑中间态，版本图是塌陷图），后端拿不到「用户正在看的这一版层」的像素；
/// 前端 <c>image/psdExport.ts</c>（ag-psd）已经是唯一 PSD 编码实现，这里只负责把它收进包。
/// PSD 可选：GET 不带体 = 只出 PNG + index.json（PSD 编码失败时也能拿到引擎素材）。
///
/// 逐层 PNG 不用 <see cref="UiSplit.LayerDocCompositor"/>：那个是「整幅合成」，本包要的是**每层自己的原像素**
/// （不缩放、不叠画布底色、不乘层不透明度——透明度与位置写在 index.json 里由引擎应用），
/// 只把启用中的蒙版按 destination-in 烘进 alpha（与前端 <c>image/maskedRegion.ts</c> 同口径）。
///
/// index.json 口径：<c>z</c> = 层数组下标（0 = 最底层）；<c>x/y/width/height</c> = 层在画布上的摆放矩形；
/// <c>sourceWidth/sourceHeight</c> = PNG 实际像素尺寸（智能层是原生高清，不等于摆放矩形）；<c>opacity</c> 为 0..1
/// （layerDoc 的 opacity 本来就是 0..1，不乘 255）。
/// </summary>
public sealed class AssetPackageService
{
    const string Module = "AssetPackage";

    /// <summary>素材包格式标识（index.json 的 format）。</summary>
    public const string Format = "ui-split-asset-package";

    /// <summary>清单 schema 版本（字段形状变了必须升）。</summary>
    public const int SchemaVersion = 1;

    const string AssetsFolder = "assets";

    static readonly JsonSerializerOptions IndexWriteOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    readonly IStudioStore _store;
    readonly LayerDraftService _drafts;

    public AssetPackageService(IStudioStore store, LayerDraftService drafts)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _drafts = drafts ?? throw new ArgumentNullException(nameof(drafts));
    }

    /// <summary>打包结果：下载文件名（含界面名）+ zip 字节。</summary>
    public sealed record Result(string FileName, byte[] ZipBytes, int LayerCount, int PngCount, bool HasPsd);

    /// <summary>
    /// 打包一份素材包。<paramref name="psdBytes"/> 为 null = 包里没有 PSD（只出 PNG + index.json）；
    /// 非 null 必须是以 "8BPS" 开头的 PSD 字节（前端 ag-psd 产物）。
    /// </summary>
    /// <exception cref="ProjectFileRefusedException">界面/版本不存在（带 HTTP 状态）。</exception>
    /// <exception cref="ArgumentException">PSD 字节非法、图层名/几何非法。</exception>
    /// <exception cref="InvalidOperationException">图层像素取不到、图无法解码（如实报错，不产出半份包）。</exception>
    public Result Export(string screenId, string versionKey, byte[]? psdBytes, string? psdFileName)
    {
        if (psdBytes != null && !IsPsd(psdBytes))
            throw new ArgumentException("上传的 PSD 字节非法（缺 8BPS 文件头）");

        var screen = _store.GetScreen(screenId)
                     ?? throw new ProjectFileRefusedException(404, $"界面不存在: '{screenId}'");
        var version = _store.GetVersion(screenId, versionKey)
                      ?? throw new ProjectFileRefusedException(404, $"该界面没有版本 {versionKey}");

        // 当前编辑态：有草稿用草稿文档（人正在改的状态），没有则 Open 按版本层文档/代表图建出种子（唯一建入口）。
        var draft = _drafts.Open(new LayerDraftKey(screenId, versionKey));
        var docNode = JsonNode.Parse(draft.Doc) as JsonObject
                      ?? throw new InvalidOperationException("图层文档不是 JSON 对象");
        var layers = docNode["layers"] as JsonArray
                     ?? throw new InvalidOperationException("图层文档缺少 layers 数组");
        var canvasEl = docNode["canvas"] as JsonObject;
        var width = IntOf(canvasEl, "w") is { } w && w > 0 ? w : version.Width;
        var height = IntOf(canvasEl, "h") is { } h && h > 0 ? h : version.Height;
        var background = StringOf(canvasEl, "bg");

        // 拆层元素语义（category）：作业按 (screen, version) 取；元素 id / 名字两路对位（智能层是名字对位，
        // 见 LayerDocOps.ApplyRemoveSplit——它用元素名当层名；文字层有 uiSplit.elementId 标记）。
        var elements = LoadSplitElements(screenId, versionKey);

        var psdEntryName = psdBytes == null ? null : SafeFileName(psdFileName, screen.Name) + ".psd";
        var layerNodes = new JsonArray();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pngs = new List<(string Path, byte[] Bytes)>();
        var skipped = 0;
        for (var i = 0; i < layers.Count; i++)
        {
            if (layers[i] is not JsonObject layer)
                throw new InvalidOperationException("图层文档 layers 里混进了非对象元素");
            var id = StringOf(layer, "id") ?? $"L{i + 1}";
            var name = StringOf(layer, "name") ?? id;
            var kind = StringOf(layer, "kind") ?? "pixel";
            var opacity = Math.Clamp(DoubleOf(layer, "opacity") ?? 1, 0, 1);
            var visible = BoolOf(layer, "visible") ?? true;
            var x = (int)Math.Round(DoubleOf(layer, "x") ?? 0);
            var y = (int)Math.Round(DoubleOf(layer, "y") ?? 0);
            var rectW = Math.Max(0, (int)Math.Round(DoubleOf(layer, "w") ?? 0));
            var rectH = Math.Max(0, (int)Math.Round(DoubleOf(layer, "h") ?? 0));

            var (elementId, semantic, role) = ResolveSemantic(layer, name, elements);

            string? file = null;
            int sourceW = 0, sourceH = 0;
            var hasMask = BoolOf(layer, "hasMask") == true && BoolOf(layer, "maskDisabled") != true;
            if (kind == "curve")
            {
                // 曲线调整层没有自己的像素（它把下方已累积的画面过 LUT），不产 PNG；清单里如实标出。
                skipped++;
            }
            else
            {
                var url = kind == "smart"
                    ? StringOf(layer, "sourceUrl") ?? StringOf(layer, "url")
                    : StringOf(layer, "url");
                if (string.IsNullOrWhiteSpace(url))
                    throw new InvalidOperationException($"图层「{name}」({id}) 没有 url，取不到像素，素材包导出被拒");

                var maskUrl = hasMask ? StringOf(layer, "maskUrl") : null;
                var (png, pngW, pngH) = RenderLayerPng(screenId, id, name, url!, maskUrl);
                sourceW = pngW;
                sourceH = pngH;
                file = $"{AssetsFolder}/{i + 1:D4}_{UniqueName(SafeLayerStem(name), usedNames)}.png";
                pngs.Add((file, png));
            }

            var node = new JsonObject
            {
                ["id"] = id,
                ["name"] = name,
                ["kind"] = kind,
                ["semantic"] = semantic,
                ["elementId"] = elementId,
                ["file"] = file,
                ["x"] = x,
                ["y"] = y,
                ["width"] = rectW,
                ["height"] = rectH,
                ["z"] = i,
                ["opacity"] = Math.Round(opacity, 4),
                ["visible"] = visible,
                ["hasMask"] = hasMask,
            };
            if (sourceW > 0 && sourceH > 0)
            {
                node["sourceWidth"] = sourceW;
                node["sourceHeight"] = sourceH;
            }
            if (role != null) node["role"] = role;
            if (kind == "text")
            {
                var text = layer["text"] as JsonObject;
                node["text"] = StringOf(text, "content");
                if (text != null)
                {
                    var style = new JsonObject();
                    foreach (var kv in text)
                    {
                        if (string.Equals(kv.Key, "content", StringComparison.Ordinal)) continue;
                        style[kv.Key] = kv.Value?.DeepClone();
                    }
                    node["textStyle"] = style;
                }
            }
            layerNodes.Add(node);
        }

        var index = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["format"] = Format,
            ["screen"] = new JsonObject
            {
                ["id"] = screen.ScreenId,
                ["name"] = screen.Name,
                ["width"] = width,
                ["height"] = height,
            },
            ["version"] = versionKey,
            ["exportedAt"] = DateTime.UtcNow.ToString("o"),
            ["canvas"] = new JsonObject
            {
                ["width"] = width,
                ["height"] = height,
                ["background"] = background,
            },
            ["psd"] = psdEntryName,
            ["layers"] = layerNodes,
        };

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (psdEntryName != null) WriteEntry(zip, psdEntryName, psdBytes!);
            WriteEntry(zip, "index.json", JsonSerializer.SerializeToUtf8Bytes(index, IndexWriteOpts));
            foreach (var (path, bytes) in pngs) WriteEntry(zip, path, bytes);
        }

        var fileName = SafeFileName(screen.Name, "ui-split") + ".zip";
        PipeLog.Info(Module,
            $"export screen={screenId} version={versionKey} layers={layers.Count} pngs={pngs.Count} skipped={skipped} " +
            $"psd={psdBytes?.Length ?? 0}B bytes={ms.Length} draftChanges={_drafts.HasChanges(draft)}");
        return new Result(fileName, ms.ToArray(), layers.Count, pngs.Count, psdBytes != null);
    }

    // ---------------------------------------------------------------- 逐层像素

    /// <summary>
    /// 一层的独立 PNG：原像素尺寸（不缩放成摆放矩形），蒙版按 destination-in 烘进 alpha；
    /// 不乘层不透明度（index.json 里记 opacity，引擎自己应用）。
    /// </summary>
    (byte[] Png, int Width, int Height) RenderLayerPng(string screenId, string layerId, string layerName, string url, string? maskUrl)
    {
        var bytes = ResolveBytes(screenId, url)
                    ?? throw new InvalidOperationException($"图层「{layerName}」({layerId}) 的像素取不到: {url}");
        using var bmp = SKBitmap.Decode(bytes)
                        ?? throw new InvalidOperationException($"图层「{layerName}」({layerId}) 的像素无法解码: {url}");

        var w = bmp.Width;
        var h = bmp.Height;
        if (w <= 0 || h <= 0)
            throw new InvalidOperationException($"图层「{layerName}」({layerId}) 的像素尺寸非法: {w}x{h}");

        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul))
                            ?? throw new InvalidOperationException("创建图层画布失败");
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        // 等大直铺（不缩放），与 PSD 的「像素缓冲真实尺寸 + 层框左上角」同一口径。
        canvas.DrawBitmap(bmp, new SKRect(0, 0, w, h), new SKSamplingOptions(SKFilterMode.Nearest), paint: null);

        if (!string.IsNullOrWhiteSpace(maskUrl))
        {
            var maskBytes = ResolveBytes(screenId, maskUrl!)
                            ?? throw new InvalidOperationException($"图层「{layerName}」({layerId}) 的蒙版像素取不到: {maskUrl}");
            using var mask = SKBitmap.Decode(maskBytes)
                             ?? throw new InvalidOperationException($"图层「{layerName}」({layerId}) 的蒙版像素无法解码: {maskUrl}");
            using var paint = new SKPaint { BlendMode = SKBlendMode.DstIn, IsAntialias = false };
            // 蒙版可能与该层像素不同尺寸（前端按比例拉伸，见 image/maskedRegion.ts），这里同样拉伸到本层尺寸。
            canvas.DrawBitmap(mask, new SKRect(0, 0, mask.Width, mask.Height), new SKRect(0, 0, w, h),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
        }

        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100)
                         ?? throw new InvalidOperationException($"图层「{layerName}」({layerId}) 的 PNG 编码失败");
        return (data.ToArray(), w, h);
    }

    /// <summary>媒体引用 → 字节：草稿像素块走草稿存储；变体（裸 id / /api/gen?id= 直链）走资产库。</summary>
    byte[]? ResolveBytes(string screenId, string reference)
    {
        if (reference.StartsWith(LayerDraftService.BlobRefPrefix, StringComparison.Ordinal))
        {
            var hash = reference[LayerDraftService.BlobRefPrefix.Length..];
            return _drafts.GetBlob(screenId, hash);
        }
        var (bytes, _) = _drafts.LoadReference(reference);
        return bytes;
    }

    // ---------------------------------------------------------------- 语义

    sealed record SplitElementRef(string ElementId, string Name, string Category, string Role);

    /// <summary>该版本上全部作业的元素（id → 元素、名字 → 元素；名字同名不猜，按 null 处理）。</summary>
    List<SplitElementRef> LoadSplitElements(string screenId, string versionKey)
    {
        var list = new List<SplitElementRef>();
        try
        {
            foreach (var row in _store.ListUiSplitJobs(screenId, versionKey))
            {
                var job = row.ToJob();
                foreach (var e in job.Elements)
                {
                    if (string.IsNullOrWhiteSpace(e.Id)) continue;
                    list.Add(new SplitElementRef(e.Id, e.Name, e.Category, e.Role));
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // 作业正文坏掉不拖垮素材导出：语义只是附加信息，记 Warn 后按「无语义」出包。
            PipeLog.Warn(Module, $"读拆层作业失败，语义字段留空: {ex.Message}");
        }
        return list;
    }

    (string? ElementId, string? Semantic, string? Role) ResolveSemantic(JsonObject layer, string layerName, List<SplitElementRef> elements)
    {
        // 1) 文字层等带 uiSplit.elementId 标记：按 id 精确对位。
        var markedId = StringOf(layer["uiSplit"] as JsonObject, "elementId");
        if (!string.IsNullOrWhiteSpace(markedId))
        {
            var hit = elements.Find(e => string.Equals(e.ElementId, markedId, StringComparison.Ordinal));
            if (hit != null) return (hit.ElementId, NonEmpty(hit.Category), NonEmpty(hit.Role));
            return (markedId, null, null);
        }
        // 2) 智能层（拆 UI 采用）用元素名当层名：唯一同名才算对上（同名多件不猜）。
        var byName = elements.FindAll(e => string.Equals(e.Name, layerName, StringComparison.Ordinal));
        if (byName.Count == 1) return (byName[0].ElementId, NonEmpty(byName[0].Category), NonEmpty(byName[0].Role));
        return (null, null, null);
    }

    static string? NonEmpty(string? v) => string.IsNullOrWhiteSpace(v) ? null : v;

    // ---------------------------------------------------------------- zip / 文件名

    static void WriteEntry(ZipArchive zip, string path, byte[] bytes)
    {
        // 路径穿越防线：条目路径只由本类拼出（assets/ 前缀 + 安全化文件名），这里再兜一层硬校验。
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith("/", StringComparison.Ordinal)
            || path.Contains("..", StringComparison.Ordinal)
            || path.Contains('\\') || path.Contains(':'))
            throw new InvalidOperationException($"非法的 zip 条目路径: {path}");
        var entry = zip.CreateEntry(path, CompressionLevel.Fastest);
        // 固定时间戳：同一份内容导出两次字节一致（便于比对与缓存）。
        entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var s = entry.Open();
        s.Write(bytes, 0, bytes.Length);
    }

    /// <summary>下载/条目用的文件名主体：界面名净化，空则用兜底名（不含扩展名）。</summary>
    static string SafeFileName(string? name, string fallback)
    {
        var safe = AssetStore.SanitizeFileName(name);
        if (safe.Length == 0) safe = AssetStore.SanitizeFileName(fallback);
        return safe.Length == 0 ? "ui-split" : safe;
    }

    /// <summary>
    /// 层名 → 文件主体：替换 <c>/ \ : * ? " &lt; &gt; |</c> 与控制字符为 <c>_</c>，
    /// 去首尾空格/点/下划线、合并连续下划线，空名用 <c>layer</c>，Windows 保留名加前缀。
    /// </summary>
    internal static string SafeLayerStem(string? name)
    {
        var raw = name ?? "";
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw)
        {
            var bad = c < 32 || c == 127 || "/\\:*?\"<>|".IndexOf(c) >= 0;
            sb.Append(bad ? '_' : c);
        }
        var s = sb.ToString().Trim(' ', '.', '_');
        while (s.Contains("__", StringComparison.Ordinal)) s = s.Replace("__", "_", StringComparison.Ordinal);
        if (s.Length > 48) s = s[..48].TrimEnd(' ', '.', '_');
        if (s.Length == 0) return "layer";
        var stem = s.Split('.')[0].ToUpperInvariant();
        var reserved = stem is "CON" or "PRN" or "AUX" or "NUL"
                       || (stem.Length == 4
                           && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                           && stem[3] is >= '1' and <= '9');
        return reserved ? "_" + s : s;
    }

    /// <summary>重名加序号（不区分大小写，Windows 与 Linux 解压都不撞）。</summary>
    static string UniqueName(string stem, HashSet<string> used)
    {
        if (used.Add(stem)) return stem;
        for (var n = 2; n < 10000; n++)
        {
            var candidate = $"{stem}_{n}";
            if (used.Add(candidate)) return candidate;
        }
        throw new InvalidOperationException($"同名图层过多，无法为「{stem}」分配唯一文件名");
    }

    static bool IsPsd(byte[] bytes)
        => bytes.Length > 4 && bytes[0] == 0x38 && bytes[1] == 0x42 && bytes[2] == 0x50 && bytes[3] == 0x53; // "8BPS"

    // ---------------------------------------------------------------- JSON 读取小工具

    static string? StringOf(JsonObject? obj, string name)
        => obj?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    static int? IntOf(JsonObject? obj, string name)
        => obj?[name] is JsonValue v && v.TryGetValue<double>(out var d) ? (int)Math.Round(d) : null;

    static double? DoubleOf(JsonObject? obj, string name)
        => obj?[name] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

    static bool? BoolOf(JsonObject? obj, string name)
        => obj?[name] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
}
