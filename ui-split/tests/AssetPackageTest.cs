using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using SkiaSharp;
using SpritePipeline.Core.Project;
using SpritePipeline.Core.Server;
using UiSplitServer.Db;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// 素材包（.<see cref="AssetPackageService"/>) 的路由级回归：
/// GET = 无 PSD 的 PNG + index.json 包；POST = 带 PSD 上传的整包（PSD 条目名 + index 指向它）；
/// 清单字段（语义、z、可见性、文字层 text/textStyle、canvas 坐标）；层名安全化与重名去重；错误路径明确报错。
/// 与 ProjectFileTest 同集合串行（草稿链是进程级单例，见该文件注释）。
/// </summary>
[Collection("ui-split-agent-serial")]
public class AssetPackageTest
{
    static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ui-split-assetpackage-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static byte[] TinyPng(int w = 8, int h = 6, int r = 40, int g = 120, int b = 200)
    {
        using var bmp = new SKBitmap(w, h);
        bmp.Erase(new SKColor((byte)r, (byte)g, (byte)b, 255));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>形如 ag-psd 产物的最小 PSD 头（本服务只校验 8BPS 魔数与随包透传）。</summary>
    static byte[] FakePsd()
    {
        var bytes = new byte[64];
        "8BPS"u8.CopyTo(bytes);
        bytes[4] = 0; bytes[5] = 1; // version 1
        for (var i = 6; i < bytes.Length; i++) bytes[i] = (byte)(i * 7);
        return bytes;
    }

    static async Task<ApiResponse> Send(ApiRouter router, string method, string path,
        string? body = null, byte[]? raw = null, string? contentType = null,
        Dictionary<string, string>? headers = null)
    {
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

    static string ScreenIdOf(ApiResponse created)
    {
        using var doc = JsonDocument.Parse(created.BodyText!);
        return doc.RootElement.GetProperty("screenId").GetString()!;
    }

    /// <summary>建界面 + 源版本（真 PNG 代表图）。</summary>
    static async Task<(string ScreenId, string VersionKey)> SeedScreenAsync(StudioApp app, string name)
    {
        var created = await Send(app.Router, "POST", "/api/screens", JsonSerializer.Serialize(new { name }));
        var screenId = ScreenIdOf(created);
        var imported = await Send(app.Router, "POST", $"/api/screen/import?screenId={screenId}",
            raw: TinyPng(), contentType: "application/octet-stream",
            headers: new Dictionary<string, string> { ["X-File-Name"] = Uri.EscapeDataString("源图.png") });
        Assert.Equal(200, imported.Status);
        using var doc = JsonDocument.Parse(imported.BodyText!);
        return (screenId, doc.RootElement.GetProperty("versionKey").GetString()!);
    }

    static ZipArchive OpenZip(byte[] bytes) => new(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);

    static byte[] ReadEntry(ZipArchive zip, string path)
    {
        var entry = zip.GetEntry(path) ?? throw new InvalidOperationException("缺条目 " + path);
        using var s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    static string ErrorOf(ApiResponse res)
    {
        using var doc = JsonDocument.Parse(res.BodyText!);
        return doc.RootElement.GetProperty("error").GetString() ?? "";
    }

    /// <summary>把上传的源版本草稿改造成多层文档（像素块 = 上传的草稿 blob）。</summary>
    static async Task<string> EditDocAsync(StudioApp app, string screenId, string versionKey, JsonArray layers)
    {
        var openRes = await Send(app.Router, "POST", $"/api/layer-draft/open?screenId={screenId}&versionKey={versionKey}", "{}");
        Assert.Equal(200, openRes.Status);
        string baseDoc;
        using (var doc = JsonDocument.Parse(openRes.BodyText!))
            baseDoc = doc.RootElement.GetProperty("draft").GetProperty("doc").GetRawText();
        var docNode = JsonNode.Parse(baseDoc)!.AsObject();
        docNode["layers"] = layers;
        var editedDoc = docNode.ToJsonString();
        var stepRes = await Send(app.Router, "POST", $"/api/layer-draft/step?screenId={screenId}&versionKey={versionKey}",
            JsonSerializer.Serialize(new { expectedRevision = 1, actor = "user", label = "多层", docAfter = JsonNode.Parse(editedDoc) }));
        Assert.Equal(200, stepRes.Status);
        return editedDoc;
    }

    static async Task<string> BlobAsync(StudioApp app, string screenId, byte[] png)
    {
        var res = await Send(app.Router, "POST", $"/api/layer-draft/blob?screenId={screenId}",
            JsonSerializer.Serialize(new { pngBase64 = Convert.ToBase64String(png) }));
        Assert.Equal(200, res.Status);
        using var doc = JsonDocument.Parse(res.BodyText!);
        return doc.RootElement.GetProperty("ref").GetString()!;
    }

    [Fact]
    public async Task ExportPackage_NoPsd_ZipsLayerPngsAndIndex()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey) = await SeedScreenAsync(app, "开始界面");
            var blob = await BlobAsync(app, screenId, TinyPng(10, 4));

            var layers = new JsonArray
            {
                Layer("L1", "pixel", "背景", blob, 0, 0, 8, 6, opacity: 1, visible: true),
                Layer("L2", "pixel", "开始游戏/按钮", blob, 2, 3, 10, 4, opacity: 0.5, visible: false),
            };
            await EditDocAsync(app, screenId, versionKey, layers);

            var res = await Send(app.Router, "GET", $"/api/screen/export-package?screenId={screenId}&versionKey={versionKey}");
            Assert.Equal(200, res.Status);
            Assert.Equal("application/zip", res.ContentType);
            Assert.Contains("filename*=UTF-8''", res.Headers!["Content-Disposition"]);
            Assert.Equal("0", res.Headers["X-Package-Has-Psd"]);

            using var zip = OpenZip(res.BodyBytes!);
            var names = zip.Entries.Select(e => e.FullName).ToList();
            Assert.Contains("index.json", names);
            Assert.DoesNotContain(names, n => n.EndsWith(".psd", StringComparison.Ordinal));
            // 层名里的 / 被安全化成 _；编号按 z 序，4 位补零。
            Assert.Contains("assets/0001_背景.png", names);
            Assert.Contains("assets/0002_开始游戏_按钮.png", names);
            // zip 内没有路径穿越。
            Assert.DoesNotContain(names, n => n.Contains("..", StringComparison.Ordinal));

            var index = JsonNode.Parse(Encoding.UTF8.GetString(ReadEntry(zip, "index.json")))!.AsObject();
            Assert.Equal(1, index["schemaVersion"]!.GetValue<int>());
            Assert.Equal(AssetPackageService.Format, index["format"]!.GetValue<string>());
            // 无 PSD 时条目为 JSON null（键在、值为空）。
            Assert.True(index.ContainsKey("psd"));
            Assert.Null(index["psd"]);
            Assert.Equal(screenId, index["screen"]!["id"]!.GetValue<string>());
            Assert.Equal("开始界面", index["screen"]!["name"]!.GetValue<string>());
            Assert.Equal(versionKey, index["version"]!.GetValue<string>());
            var outLayers = index["layers"]!.AsArray();
            Assert.Equal(2, outLayers.Count);

            var top = outLayers[1]!;
            Assert.Equal("L2", top["id"]!.GetValue<string>());
            Assert.Equal("开始游戏/按钮", top["name"]!.GetValue<string>());
            Assert.Equal("pixel", top["kind"]!.GetValue<string>());
            Assert.Null(top["semantic"]);
            Assert.Equal("assets/0002_开始游戏_按钮.png", top["file"]!.GetValue<string>());
            Assert.Equal(2, top["x"]!.GetValue<int>());
            Assert.Equal(3, top["y"]!.GetValue<int>());
            Assert.Equal(10, top["width"]!.GetValue<int>());
            Assert.Equal(4, top["height"]!.GetValue<int>());
            Assert.Equal(1, top["z"]!.GetValue<int>());
            // opacity 保持 0..1（不乘 255），visible 原样。
            Assert.Equal(0.5, top["opacity"]!.GetValue<double>(), 6);
            Assert.False(top["visible"]!.GetValue<bool>());
            // 独立 PNG = 层自己的原像素尺寸（不是摆放矩形）。
            Assert.Equal(10, top["sourceWidth"]!.GetValue<int>());
            Assert.Equal(4, top["sourceHeight"]!.GetValue<int>());
            // 像素真的在包里，且是真 PNG。
            var png = ReadEntry(zip, "assets/0002_开始游戏_按钮.png");
            Assert.Equal(0x89, png[0]);
            using var decoded = SKBitmap.Decode(png);
            Assert.Equal(10, decoded.Width);
            Assert.Equal(4, decoded.Height);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task ExportPackage_WithPsd_PutsUploadedPsdInZip()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey) = await SeedScreenAsync(app, "带 PSD 界面");
            var psd = FakePsd();

            var res = await Send(app.Router, "POST", $"/api/screen/export-package?screenId={screenId}&versionKey={versionKey}",
                raw: psd, contentType: "application/octet-stream",
                headers: new Dictionary<string, string> { ["X-File-Name"] = Uri.EscapeDataString("带 PSD 界面.psd") });
            Assert.Equal(200, res.Status);
            Assert.Equal("1", res.Headers!["X-Package-Has-Psd"]);

            using var zip = OpenZip(res.BodyBytes!);
            var psdEntries = zip.Entries.Where(e => e.FullName.EndsWith(".psd", StringComparison.Ordinal)).ToList();
            Assert.Single(psdEntries);
            Assert.Equal("带 PSD 界面.psd", psdEntries[0].FullName);
            Assert.Equal(psd, ReadEntry(zip, psdEntries[0].FullName));

            var index = JsonNode.Parse(Encoding.UTF8.GetString(ReadEntry(zip, "index.json")))!.AsObject();
            Assert.Equal("带 PSD 界面.psd", index["psd"]!.GetValue<string>());
            Assert.Contains("index.json", zip.Entries.Select(e => e.FullName));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task ExportPackage_TextLayer_CarriesTextAndStyle_SemanticFromSplitElement()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey) = await SeedScreenAsync(app, "文字界面");
            var blob = await BlobAsync(app, screenId, TinyPng(12, 5));

