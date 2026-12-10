using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using SkiaSharp;
using SpritePipeline.Core.Server;
using UiSplitServer.Db;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// screens / 导入 / 资产直出路由的派发级回归（不经过 HttpListener——本会话环境起不了监听，见环境口径）。
/// </summary>
public class StudioRoutesTest
{
    static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ui-split-route-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static byte[] TinyPng()
    {
        using var bmp = new SKBitmap(8, 6);
        bmp.Erase(new SKColor(40, 120, 200, 255));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    static async Task<ApiResponse> Send(ApiRouter router, string method, string path, string? body = null, byte[]? raw = null, string? contentType = null, Dictionary<string, string>? headers = null)
    {
        // 与 HttpServer 同口径拆 path/query：路由按 (method, 不含 query 的 path) 精确匹配。
        var qAt = path.IndexOf('?');
        var req = new ApiRequest
        {
            Method = method,
            Path = qAt >= 0 ? path[..qAt] : path,
            Query = qAt >= 0 ? path[(qAt + 1)..] : "",
            Body = body ?? "",
            RawBody = raw,
            BodyContentType = contentType ?? "",
        };
        if (headers != null) foreach (var kv in headers) req.Headers[kv.Key] = kv.Value;
        var res = await router.DispatchAsync(req, default);
        Assert.NotNull(res);
        return res!;
    }

    [Fact]
    public async Task ScreensCrud_Layout_Roundtrip()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });

            var created = await Send(app.Router, "POST", "/api/screens", "{\"name\":\"主界面\"}");
            Assert.Equal(200, created.Status);
            using (var doc = JsonDocument.Parse(created.BodyText!))
            {
                var screenId = doc.RootElement.GetProperty("screenId").GetString()!;
                Assert.StartsWith("scr_", screenId);

                var badLayout = await Send(app.Router, "POST", "/api/screen/layout",
                    JsonSerializer.Serialize(new { screenId, layout = (string?)null }));
                Assert.Equal(400, badLayout.Status);

                // 老形状（自造节点树）不是 MOSS 版面：必须精确拒收，说清缺 summary。
                var oldShape = await Send(app.Router, "POST", "/api/screen/layout",
                    "{\"screenId\":\"" + screenId + "\",\"layout\":{\"nodes\":[{\"id\":\"n1\",\"bbox\":{\"x\":1,\"y\":2,\"w\":3,\"h\":4}}]}}");
                Assert.Equal(400, oldShape.Status);
                Assert.Contains("summary", oldShape.BodyText);

                var layout = await Send(app.Router, "POST", "/api/screen/layout",
                    "{\"screenId\":\"" + screenId + "\",\"layout\":{\"width\":128,\"height\":128," +
                    "\"summary\":{\"caption\":\"测试\",\"canvas\":\"single\"},\"items\":[{\"label\":\"object\",\"caption\":\"块\",\"rect\":{\"x\":1,\"y\":2,\"w\":3,\"h\":4}}]}}");
                Assert.Equal(200, layout.Status);

                var fetched = await Send(app.Router, "GET", $"/api/screen?screenId={screenId}");
                Assert.Equal(200, fetched.Status);
                // 缺失 id 的条目经 ScreenLayout.Read + Serialize 自动补齐稳定 id（m01）并规范化落库。
                Assert.Contains("m01", fetched.BodyText);

                var renamed = await Send(app.Router, "POST", "/api/screen/rename",
                    JsonSerializer.Serialize(new { screenId, name = "改名" }));
                Assert.Equal(200, renamed.Status);

                var deleted = await Send(app.Router, "DELETE", $"/api/screen?screenId={screenId}");
                Assert.Equal(200, deleted.Status);
                var gone = await Send(app.Router, "GET", $"/api/screen?screenId={screenId}");
                Assert.Equal(404, gone.Status);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Import_CreatesSourceVersion_AndAssetServes()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });

            var created = await Send(app.Router, "POST", "/api/screens", "{\"name\":\"导入冒烟\"}");
            string screenId;
            using (var doc = JsonDocument.Parse(created.BodyText!))
                screenId = doc.RootElement.GetProperty("screenId").GetString()!;

            // 坏体：非图片字节 → 400（出错处如实报错）
            var bad = await Send(app.Router, "POST", $"/api/screen/import?screenId={screenId}",
                raw: new byte[] { 1, 2, 3 }, contentType: "application/octet-stream",
                headers: new Dictionary<string, string> { ["X-File-Name"] = "x.png" });
            Assert.Equal(400, bad.Status);

            // 好体：真 PNG → 200 + 版本 + 指针
            var png = TinyPng();
            var ok = await Send(app.Router, "POST", $"/api/screen/import?screenId={screenId}",
                raw: png, contentType: "application/octet-stream",
                headers: new Dictionary<string, string> { ["X-File-Name"] = Uri.EscapeDataString("界面.png") });
            Assert.Equal(200, ok.Status);
            string variantId;
            using (var doc = JsonDocument.Parse(ok.BodyText!))
            {
                Assert.Equal(screenId, doc.RootElement.GetProperty("screenId").GetString());
                Assert.Equal(8, doc.RootElement.GetProperty("width").GetInt32());
                Assert.Equal(6, doc.RootElement.GetProperty("height").GetInt32());
                variantId = doc.RootElement.GetProperty("variantId").GetString()!;
            }
            var screen = db.GetScreen(screenId);
            Assert.NotNull(screen);
            Assert.NotNull(screen!.CurrentVersionId);
            var version = db.GetVersion(screenId, screen.CurrentVersionId!);
            Assert.NotNull(version);
            Assert.Equal(variantId, version!.VariantId);

            // 资产直出：ETag=variantId + IfNoneMatch 回填（304 协商在 HttpServer 写响应层做，路由层只带字段）
            var asset = await Send(app.Router, "GET", $"/api/asset?variantId={Uri.EscapeDataString(variantId)}",
                headers: new Dictionary<string, string> { ["If-None-Match"] = variantId });
            Assert.Equal(200, asset.Status);
            Assert.Equal(variantId, asset.ETag);
            Assert.Equal(variantId, asset.IfNoneMatch);

            var asset2 = await Send(app.Router, "GET", $"/api/asset?variantId={Uri.EscapeDataString(variantId)}");
            Assert.Equal(200, asset2.Status);
            Assert.Equal("image/png", asset2.ContentType);
            Assert.NotNull(asset2.FileBodyPath);
            Assert.True(File.Exists(asset2.FileBodyPath));
            Assert.Equal(png.Length, new FileInfo(asset2.FileBodyPath!).Length);

            var missing = await Send(app.Router, "GET", "/api/asset?variantId=scr_x/y/nope/v0.png");
            Assert.Equal(404, missing.Status);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
