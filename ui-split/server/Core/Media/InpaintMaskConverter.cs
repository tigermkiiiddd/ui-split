using System;
using SkiaSharp;

namespace SpritePipeline.Core.Media;

/// <summary>
/// 重绘 mask 的厂商口径归一：把管线蒙版转成「透明 = 编辑区」的 PNG（OpenAI gpt-image 系、
/// fal / atlas 包装端点同口径，多图时作用于第一张图）。
///
/// **极性口径（2026-11-11 按真实资产核实后改正）**：管线里的蒙版资产是 **alpha=0 = 涂过 = 要编辑**
/// ——编辑器新建蒙版是全白 alpha 255，黑笔用 `destination-out` 把 alpha 削到 0（见 `useEditorGestures`
/// 的蒙版画笔分支），devlog `2026-11-11-remove-split-mask-alpha-input.md` 里核对过真实上传的
/// painted-output PNG：alpha=0 的像素占比与用户笔画的占比一致，**透明区就是目标区**。
///
/// 这与厂商口径**本来就一致**，所以本方法只做「RGB 归白 + 保证 alpha 原样通过」，**不再取反**。
/// （旧实现做 `255-a`，把已经符合厂商口径的蒙版又反了一次，fal/atlas 会去改没涂的区域。）
///
/// 注：`ImageTaskRequest.Mask` 的注释仍写着旧口径「涂过=不透明=编辑区」，那是历史文案；实际生产链
/// （编辑器黑白笔 + 拆图链取 `1-alpha/255`）与本法口径一致，拆 UI 流水线的 `BboxMask` 也按它生成。
/// </summary>
public static class InpaintMaskConverter
{
    /// <summary>读取图像的像素尺寸（只读头，不整图解码）。无法解码 = InvalidOperationException。</summary>
    public static (int Width, int Height) ReadSize(byte[] image)
    {
        using var stream = new SKMemoryStream(image);
        using var codec = SKCodec.Create(stream)
            ?? throw new InvalidOperationException("图像无法解码，读不出尺寸");
        return (codec.Info.Width, codec.Info.Height);
    }

    /// <summary>
    /// 蒙版与它所在的参考图尺寸是否一致。一致返回 null，否则返回中文错误文案（提交入口用它显式拒收）。
    /// </summary>
    public static string? SizeMismatch(byte[] mask, byte[] source)
    {
        var (mw, mh) = ReadSize(mask);
        var (sw, sh) = ReadSize(source);
        return mw == sw && mh == sh ? null : MismatchMessage(mw, mh, sw, sh);
    }

    static string MismatchMessage(int mw, int mh, int sw, int sh)
        => $"蒙版尺寸 {mw}×{mh} 与它所在的参考图 {sw}×{sh} 不一致——蒙版必须画在这张图自己的图层上（同尺寸）";

    /// <summary>
    /// 管线蒙版（透明=编辑区）→ 厂商口径 PNG（透明=编辑区，RGB 归白）。alpha 原样通过。
    ///
    /// **尺寸口径（2026-11-16）**：蒙版必须与它所在的那张图（<paramref name="editSource"/>，即真正发给模型的第一张参考）同尺寸。
    /// 唯一允许的不一致是**传输层对超限参考图做的等比缩小**（Atlas/fal 的 ResizeToFitAsync）：源图被缩了，
    /// 蒙版要跟着缩到同尺寸，配对才不散。判据 = 同比例（误差 ≤1px）且源图严格小于蒙版。
    /// 其余任何尺寸不一致都是上游错误（蒙版没画在这张图上），**在这里抛出、不做缩放掩盖**（§20 不兜底）。
    /// </summary>
    public static byte[] ToTransparentEditsPng(byte[] paintedMaskPng, byte[] editSource)
    {
        using var decoded = SKBitmap.Decode(paintedMaskPng)
            ?? throw new InvalidOperationException("mask 无法解码，仅支持有效的 PNG/JPEG/WebP");
        var (sw, sh) = ReadSize(editSource);
        if (decoded.Width == sw && decoded.Height == sh)
            return WhitenRgbPng(decoded);

        var proportional = Math.Abs((double)decoded.Height * sw / decoded.Width - sh) <= 1.0;
        if (!proportional || sw >= decoded.Width || sh >= decoded.Height)
            throw new InvalidOperationException(MismatchMessage(decoded.Width, decoded.Height, sw, sh));

        using var scaled = decoded.Resize(new SKImageInfo(sw, sh), new SKSamplingOptions(SKFilterMode.Linear))
            ?? throw new InvalidOperationException("mask 随参考图缩放失败");
        return WhitenRgbPng(scaled);
    }

    static byte[] WhitenRgbPng(SKBitmap src)
    {
        using var dst = new SKBitmap(new SKImageInfo(src.Width, src.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        for (var y = 0; y < src.Height; y++)
        {
            for (var x = 0; x < src.Width; x++)
            {
                // 只改 RGB，alpha 原样——管线与厂商两边的极性已经同向（透明=编辑区）。
                var a = src.GetPixel(x, y).Alpha;
                dst.SetPixel(x, y, new SKColor(255, 255, 255, a));
            }
        }
        using var data = dst.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("mask 编码失败");
        return data.ToArray();
    }
}
