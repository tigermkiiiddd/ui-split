using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using SpritePipeline.Core.Server;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>静态文件出口：文本类 gzip 往返一致、缓存复用、/assets/ 哈希资源永久缓存、其余不缓存。</summary>
public class StaticFileCacheTest
{
    [Fact]
    public void Gzip_roundtrip_and_cache_headers()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sfc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "assets"));
        try
        {
            var js = Path.Combine(dir, "assets", "index-abc123.js");
            var html = Path.Combine(dir, "index.html");
            var jsText = string.Concat(Enumerable.Repeat("const x = 1;\n", 500));
            File.WriteAllText(js, jsText);
            File.WriteAllText(html, "<!doctype html>");

            var gz = StaticFileCache.Load(js, "/assets/index-abc123.js", acceptGzip: true);
            Assert.True(gz.Gzipped);
            Assert.Equal("public, max-age=31536000, immutable", gz.CacheControl);
            Assert.Equal("text/javascript; charset=utf-8", gz.ContentType);
            using (var ms = new MemoryStream(gz.Body))
            using (var z = new GZipStream(ms, CompressionMode.Decompress))
            using (var outMs = new MemoryStream())
            {
                z.CopyTo(outMs);
                Assert.Equal(jsText, System.Text.Encoding.UTF8.GetString(outMs.ToArray()));
            }
            Assert.True(gz.Body.Length < jsText.Length / 4);

            // 第二次命中缓存：同一份 gzip 数组，不重新压缩
            var again = StaticFileCache.Load(js, "/assets/index-abc123.js", acceptGzip: true);
            Assert.Same(gz.Body, again.Body);

            // 不接受 gzip：原样字节、无 Content-Encoding 标记
            var raw = StaticFileCache.Load(js, "/assets/index-abc123.js", acceptGzip: false);
            Assert.False(raw.Gzipped);
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(jsText), raw.Body);

            var page = StaticFileCache.Load(html, "/index.html", acceptGzip: true);
            Assert.Equal("no-cache", page.CacheControl);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
