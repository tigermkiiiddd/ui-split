using System;
using System.Collections.Generic;
using System.Text.Json;
using SkiaSharp;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 把图层文档合成一张图（给模型看的 `ui_split_view` 的 recompose 模式用）。
///
/// **只支持位图类图层**（像素层、智能层、文字层）的位置、缩放、不透明度、可见性与画布底色。
/// 遇到它承载不了的（曲线调整层、启用中的蒙版）**明确报错说明**，不当没看见——
/// 合成结果与编辑器所见不一致却静默出图，会让 agent 拿着错误的对比图做判断（规约 §20）。
///
/// 与前端的 `image/layerCompose.ts` 是两份实现（那份跑在浏览器里、要读 canvas 缓冲）。
/// 防走样的办法是共享夹具：`tests/` 下同一份文档 JSON + 期望图，两边各有一条用例比对容差内结果。
/// 将来若把导出合成也搬到后端，再合并成一份。
/// </summary>
public static class LayerDocCompositor
{
    /// <summary>取图层像素的回调（按 url 加载成字节）。返回 null = 该层的图取不到。</summary>
    public delegate byte[]? LayerImageLoader(string url);

    public sealed class ComposeOptions
    {
        /// <summary>取某层像素；缺省 = 只认 imageData 里内联给的（没有就报错）。</summary>
        public LayerImageLoader? LoadImage { get; init; }
        /// <summary>按 url 内联提供的像素（测试与无网络的场景用）。</summary>
        public IReadOnlyDictionary<string, byte[]>? ImagesByUrl { get; init; }
        /// <summary>
        /// true = 不看层的 visible，全部叠上。拆 UI 验收的「叠回对比」用：编辑器里的小眼睛是人看图时的临时开关，
        /// 不该决定验收叠回里有没有背景/某个元素（实测：用户开关底图显示后，叠回图没有背景）。
        /// 存版本的塌陷图仍按可见性叠（false）。
        /// </summary>
        public bool IncludeHidden { get; init; }
    }

    /// <summary>
    /// 合成文档为 PNG。文档形状与前端 LayerDoc 一致：canvas{w,h,bg} + layers[]（index 0 = 最底层）。
    /// </summary>
    /// <exception cref="InvalidOperationException">遇到不支持的图层种类/状态、缺像素、图层几何非法时抛出。</exception>
    public static byte[] Compose(string docJson, ComposeOptions? options = null)
    {
        options ??= new ComposeOptions();
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(docJson)
            ? throw new InvalidOperationException("图层文档为空")
            : docJson);

        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("图层文档必须是 JSON 对象");
        if (!root.TryGetProperty("canvas", out var canvasEl) || canvasEl.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("图层文档缺少 canvas");
        var width = ReadInt(canvasEl, "w") ?? 0;
        var height = ReadInt(canvasEl, "h") ?? 0;
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException($"画布尺寸非法: {width}x{height}");

        if (!root.TryGetProperty("layers", out var layersEl) || layersEl.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("图层文档缺少 layers 数组");

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul))
            ?? throw new InvalidOperationException("创建合成画布失败");
        var canvas = surface.Canvas;

        // 画布底色（bg 为空 = 全透明）
        canvas.Clear(ParseColor(ReadString(canvasEl, "bg")) ?? SKColors.Transparent);

        foreach (var layer in layersEl.EnumerateArray())
        {
            if (layer.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("layers 里混进了非对象元素");
            var id = ReadString(layer, "id") ?? "(无 id)";

            if (!options.IncludeHidden && ReadBool(layer, "visible") == false) continue;

            var kind = ReadString(layer, "kind") ?? "pixel";
            if (kind == "curve")
                throw new InvalidOperationException(
                    $"图层 {id} 是曲线调整层，后端合成器不支持（曲线层对整幅快照做 LUT 映射，需要像素缓冲之外的语义）；" +
                    "请用前端编辑器查看合成结果，或把该层栅格化后再走 recompose");
            if (kind is not ("pixel" or "smart" or "text"))
                throw new InvalidOperationException($"图层 {id} 的种类 '{kind}' 不在后端合成器的支持范围（pixel/smart/text）");

            // 蒙版：合成器只做「按不透明度叠图」，蒙版裁剪属于编辑器的像素域操作；启用中的蒙版必须报出来。
            if (ReadBool(layer, "hasMask") == true && ReadBool(layer, "maskDisabled") != true)
                throw new InvalidOperationException(
                    $"图层 {id} 挂着启用中的蒙版，后端合成器不支持（蒙版裁剪要在像素域做 destination-in，与编辑器路径不同）；" +
                    "请停用该蒙版或先用编辑器导出");

            var url = kind == "smart"
                ? (ReadString(layer, "sourceUrl") ?? ReadString(layer, "url"))
                : ReadString(layer, "url");
            if (string.IsNullOrWhiteSpace(url))
                throw new InvalidOperationException($"图层 {id} 没有 url，取不到像素");

            var bytes = LoadBytes(url!, options);
            if (bytes == null)
                throw new InvalidOperationException($"图层 {id} 的像素取不到: {url}");

            using var bmp = SKBitmap.Decode(bytes)
                ?? throw new InvalidOperationException($"图层 {id} 的像素无法解码: {url}");

            var x = ReadDouble(layer, "x") ?? 0;
            var y = ReadDouble(layer, "y") ?? 0;
            var w = ReadDouble(layer, "w") ?? bmp.Width;
            var h = ReadDouble(layer, "h") ?? bmp.Height;
            if (w <= 0 || h <= 0)
                throw new InvalidOperationException($"图层 {id} 的矩形非法: {w}x{h}");

            var dest = new SKRect((float)x, (float)y, (float)(x + w), (float)(y + h));
            var src = new SKRect(0, 0, bmp.Width, bmp.Height);
            using var paint = new SKPaint { IsAntialias = true };
            // 与前端一致：智能层永不走邻近采样（非破坏性高清缩放不糊）；其余层等大时不缩放。
            var sampling = kind == "smart"
                ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
                : SKSamplingOptions.Default;
            var opacity = ReadDouble(layer, "opacity");
            if (opacity is { } o) paint.Color = SKColors.White.WithAlpha((byte)Math.Clamp(Math.Round(o * 255), 0, 255));
            canvas.DrawBitmap(bmp, src, dest, sampling, paint);
        }

        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("合成结果编码失败");
        return data.ToArray();
    }

    static byte[]? LoadBytes(string url, ComposeOptions options)
    {
        if (options.ImagesByUrl != null && options.ImagesByUrl.TryGetValue(url, out var inline)) return inline;
        return options.LoadImage?.Invoke(url);
    }

    static int? ReadInt(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    static double? ReadDouble(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;

    static string? ReadString(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static bool? ReadBool(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean()
            : null;

    static SKColor? ParseColor(string? css)
    {
        if (string.IsNullOrWhiteSpace(css)) return null;
        try
        {
            return SKColor.Parse(css);
        }
        catch (ArgumentException)
        {
            // 解析不了的底色不猜，回透明（画布底色是装饰性信息，不该让整次合成失败）。
            return null;
        }
    }
}
