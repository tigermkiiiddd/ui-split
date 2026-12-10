using System;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Providers;

namespace SpritePipelineServer.Media;

/// <summary>
/// 后端专用参考图缩小器。保持宽高比、整幅缩放、不裁切、不补边，并保留 PNG/JPEG/WebP 格式。
/// </summary>
public sealed class SkiaReferenceImagePreprocessor : IReferenceImagePreprocessor
{
    const int MaxAttempts = 10;

    public Task<byte[]> ResizeToFitAsync(byte[] source, long maxBytes, CancellationToken ct = default)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (source.LongLength <= maxBytes) return Task.FromResult(source);
        ct.ThrowIfCancellationRequested();

        using var original = SKBitmap.Decode(source)
            ?? throw new InvalidOperationException("参考图无法解码，仅支持有效的 PNG/JPEG/WebP");
        if (original.Width <= 0 || original.Height <= 0)
            throw new InvalidOperationException("参考图尺寸无效");

        var format = DetectFormat(source);
        var quality = format == SKEncodedImageFormat.Png ? 100 : 90;
        var scale = Math.Min(0.95, Math.Sqrt((double)maxBytes / source.LongLength) * 0.95);
        var previousWidth = original.Width + 1;
        var previousHeight = original.Height + 1;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var width = Math.Max(1, (int)Math.Floor(original.Width * scale));
            var height = Math.Max(1, (int)Math.Floor(original.Height * scale));
            if (width >= previousWidth && height >= previousHeight)
            {
                if (width >= height) width = Math.Max(1, previousWidth - 1);
                else height = Math.Max(1, previousHeight - 1);
            }

            using var resized = original.Resize(
                new SKImageInfo(width, height, original.ColorType, original.AlphaType),
                new SKSamplingOptions(SKCubicResampler.Mitchell))
                ?? throw new InvalidOperationException("参考图缩放失败");
            using var encoded = resized.Encode(format, quality)
                ?? throw new InvalidOperationException("参考图编码失败");
            var bytes = encoded.ToArray();
            PipeLog.Info("ImageResize",
                $"参考图缩放 attempt={attempt} {original.Width}x{original.Height}->{width}x{height} bytes={source.LongLength}->{bytes.LongLength} limit={maxBytes}");
            if (bytes.LongLength <= maxBytes)
                return Task.FromResult(bytes);

            if (width == 1 && height == 1)
                break;
            var nextFactor = Math.Min(0.9, Math.Sqrt((double)maxBytes / bytes.LongLength) * 0.92);
            scale *= nextFactor;
            previousWidth = width;
            previousHeight = height;
        }

        throw new InvalidOperationException($"参考图缩小后仍无法降到 {maxBytes} bytes 以内");
    }

    static SKEncodedImageFormat DetectFormat(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return SKEncodedImageFormat.Jpeg;
        if (bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
            && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P')
            return SKEncodedImageFormat.Webp;
        return SKEncodedImageFormat.Png;
    }
}
