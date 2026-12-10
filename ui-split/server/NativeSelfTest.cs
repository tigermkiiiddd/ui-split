using System;
using SkiaSharp;

namespace UiSplitServer;

/// <summary>
/// 原生依赖自检（<c>--selftest</c>）：真的加载一次 SkiaSharp——画一张小图、编码 PNG、解码回来、取系统字体。
/// 任何一环缺原生库（libSkiaSharp.so）或系统依赖（libfontconfig）都会在这里抛出，返回 1。
///
/// Dockerfile 在**构建镜像时**跑它：缺库 = 镜像构建失败，坏镜像到不了创空间。
/// 为什么要它：单元测试跑在 Windows（Windows 原生库恒在），抓不到 Linux 镜像漏打包——
/// 2026-11-29 云端 libSkiaSharp.so 缺失，取回生图字节全挂，直到用户实测才发现。
/// </summary>
public static class NativeSelfTest
{
    public static int Run()
    {
        try
        {
            using var bitmap = new SKBitmap(4, 4);
            using (var canvas = new SKCanvas(bitmap)) canvas.Clear(SKColors.Red);
            using var image = SKImage.FromBitmap(bitmap);
            using var png = image.Encode(SKEncodedImageFormat.Png, 100);
            using var decoded = SKBitmap.Decode(png.ToArray())
                ?? throw new InvalidOperationException("PNG 解码失败");
            if (decoded.GetPixel(0, 0) != SKColors.Red) throw new InvalidOperationException("像素回读不一致");
            var fonts = SKFontManager.Default.FontFamilyCount;
            Console.WriteLine($"[selftest] SkiaSharp OK（编码/解码通过，系统字体族 {fonts} 个）");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[selftest] SkiaSharp 原生依赖不可用：{ex.GetType().Name}: {ex.Message}");
            if (ex.InnerException != null) Console.Error.WriteLine($"[selftest]   内层：{ex.InnerException.Message}");
            return 1;
        }
    }
}
