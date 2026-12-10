using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;

namespace SpritePipeline.Core.Server;

/// <summary>
/// 网页静态文件出口：内存缓存（按路径 + mtime + 长度失效）、文本类 gzip、Cache-Control 口径。
/// 云端首屏慢的主因是整包 JS 每次裸传；这里只决定「怎么发」，不碰路径安全（路径校验在 HttpServer.ServeStatic）。
/// </summary>
public static class StaticFileCache
{
    sealed record Entry(DateTime Stamp, long Length, byte[] Raw, byte[]? Gzip);

    static readonly ConcurrentDictionary<string, Entry> _cache = new(StringComparer.OrdinalIgnoreCase);

    public sealed record Served(string ContentType, byte[] Body, bool Gzipped, string CacheControl);

    /// <summary>
    /// urlPath 为请求路径（如 /assets/index-abc.js），只用来判断是否 Vite 哈希资源（/assets/ 下，可永久缓存）。
    /// acceptGzip 来自 Accept-Encoding 是否含 gzip。
    /// </summary>
    public static Served Load(string abs, string urlPath, bool acceptGzip)
    {
        var stamp = File.GetLastWriteTimeUtc(abs);
        var length = new FileInfo(abs).Length;
        if (!_cache.TryGetValue(abs, out var e) || e.Stamp != stamp || e.Length != length)
        {
            var raw = File.ReadAllBytes(abs);
            e = new Entry(stamp, raw.LongLength, raw, IsCompressible(abs) ? Gzip(raw) : null);
            _cache[abs] = e;
        }
        var gz = acceptGzip && e.Gzip != null;
        var cc = urlPath.TrimStart('/').StartsWith("assets/", StringComparison.Ordinal)
            ? "public, max-age=31536000, immutable"
            : "no-cache";
        return new Served(GuessContentType(abs), gz ? e.Gzip! : e.Raw, gz, cc);
    }

    public static string GuessContentType(string abs)
    {
        var ext = Path.GetExtension(abs).ToLowerInvariant();
        return ext switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".woff2" => "font/woff2",
            ".ico" => "image/x-icon",
            _ => "application/octet-stream",
        };
    }

    public static bool IsCompressible(string abs)
    {
        var ct = GuessContentType(abs);
        return ct.StartsWith("text/", StringComparison.Ordinal)
            || ct.StartsWith("application/json", StringComparison.Ordinal)
            || ct.StartsWith("image/svg+xml", StringComparison.Ordinal);
    }

    static byte[] Gzip(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }
}