            var textLayer = Layer("L1", "text", "开始游戏", blob, 5, 6, 12, 5, opacity: 1, visible: true);
            textLayer["text"] = new JsonObject
            {
                ["content"] = "开始游戏",
                ["font"] = "SourceHanSans",
                ["fontSize"] = 32,
                ["fill"] = new JsonObject { ["type"] = "solid", ["color"] = "#ffffff" },
                ["stroke"] = new JsonObject { ["width"] = 2, ["fill"] = new JsonObject { ["type"] = "solid", ["color"] = "#000000" } },
                ["bold"] = true,
                ["hAlign"] = "center",
            };
            // 拆层元素标记：category 必须映射成 semantic，elementId 带出。
            textLayer["uiSplit"] = new JsonObject { ["elementId"] = "e03", ["z"] = 4 };
            await EditDocAsync(app, screenId, versionKey, new JsonArray { textLayer });

            // 在草稿所在版本上落一个拆 UI 作业，元素 e03 的 category = button。
            var job = SeedJobWithElement(db, screenId, versionKey, elementId: "e03", name: "开始游戏", category: "button");

            var res = await Send(app.Router, "GET", $"/api/screen/export-package?screenId={screenId}&versionKey={versionKey}");
            Assert.Equal(200, res.Status);
            using var zip = OpenZip(res.BodyBytes!);
            var index = JsonNode.Parse(Encoding.UTF8.GetString(ReadEntry(zip, "index.json")))!.AsObject();
            var layer = index["layers"]!.AsArray()[0]!;
            Assert.Equal("text", layer["kind"]!.GetValue<string>());
            Assert.Equal("button", layer["semantic"]!.GetValue<string>());
            Assert.Equal("e03", layer["elementId"]!.GetValue<string>());
            Assert.Equal("开始游戏", layer["text"]!.GetValue<string>());
            var style = layer["textStyle"]!.AsObject();
            Assert.Equal("SourceHanSans", style["font"]!.GetValue<string>());
            Assert.Equal(32, style["fontSize"]!.GetValue<int>());
            Assert.True(style["bold"]!.GetValue<bool>());
            Assert.Equal("#ffffff", style["fill"]!["color"]!.GetValue<string>());
            Assert.Equal(2, style["stroke"]!["width"]!.GetValue<int>());
            Assert.False(style.ContainsKey("content"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void SafeLayerStem_ReplacesIllegalChars_AndReservedNames()
    {
        Assert.Equal("a_b_c", AssetPackageService.SafeLayerStem("a/b\\c"));
        Assert.Equal("x_y", AssetPackageService.SafeLayerStem("x:y"));
        Assert.Equal("q_w", AssetPackageService.SafeLayerStem("q?w"));
        Assert.Equal("t_u", AssetPackageService.SafeLayerStem("t*u"));
        Assert.Equal("n_m", AssetPackageService.SafeLayerStem("n\"m"));
        Assert.Equal("l_g", AssetPackageService.SafeLayerStem("l<g"));
        Assert.Equal("g_t", AssetPackageService.SafeLayerStem("g>t"));
        Assert.Equal("p_pe", AssetPackageService.SafeLayerStem("p|pe"));
        Assert.Equal("c_d", AssetPackageService.SafeLayerStem("c\td"));
        Assert.Equal("layer", AssetPackageService.SafeLayerStem("  ... "));
        Assert.Equal("layer", AssetPackageService.SafeLayerStem(null));
        // Windows 保留名不生成裸名（CON.png 在某些工具下打不开）。
        Assert.Equal("_CON", AssetPackageService.SafeLayerStem("CON"));
        Assert.Equal("_com1", AssetPackageService.SafeLayerStem("com1"));
    }

    [Fact]
    public async Task ExportPackage_UnknownScreen_Returns404()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var res = await Send(app.Router, "GET", "/api/screen/export-package?screenId=scr_nope&versionKey=v1");
            Assert.Equal(404, res.Status);
            Assert.Contains("screen 不存在", ErrorOf(res));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task ExportPackage_BadPsd_Returns400()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey) = await SeedScreenAsync(app, "坏 PSD");
            var res = await Send(app.Router, "POST", $"/api/screen/export-package?screenId={screenId}&versionKey={versionKey}",
                raw: new byte[] { 1, 2, 3, 4, 5 }, contentType: "application/octet-stream",
                headers: new Dictionary<string, string> { ["X-File-Name"] = "x.psd" });
            Assert.Equal(400, res.Status);
            Assert.Contains("PSD", ErrorOf(res));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ---------------------------------------------------------------- 夹具

    static JsonObject Layer(string id, string kind, string name, string url,
        double x, double y, double w, double h, double opacity, bool visible)
        => new()
        {
            ["id"] = id,
            ["kind"] = kind,
            ["name"] = name,
            ["url"] = url,
            ["srcW"] = w,
            ["srcH"] = h,
            ["x"] = x,
            ["y"] = y,
            ["w"] = w,
            ["h"] = h,
            ["opacity"] = opacity,
            ["visible"] = visible,
        };

    /// <summary>直接落一个最小拆 UI 作业（只含语义对位需要的元素字段）。</summary>
    static string SeedJobWithElement(StudioDb db, string screenId, string versionKey,
        string elementId, string name, string category)
    {
        var job = new SpritePipeline.Core.UiSplit.UiSplitJob
        {
            JobId = "job_" + Guid.NewGuid().ToString("N")[..8],
            ScreenId = screenId,
            SourceVersionKey = versionKey,
            Status = SpritePipeline.Core.UiSplit.UiSplitJob.StatusRunning,
        };
        job.Elements.Add(new SpritePipeline.Core.UiSplit.UiSplitElement
        {
            Id = elementId,
            Name = name,
            Category = category,
            Z = 4,
        });
        var row = SpritePipeline.Core.UiSplit.UiSplitJobRows.FromJob(job, 0);
        Assert.True(((SpritePipeline.Core.Store.IStudioStore)db).TrySaveUiSplitJob(row, 0));
        return job.JobId;
    }
}
