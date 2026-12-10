using System;
using System.Collections.Generic;
using SkiaSharp;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 透明通道泛洪切分：一张「多元素排在透明背景上」的图 → 若干独立元素（各自 PNG + 在外层图里的矩形）。
///
/// 这是线路二（GPT Image 整体提取）的**分离手段**：一屏 UI 里大多数元素彼此分开、互不遮挡，
/// 一次整体提取出来的图上它们是互不相连的透明连通域，按连通域切开就是一个个独立组件。
/// 少数叠在一起的（如背景框里装着 itemicon + 数字）本来是连成一片的，泛洪切不开——
/// 那几个必须走「从顶往下逐个解离」，skill 里要按这个分档决定。
///
/// 这里只做**像素搬运**，不判断切出来的是什么（那是 agent 看图的事，代码没有视觉）：
/// 返回的矩形与外层图坐标保持一致，调用方按整体提取时记录的放置关系换回画布坐标。
/// </summary>
public static class AlphaComponents
{
    /// <summary>一个切出来的元素：<paramref name="Index"/> 按「先上后下、同高从左到右」稳定排序。</summary>
    public sealed record Component(int Index, BboxMask.Box Bounds, byte[] Png, long Area);

    public sealed class Options
    {
        /// <summary>判定「这个像素算不算存在」的 alpha 下限。默认 8，只滤掉解码噪声级的极淡像素。</summary>
        public int AlphaThreshold { get; init; } = 8;
        /// <summary>小于这个像素数的连通域丢掉（噪点、抗锯齿碎屑）。默认 4。</summary>
        public int MinArea { get; init; } = 4;
        /// <summary>每个元素切出来时四周留的透明边（不改变 Bounds，只影响 PNG 尺寸）。默认 0。</summary>
        public int Padding { get; init; } = 0;
    }

    /// <summary>
    /// 按 8 连通把透明背景图切成独立元素。
    /// 用 8 连通而不是 4 连通：抗锯齿/斜向相接的元素在 4 连通下会被切成碎片，
    /// 而 8 连通会把「真的挨着」的也并在一个（那些本来就该走解离，不是误切）。
    /// </summary>
    public static IReadOnlyList<Component> Split(byte[] sheetPng, Options? options = null)
    {
        options ??= new Options();
        using var sheet = SKBitmap.Decode(sheetPng)
            ?? throw new InvalidOperationException("整体提取结果无法解码，仅支持有效的 PNG/JPEG/WebP");

        var w = sheet.Width;
        var h = sheet.Height;
        if (w <= 0 || h <= 0) throw new InvalidOperationException("整体提取结果尺寸为 0");

        // 先把 alpha 采样成一张布尔图（只读一遍原图，逐像素 GetPixel 在这步做一次）。
        var solid = new bool[w * h];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
                solid[y * w + x] = sheet.GetPixel(x, y).Alpha > options.AlphaThreshold;
        }

        var visited = new bool[w * h];
        var found = new List<(BboxMask.Box Box, long Area)>();
        var stack = new Stack<(int X, int Y)>();

        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var start = y * w + x;
                if (!solid[start] || visited[start]) continue;

                // 泛洪：8 连通。
                int minX = x, minY = y, maxX = x, maxY = y;
                long area = 0;
                stack.Push((x, y));
                visited[start] = true;
                while (stack.Count > 0)
                {
                    var (cx, cy) = stack.Pop();
                    area++;
                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;

                    for (var dy = -1; dy <= 1; dy++)
                    {
                        for (var dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            var nx = cx + dx;
                            var ny = cy + dy;
                            if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                            var idx = ny * w + nx;
                            if (!solid[idx] || visited[idx]) continue;
                            visited[idx] = true;
                            stack.Push((nx, ny));
                        }
                    }
                }

                if (area < options.MinArea) continue;
                found.Add((new BboxMask.Box(minX, minY, maxX - minX + 1, maxY - minY + 1), area));
            }
        }

        // 稳定排序：先上后下、同高从左到右——切出来的编号要能对得上 agent 看到的图。
        found.Sort((a, b) =>
        {
            var byTop = a.Box.Y.CompareTo(b.Box.Y);
            return byTop != 0 ? byTop : a.Box.X.CompareTo(b.Box.X);
        });

        var pad = Math.Max(0, options.Padding);
        var result = new List<Component>(found.Count);
        for (var i = 0; i < found.Count; i++)
        {
            var (box, area) = found[i];
            result.Add(new Component(i + 1, box, CutOut(sheet, box, pad), area));
        }
        return result;
    }

    /// <summary>按矩形从整张图上抠下来（alpha 原样保留，四周可留透明边）。</summary>
    static byte[] CutOut(SKBitmap sheet, BboxMask.Box box, int padding)
    {
        var outW = box.W + padding * 2;
        var outH = box.H + padding * 2;
        using var dst = new SKBitmap(new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using (var canvas = new SKCanvas(dst))
        {
            canvas.Clear(SKColors.Transparent);
            var src = new SKRect(box.X, box.Y, box.Right, box.Bottom);
            var d = new SKRect(padding, padding, padding + box.W, padding + box.H);
            canvas.DrawBitmap(sheet, src, d);
        }
        using var data = dst.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("元素切片编码失败");
        return data.ToArray();
    }
}
