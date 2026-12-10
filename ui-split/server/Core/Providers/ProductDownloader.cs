using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace SpritePipeline.Core.Providers;

/// <summary>取产物字节回调：TaskRegistry 传入 onProgress，下载方逐块上报（已收字节，总字节；总字节 null=响应无 Content-Length）。</summary>
public delegate Task<byte[]> DownloadProductBytes(CancellationToken ct, Action<long, long?>? onProgress);

/// <summary>一次取整组产物（Midjourney grid 等多产物）：进度语义由 provider 自定（如逐张累计、总字节未知传 null）。</summary>
public delegate Task<byte[][]> DownloadProductGroup(CancellationToken ct, Action<long, long?>? onProgress);

/// <summary>
/// 产物字节流式下载：ResponseHeadersRead + 分块拷贝，逐块回调进度（供「下载中」百分比进度条与后台里程碑日志）。
/// 各 provider 统一经此下载产物——GetByteArrayAsync 一把梭拿不到中间进度。
/// </summary>
public static class ProductDownloader
{
    public static async Task<byte[]> DownloadAsync(HttpClient http, string url, CancellationToken ct, Action<long, long?>? onProgress)
    {
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength;
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        using var dst = new MemoryStream();
        var buffer = new byte[81920];
        long received = 0;
        int read;
        while ((read = await src.ReadAsync(buffer, ct)) > 0)
        {
            dst.Write(buffer, 0, read);
            received += read;
            onProgress?.Invoke(received, total);
        }
        return dst.ToArray();
    }
}
