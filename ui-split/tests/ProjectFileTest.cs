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
using SpritePipeline.Core.Agent;
using SpritePipeline.Core.Canvases;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Project;
using SpritePipeline.Core.Server;
using SpritePipeline.Core.Store;
using SpritePipeline.Core.Tasks;
using SpritePipeline.Core.UiSplit;
using UiSplitServer.Db;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// 工程文件（.uisp.zip）的往返回归：导出 → 导入 → 同一份文档/资产/会话复原；
/// 以及坏清单（schema 版本不符、format 不符、资产哈希不符、缺资产）逐条明确拒收，不做静默兼容。
///
/// 走路由派发（与 StudioRoutesTest 同口径，不经过 HttpListener）：导出/导入都是真实 HTTP 形状的
/// octet-stream + Content-Disposition。
/// 与 SessionKeyTest 同一串行集合：草稿链（UiSplitRuntime）是进程级单例，装配一次就绑着当时的 StudioApp，
/// 并行跑会让别的用例建的后端找回前一个后端的连接。
/// </summary>
[Collection("ui-split-agent-serial")]
public class ProjectFileTest
{
    static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ui-split-projectfile-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static byte[] TinyPng(int w = 8, int h = 6)
    {
        using var bmp = new SKBitmap(w, h);
        bmp.Erase(new SKColor(40, 120, 200, 255));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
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

    /// <summary>建一块界面 + 一个源版本（真 PNG 代表图），返回 (screenId, versionKey, variantId)。</summary>
    static async Task<(string ScreenId, string VersionKey, string VariantId)> SeedScreenAsync(StudioApp app, string name = "工程界面")
    {
        var created = await Send(app.Router, "POST", "/api/screens", JsonSerializer.Serialize(new { name }));
        var screenId = ScreenIdOf(created);
        var imported = await Send(app.Router, "POST", $"/api/screen/import?screenId={screenId}",
            raw: TinyPng(), contentType: "application/octet-stream",
            headers: new Dictionary<string, string> { ["X-File-Name"] = Uri.EscapeDataString("源图.png") });
        Assert.Equal(200, imported.Status);
        using var doc = JsonDocument.Parse(imported.BodyText!);
        return (screenId, doc.RootElement.GetProperty("versionKey").GetString()!,
            doc.RootElement.GetProperty("variantId").GetString()!);
    }

    static Dictionary<string, string> FileNameHeader(string name)
        => new() { ["X-File-Name"] = Uri.EscapeDataString(name) };

    /// <summary>错误信封 {"error":"…"} 里的正文（JSON 序列化把中文转义了，解析回原文再断言）。</summary>
    static string ErrorOf(ApiResponse res)
    {
        using var doc = JsonDocument.Parse(res.BodyText!);
        return doc.RootElement.GetProperty("error").GetString() ?? "";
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

    /// <summary>改写 zip 里的某个条目（坏清单用例用）。</summary>
    static byte[] RewriteEntry(byte[] zipBytes, string path, byte[] content)
    {
        using var input = new ZipArchive(new MemoryStream(zipBytes, writable: false), ZipArchiveMode.Read);
        using var output = new MemoryStream();
        using (var outZip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in input.Entries)
            {
                var dst = outZip.CreateEntry(entry.FullName);
                using var es = entry.Open();
                using var ds = dst.Open();
                if (entry.FullName == path) ds.Write(content, 0, content.Length);
                else es.CopyTo(ds);
            }
        }
        return output.ToArray();
    }

    // ---------------------------------------------------------------- 往返

    [Fact]
    public async Task ExportImport_RoundTrip_RestoresDocAssetsAndSession()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, sourceVariant) = await SeedScreenAsync(app, "往返界面");

            // 编辑一步：在草稿文档里加一个图层（引用已登记资产）并写会话态（参考图 + 参考线）。
            var openRes = await Send(app.Router, "POST", $"/api/layer-draft/open?screenId={screenId}&versionKey={versionKey}", "{}");
            Assert.Equal(200, openRes.Status);
            string baseDoc;
            using (var doc = JsonDocument.Parse(openRes.BodyText!))
                baseDoc = doc.RootElement.GetProperty("draft").GetProperty("doc").GetRawText();

            // 先上传一个像素块（模拟人改过的层），文档引用它。
            var pngBytes = TinyPng(4, 3);
            var blobRes = await Send(app.Router, "POST", $"/api/layer-draft/blob?screenId={screenId}",
                JsonSerializer.Serialize(new { pngBase64 = Convert.ToBase64String(pngBytes) }));
            Assert.Equal(200, blobRes.Status);
            string blobRef;
            using (var doc = JsonDocument.Parse(blobRes.BodyText!))
                blobRef = doc.RootElement.GetProperty("ref").GetString()!;

            var docNode = JsonNode.Parse(baseDoc)!.AsObject();
            var layers = docNode["layers"]!.AsArray();
            layers.Add(new JsonObject
            {
                ["id"] = "L2", ["kind"] = "pixel", ["name"] = "手改层",
                ["url"] = blobRef, ["srcW"] = 4, ["srcH"] = 3,
                ["x"] = 1, ["y"] = 2, ["w"] = 4, ["h"] = 3, ["opacity"] = 0.6, ["visible"] = true,
            });
            var editedDoc = docNode.ToJsonString();

            var stepRes = await Send(app.Router, "POST", $"/api/layer-draft/step?screenId={screenId}&versionKey={versionKey}",
                JsonSerializer.Serialize(new { expectedRevision = 1, actor = "user", label = "加层", docAfter = JsonNode.Parse(editedDoc) }));
            Assert.Equal(200, stepRes.Status);

            var sessionJson = """{"reference":{"label":"参考","opacity":0.4,"visible":true,"url":"/api/gen?id=""" +
                              Uri.EscapeDataString(sourceVariant) + "\"},\"guides\":[{\"axis\":\"x\",\"pos\":12}]}";
            var sessionRes = await Send(app.Router, "POST", $"/api/layer-draft/session?screenId={screenId}&versionKey={versionKey}",
                JsonSerializer.Serialize(new { session = JsonNode.Parse(sessionJson) }));
            Assert.Equal(200, sessionRes.Status);

            // 导出：zip + Content-Disposition。
            var exported = await Send(app.Router, "GET", $"/api/project-file?screenId={screenId}&versionKey={versionKey}");
            Assert.Equal(200, exported.Status);
            Assert.Equal("application/zip", exported.ContentType);
            Assert.NotNull(exported.BodyBytes);
            Assert.True(exported.Headers!.ContainsKey("Content-Disposition"));
            Assert.Contains("filename*=UTF-8''", exported.Headers["Content-Disposition"]);
            var zipBytes = exported.BodyBytes!;

            string manifestText;
            using (var zip = OpenZip(zipBytes))
            {
                Assert.NotNull(zip.GetEntry("manifest.json"));
                Assert.NotNull(zip.GetEntry("layerdoc.json"));
                Assert.NotNull(zip.GetEntry("session.json"));
                Assert.NotNull(zip.GetEntry("composite.png"));
                Assert.Contains(zip.Entries, e => e.FullName.StartsWith("assets/", StringComparison.Ordinal));
                manifestText = Encoding.UTF8.GetString(ReadEntry(zip, "manifest.json"));
                // 清单里的文档与导出的文档一致（草稿编辑态，不是版本种子）
                var layerDoc = Encoding.UTF8.GetString(ReadEntry(zip, "layerdoc.json"));
                Assert.Contains("手改层", layerDoc);
                Assert.Contains(blobRef, layerDoc);
            }
            using (var manifest = JsonDocument.Parse(manifestText))
            {
                Assert.Equal("ui-split-project", manifest.RootElement.GetProperty("format").GetString());
                Assert.Equal(1, manifest.RootElement.GetProperty("schemaVersion").GetInt32());
                Assert.Equal(screenId, manifest.RootElement.GetProperty("screenId").GetString());
                Assert.Equal(versionKey, manifest.RootElement.GetProperty("versionKey").GetString());
                Assert.True(manifest.RootElement.GetProperty("draftHasChanges").GetBoolean());
                Assert.True(manifest.RootElement.GetProperty("assets").GetArrayLength() >= 2);
            }

            // 导入到**另一个**后端（空库）：界面/版本/草稿/资产全部从 zip 复原。
            var dir2 = TempDir();
            try
            {
                using var db2 = StudioDb.Open(Path.Combine(dir2, "studio.db"));
                var app2 = new StudioApp(db2, new Options { Root = dir2 });
                var imported = await Send(app2.Router, "POST", "/api/project-file/import",
                    raw: zipBytes, contentType: "application/octet-stream",
                    headers: FileNameHeader("往返界面.uisp.zip"));
                Assert.Equal(200, imported.Status);
                using (var doc = JsonDocument.Parse(imported.BodyText!))
                {
                    Assert.Equal(screenId, doc.RootElement.GetProperty("screenId").GetString());
                    Assert.Equal(versionKey, doc.RootElement.GetProperty("versionKey").GetString());
                    Assert.True(doc.RootElement.GetProperty("screenCreated").GetBoolean());
                    Assert.True(doc.RootElement.GetProperty("versionCreated").GetBoolean());
                    // 新建版本时 layer_doc 就是导入文档本身：编辑态被复原成"已保存"，不再有未保存差异。
                    Assert.False(doc.RootElement.GetProperty("draftHasChanges").GetBoolean());
                }

                // 界面与版本都在，且文档**逐节点相等**（含草稿像素块引用原样可用）。
                Assert.NotNull(db2.GetScreen(screenId));
                var version2 = db2.GetVersion(screenId, versionKey);
                Assert.NotNull(version2);
                Assert.Equal(8, version2!.Width);
                Assert.Equal(6, version2.Height);

                var draftGet = await Send(app2.Router, "GET", $"/api/layer-draft?screenId={screenId}&versionKey={versionKey}");
                Assert.Equal(200, draftGet.Status);
                using (var doc = JsonDocument.Parse(draftGet.BodyText!))
                {
                    var docEl = doc.RootElement.GetProperty("draft").GetProperty("doc");
                    Assert.True(JsonNode.DeepEquals(JsonNode.Parse(editedDoc), JsonNode.Parse(docEl.GetRawText())),
                        "导入后的文档必须与导出时的编辑态逐节点相等");
                    // 会话态一并复原
                    Assert.Equal(JsonValueKind.Object, doc.RootElement.GetProperty("session").ValueKind);
                }

                // 草稿像素块按字节哈希恢复：/api/layer-draft/blob 能取回同一字节。
                using (var doc = JsonDocument.Parse(draftGet.BodyText!))
                {
                    var url = doc.RootElement.GetProperty("draft").GetProperty("doc")
                        .GetProperty("layers")[1].GetProperty("url").GetString()!;
                    Assert.StartsWith("draft-blob:", url);
                    var hash = url["draft-blob:".Length..];
                    var blob = await Send(app2.Router, "GET", $"/api/layer-draft/blob?screenId={screenId}&hash={hash}");
                    Assert.Equal(200, blob.Status);
                    Assert.Equal(pngBytes.Length, blob.BodyBytes!.Length);
                }

                // 代表图资产也复原了：/api/asset 能取到版本的代表图字节。
                var asset = await Send(app2.Router, "GET", $"/api/asset?variantId={Uri.EscapeDataString(version2.VariantId)}");
                Assert.Equal(200, asset.Status);
                Assert.True(File.Exists(asset.FileBodyPath));
            }
            finally
            {
                try { Directory.Delete(dir2, recursive: true); } catch { }
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Import_SameProjectTwice_IsIdempotent()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, _) = await SeedScreenAsync(app, "重复导入");

            var exported = await Send(app.Router, "GET", $"/api/project-file?screenId={screenId}&versionKey={versionKey}");
            Assert.Equal(200, exported.Status);
            var zipBytes = exported.BodyBytes!;

            var first = await Send(app.Router, "POST", "/api/project-file/import",
                raw: zipBytes, contentType: "application/octet-stream", headers: FileNameHeader("x.uisp.zip"));
            Assert.Equal(200, first.Status);
            var second = await Send(app.Router, "POST", "/api/project-file/import",
                raw: zipBytes, contentType: "application/octet-stream", headers: FileNameHeader("x.uisp.zip"));
            Assert.Equal(200, second.Status);
            using (var doc = JsonDocument.Parse(second.BodyText!))
            {
                // 第二次：界面/版本已存在 → 不新建（不覆盖、不重复建行）。
                Assert.False(doc.RootElement.GetProperty("screenCreated").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("versionCreated").GetBoolean());
            }
            // 版本行只有一条（primary key 没被重复写坏）。
            Assert.Single(db.ListVersions(screenId));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ---------------------------------------------------------------- 坏清单拒收

    [Fact]
    public async Task Import_RejectsWrongSchemaVersion_Explicitly()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, _) = await SeedScreenAsync(app, "坏清单");

            var exported = await Send(app.Router, "GET", $"/api/project-file?screenId={screenId}&versionKey={versionKey}");
            var zipBytes = exported.BodyBytes!;

            string manifestText;
            using (var zip = OpenZip(zipBytes)) manifestText = Encoding.UTF8.GetString(ReadEntry(zip, "manifest.json"));
            var manifest = JsonNode.Parse(manifestText)!.AsObject();
            manifest["schemaVersion"] = 999;
            var bad = RewriteEntry(zipBytes, "manifest.json", Encoding.UTF8.GetBytes(manifest.ToJsonString()));

            var res = await Send(app.Router, "POST", "/api/project-file/import",
                raw: bad, contentType: "application/octet-stream", headers: FileNameHeader("bad.uisp.zip"));
            Assert.Equal(400, res.Status);
            Assert.Contains("schemaVersion", ErrorOf(res));
            Assert.Contains("999", ErrorOf(res));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Import_RejectsForeignFormat_AndTamperedAssets()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, _) = await SeedScreenAsync(app, "坏体");

            var exported = await Send(app.Router, "GET", $"/api/project-file?screenId={screenId}&versionKey={versionKey}");
            var zipBytes = exported.BodyBytes!;

            // 1) format 不符
            string manifestText;
            using (var zip = OpenZip(zipBytes)) manifestText = Encoding.UTF8.GetString(ReadEntry(zip, "manifest.json"));
            var manifest = JsonNode.Parse(manifestText)!.AsObject();
            manifest["format"] = "some-other-tool";
            var foreign = RewriteEntry(zipBytes, "manifest.json", Encoding.UTF8.GetBytes(manifest.ToJsonString()));
            var res1 = await Send(app.Router, "POST", "/api/project-file/import",
                raw: foreign, contentType: "application/octet-stream", headers: FileNameHeader("f.zip"));
            Assert.Equal(400, res1.Status);
            Assert.Contains("format", ErrorOf(res1));

            // 2) 资产字节被改（哈希不符）
            string assetPath;
            using (var zip = OpenZip(zipBytes))
            {
                var entry = zip.Entries.First(e => e.FullName.StartsWith("assets/", StringComparison.Ordinal));
                assetPath = entry.FullName;
            }
            var tampered = RewriteEntry(zipBytes, assetPath, new byte[] { 1, 2, 3, 4 });
            var res2 = await Send(app.Router, "POST", "/api/project-file/import",
                raw: tampered, contentType: "application/octet-stream", headers: FileNameHeader("t.zip"));
            Assert.Equal(400, res2.Status);
            // 错误信封是 JSON（中文被转义成 \uXXXX），解析出来再断言正文。
            Assert.Contains("哈希", ErrorOf(res2));

            // 3) 缺 manifest.json
            var noManifest = RewriteEntry(zipBytes, "manifest.json", Array.Empty<byte>());
            var res3 = await Send(app.Router, "POST", "/api/project-file/import",
                raw: new byte[] { 0x50, 0x4b, 0x03, 0x04 }, contentType: "application/octet-stream", headers: FileNameHeader("n.zip"));
            Assert.Equal(400, res3.Status);

            // 4) 根本不是 zip
            var res4 = await Send(app.Router, "POST", "/api/project-file/import",
                raw: Encoding.UTF8.GetBytes("not a zip"), contentType: "application/octet-stream", headers: FileNameHeader("x.zip"));
            Assert.Equal(400, res4.Status);
            Assert.Contains("zip", ErrorOf(res4));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Import_RejectsDocReferencingAssetMissingFromArchive()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, _) = await SeedScreenAsync(app, "缺资产");

            var exported = await Send(app.Router, "GET", $"/api/project-file?screenId={screenId}&versionKey={versionKey}");
            var zipBytes = exported.BodyBytes!;

            // 往文档里塞一个工程里没有的变体引用：必须拒收（不静默给空层）。
            byte[] docBytes;
            using (var z = OpenZip(zipBytes)) docBytes = ReadEntry(z, "layerdoc.json");
            var docNode = JsonNode.Parse(Encoding.UTF8.GetString(docBytes))!.AsObject();
            docNode["layers"]!.AsArray().Add(new JsonObject
            {
                ["id"] = "L9", ["kind"] = "pixel", ["name"] = "幽灵层",
                ["url"] = "/api/gen?id=" + Uri.EscapeDataString("scr_ghost/c/t/v0.png"),
                ["srcW"] = 4, ["srcH"] = 4, ["x"] = 0, ["y"] = 0, ["w"] = 4, ["h"] = 4,
                ["opacity"] = 1, ["visible"] = true,
            });
            var bad = RewriteEntry(zipBytes, "layerdoc.json", Encoding.UTF8.GetBytes(docNode.ToJsonString()));
            var res = await Send(app.Router, "POST", "/api/project-file/import",
                raw: bad, contentType: "application/octet-stream", headers: FileNameHeader("ghost.zip"));
            Assert.Equal(400, res.Status);
            Assert.Contains("manifest.assets", ErrorOf(res));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ---------------------------------------------------------------- 导出侧拒收

    [Fact]
    public async Task Export_UnknownScreenOrVersion_404_AndMissingParams_400()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, _) = await SeedScreenAsync(app, "导出拒收");

            var noScreen = await Send(app.Router, "GET", "/api/project-file");
            Assert.Equal(400, noScreen.Status);

            var ghost = await Send(app.Router, "GET", "/api/project-file?screenId=scr_ghost&versionKey=v1");
            Assert.Equal(404, ghost.Status);

            var ghostVersion = await Send(app.Router, "GET", $"/api/project-file?screenId={screenId}&versionKey=v_missing");
            Assert.Equal(404, ghostVersion.Status);

            var ok = await Send(app.Router, "GET", $"/api/project-file?screenId={screenId}&versionKey={versionKey}");
            Assert.Equal(200, ok.Status);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>导入带看图附图的 sessions.json：附图落库即占位文本（同一写入口，用户决定 2026-11-29）。</summary>
    [Fact]
    public async Task Import_SessionsJsonWithImageParts_StoresPlaceholder()
    {
        var dir = TempDir();
        var dir2 = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var screenId = ScreenIdOf(await Send(app.Router, "POST", "/api/screens", JsonSerializer.Serialize(new { name = "图附件导入" })));
            const string sid = "sess-img-import-1";
            db.CreateAgentSession(new AgentSessionRow
            {
                SessionId = sid, ScreenId = screenId,
                Title = "图导入", Status = "active", CreatedAt = 1000, UpdatedAt = 2000,
            });
            db.AppendAgentMessage(sid, new AgentChatMessage { Id = "m1", Role = "user", Text = "看图", CreatedAt = 1001 });
            db.AppendAgentLlm(sid, new AgentLlmMessage { Role = "user", Content = "看图", DisplayId = "m1" });
            var exported = await Send(app.Router, "GET", $"/api/project-file?screenId={screenId}");
            Assert.Equal(200, exported.Status);

            // 改写 sessions.json：在 LLM 轨末尾塞一条带 data URI 的看图附图（模拟旧版本导出的文件）。
            var imageLlm = JsonNode.Parse("""
                {"role":"user","content":[{"type":"text","text":"（上面 1 张图是刚才 ui_split_view 里看图工具返回的画面）"},{"type":"image_url","image_url":{"url":"data:image/png;base64,AAAA"}}]}
                """)!;
            var rewritten = new MemoryStream();
            using (var src = OpenZip(exported.BodyBytes!))
            using (var dst = new ZipArchive(rewritten, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var entry in src.Entries)
                {
                    var outEntry = dst.CreateEntry(entry.FullName);
                    using var outStream = outEntry.Open();
                    if (entry.FullName == "sessions.json")
                    {
                        var doc = JsonNode.Parse(ReadEntry(src, "sessions.json"))!;
                        doc["sessions"]![0]!["llm"]!.AsArray().Add(imageLlm.DeepClone());
                        outStream.Write(Encoding.UTF8.GetBytes(doc.ToJsonString()));
                    }
                    else
                    {
                        using var inStream = entry.Open();
                        inStream.CopyTo(outStream);
                    }
                }
            }

            using var db2 = StudioDb.Open(Path.Combine(dir2, "studio.db"));
            var app2 = new StudioApp(db2, new Options { Root = dir2 });
            var imported = await Send(app2.Router, "POST", "/api/project-file/import",
                raw: rewritten.ToArray(), contentType: "application/octet-stream", headers: FileNameHeader("图附件.uisp.zip"));
            Assert.Equal(200, imported.Status);

            var persisted = JsonSerializer.Serialize(db2.ListAgentLlm(sid),
                new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            Assert.Contains(AgentSessionOps.ImageOmittedText, persisted);
            Assert.Contains("ui_split_view 里看图工具返回的画面", persisted);
            Assert.DoesNotContain("base64,", persisted);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { Directory.Delete(dir2, recursive: true); } catch { }
        }
    }

    /// <summary>前端本地剥离看图附图用的占位文本与后端唯一出处保持一致（web/src/storage/sessionImages.ts）。</summary>
    [Fact]
    public void ImageOmittedText_MatchesWebCopy()
    {
        // 从本测试源文件位置向上找仓库根（xunit 会影子复制程序集，BaseDirectory 不可靠）
        var dir = Path.GetDirectoryName(SourceFileOf());
        while (dir != null && !Directory.Exists(Path.Combine(dir, "ui-split", "web")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        var web = File.ReadAllText(Path.Combine(dir!, "ui-split", "web", "src", "storage", "sessionImages.ts"));
        Assert.Contains(AgentSessionOps.ImageOmittedText, web);
    }

    static string SourceFileOf([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    // ---------------------------------------------------------------- 无版本界面往返

    [Fact]
    public async Task NoVersionScreen_RoundTrip_KeepsLayoutAndSessionsLlm()
    {
        var dir = TempDir();
        var dir2 = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var screenId = ScreenIdOf(await Send(app.Router, "POST", "/api/screens", JsonSerializer.Serialize(new { name = "无版本界面" })));
            const string layout = """{"width":390,"items":[{"id":"a"}]}""";
            db.SetScreenLayout(screenId, layout, "2026-11-29T00:00:00Z");

            const string sid = "sess-noversion-1";
            db.CreateAgentSession(new AgentSessionRow
            {
                SessionId = sid, ScreenId = screenId,
                Title = "无版本会话", Status = "active", CreatedAt = 1000, UpdatedAt = 2000,
            });
            db.AppendAgentMessage(sid, new AgentChatMessage { Id = "m1", Role = "user", Text = "排一个布局", CreatedAt = 1001 });
            db.AppendAgentLlm(sid, new AgentLlmMessage { Role = "user", Content = "排一个布局", DisplayId = "m1" });
            db.AppendAgentLlm(sid, new AgentLlmMessage { Role = "assistant", Content = "好的" });
            var beforeLlm = JsonSerializer.Serialize(db.ListAgentLlm(sid));

            // 无版本界面导出：不带 versionKey 也成功（服务端按界面无版本裁决），zip 只有清单 + 会话。
            var exported = await Send(app.Router, "GET", $"/api/project-file?screenId={screenId}");
            Assert.Equal(200, exported.Status);
            using (var zip = OpenZip(exported.BodyBytes!))
            {
                Assert.Null(zip.GetEntry("layerdoc.json"));
                Assert.Null(zip.GetEntry("composite.png"));
                Assert.NotNull(zip.GetEntry("sessions.json"));
                using var manifest = JsonDocument.Parse(ReadEntry(zip, "manifest.json"));
                Assert.Equal("", manifest.RootElement.GetProperty("versionKey").GetString());
                Assert.Equal(1, manifest.RootElement.GetProperty("sessionCount").GetInt32());
            }

            // 空库导入：界面 + 版面 + 会话（两轨原样）复原，界面仍无版本，会话绑在导入出来的界面上。
            using var db2 = StudioDb.Open(Path.Combine(dir2, "studio.db"));
            var app2 = new StudioApp(db2, new Options { Root = dir2 });
            var imported = await Send(app2.Router, "POST", "/api/project-file/import",
                raw: exported.BodyBytes, contentType: "application/octet-stream", headers: FileNameHeader("无版本界面.uisp.zip"));
            Assert.Equal(200, imported.Status);
            using (var doc = JsonDocument.Parse(imported.BodyText!))
            {
                Assert.Equal(screenId, doc.RootElement.GetProperty("screenId").GetString());
                Assert.True(doc.RootElement.GetProperty("screenCreated").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("versionCreated").GetBoolean());
                Assert.Equal(1, doc.RootElement.GetProperty("sessionsRestored").GetInt32());
            }
            var restored = db2.GetScreen(screenId)!;
            Assert.Null(restored.CurrentVersionId);
            Assert.Equal(layout, restored.LayoutJson);
            Assert.Equal(screenId, db2.GetAgentSessionRow(sid)!.ScreenId);
            Assert.Equal(beforeLlm, JsonSerializer.Serialize(db2.ListAgentLlm(sid)));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { Directory.Delete(dir2, recursive: true); } catch { }
        }
    }

    // ---------------------------------------------------------------- agent 会话随工程

    [Fact]
    public async Task SessionsExport_ReturnsBothTracks_InSessionsJsonShape()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, _, _) = await SeedScreenAsync(app, "导出会话界面");

            const string sid = "sess-export-1";
            db.CreateAgentSession(new AgentSessionRow
            {
                SessionId = sid, ScreenId = screenId,
                Title = "导出会话", Status = "active", CreatedAt = 1000, UpdatedAt = 2000,
            });
            db.AppendAgentMessage(sid, new AgentChatMessage { Id = "m1", Role = "user", Text = "做一张图", CreatedAt = 1001 });
            db.AppendAgentLlm(sid, new AgentLlmMessage { Role = "user", Content = "做一张图", DisplayId = "m1" });
            db.AppendAgentLlm(sid, new AgentLlmMessage { Role = "assistant", Content = "好的" });

            var res = await Send(app.Router, "GET", $"/api/agent/sessions/export?projectId={screenId}");
            Assert.Equal(200, res.Status);
            using var doc = JsonDocument.Parse(res.BodyBytes!);
            var s = doc.RootElement.GetProperty("sessions")[0];
            Assert.Equal(sid, s.GetProperty("sessionId").GetString());
            Assert.Equal("active", s.GetProperty("status").GetString());
            Assert.Equal(1, s.GetProperty("messages").GetArrayLength());
            Assert.Equal(2, s.GetProperty("llm").GetArrayLength());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task ExportImport_CarriesAgentSessions_AndReimportRestoresNothing()
    {
        var dir = TempDir();
        var dir2 = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, _) = await SeedScreenAsync(app, "会话界面");

            const string sid = "sess-roundtrip-1";
            db.CreateAgentSession(new AgentSessionRow
            {
                SessionId = sid, ScreenId = screenId,
                Title = "往返会话", Status = "active", CreatedAt = 1000, UpdatedAt = 2000,
            });
            db.AppendAgentMessage(sid, new AgentChatMessage { Id = "m1", Role = "user", Text = "做一张图", CreatedAt = 1001 });
            db.AppendAgentMessage(sid, new AgentChatMessage { Id = "m2", Role = "assistant", Text = "好的", CreatedAt = 1002 });
            db.AppendAgentLlm(sid, new AgentLlmMessage { Role = "user", Content = "做一张图", DisplayId = "m1" });
            db.AppendAgentLlm(sid, new AgentLlmMessage { Role = "assistant", Content = "好的" });
            db.AppendAgentLlm(sid, new AgentLlmMessage { Role = "tool", Content = "结果", ToolCallId = "call-1" });
            var beforeMsgs = JsonSerializer.Serialize(db.ListAgentMessages(sid, null, null).Messages);
            var beforeLlm = JsonSerializer.Serialize(db.ListAgentLlm(sid));
            // 追加会把源会话 updated_at 顶成现在；导入须回写源库的原值，而不是测试里设的 2000。
            var srcUpdated = db.GetAgentSessionRow(sid)!.UpdatedAt;

            var exported = await Send(app.Router, "GET", $"/api/project-file?screenId={screenId}&versionKey={versionKey}");
            Assert.Equal(200, exported.Status);
            var zipBytes = exported.BodyBytes!;
            using (var zip = OpenZip(zipBytes))
            {
                Assert.NotNull(zip.GetEntry("sessions.json"));
                using var manifest = JsonDocument.Parse(ReadEntry(zip, "manifest.json"));
                Assert.Equal(1, manifest.RootElement.GetProperty("sessionCount").GetInt32());
            }

            // 空库导入：会话复原，两轨原样、原序。
            using var db2 = StudioDb.Open(Path.Combine(dir2, "studio.db"));
            var app2 = new StudioApp(db2, new Options { Root = dir2 });
            var imported = await Send(app2.Router, "POST", "/api/project-file/import",
                raw: zipBytes, contentType: "application/octet-stream", headers: FileNameHeader("会话界面.uisp.zip"));
            Assert.Equal(200, imported.Status);
            using (var doc = JsonDocument.Parse(imported.BodyText!))
            {
                Assert.Equal(1, doc.RootElement.GetProperty("sessionsRestored").GetInt32());
                Assert.Equal(0, doc.RootElement.GetProperty("sessionsSkipped").GetInt32());
            }
            Assert.Equal(beforeMsgs, JsonSerializer.Serialize(db2.ListAgentMessages(sid, null, null).Messages));
            Assert.Equal(beforeLlm, JsonSerializer.Serialize(db2.ListAgentLlm(sid)));
            Assert.Equal(srcUpdated, db2.GetAgentSessionRow(sid)!.UpdatedAt);

            // 再导入：已存在的会话原样不动，不计复原。
            var again = await Send(app2.Router, "POST", "/api/project-file/import",
                raw: zipBytes, contentType: "application/octet-stream", headers: FileNameHeader("会话界面.uisp.zip"));
            Assert.Equal(200, again.Status);
            using (var doc = JsonDocument.Parse(again.BodyText!))
                Assert.Equal(0, doc.RootElement.GetProperty("sessionsRestored").GetInt32());
            Assert.Equal(beforeLlm, JsonSerializer.Serialize(db2.ListAgentLlm(sid)));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { Directory.Delete(dir2, recursive: true); } catch { }
        }
    }

    // ---------------------------------------------------------------- 增量恢复（check → 上传缺件 → commit）

    /// <summary>编辑一步草稿：加一个像素层（草稿像素块）+ 参考图会话态（版本引用），导出里就同时有两类资产。</summary>
    static async Task EditDraftAsync(StudioApp app, string screenId, string versionKey, string sourceVariant)
    {
        var openRes = await Send(app.Router, "POST", $"/api/layer-draft/open?screenId={screenId}&versionKey={versionKey}", "{}");
        Assert.Equal(200, openRes.Status);
        string baseDoc;
        using (var doc = JsonDocument.Parse(openRes.BodyText!))
            baseDoc = doc.RootElement.GetProperty("draft").GetProperty("doc").GetRawText();

        var blobRes = await Send(app.Router, "POST", $"/api/layer-draft/blob?screenId={screenId}",
            JsonSerializer.Serialize(new { pngBase64 = Convert.ToBase64String(TinyPng(4, 3)) }));
        Assert.Equal(200, blobRes.Status);
        string blobRef;
        using (var doc = JsonDocument.Parse(blobRes.BodyText!))
            blobRef = doc.RootElement.GetProperty("ref").GetString()!;

        var docNode = JsonNode.Parse(baseDoc)!.AsObject();
        docNode["layers"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "L2", ["kind"] = "pixel", ["name"] = "手改层",
            ["url"] = blobRef, ["srcW"] = 4, ["srcH"] = 3,
            ["x"] = 1, ["y"] = 2, ["w"] = 4, ["h"] = 3, ["opacity"] = 0.6, ["visible"] = true,
        });
        var stepRes = await Send(app.Router, "POST", $"/api/layer-draft/step?screenId={screenId}&versionKey={versionKey}",
            JsonSerializer.Serialize(new { expectedRevision = 1, actor = "user", label = "加层", docAfter = docNode }));
        Assert.Equal(200, stepRes.Status);

        var sessionJson = """{"reference":{"label":"参考","opacity":0.4,"visible":true,"url":"/api/gen?id=""" +
                          Uri.EscapeDataString(sourceVariant) + "\"},\"guides\":[{\"axis\":\"x\",\"pos\":12}]}";
        var sessionRes = await Send(app.Router, "POST", $"/api/layer-draft/session?screenId={screenId}&versionKey={versionKey}",
            JsonSerializer.Serialize(new { session = JsonNode.Parse(sessionJson) }));
        Assert.Equal(200, sessionRes.Status);
    }

    /// <summary>manifest.json 的资产索引（与前端本地清单同口径：ref / 字节路径 / sha256 / 大类）。</summary>
    static List<(string Ref, string Path, string Sha256, string Kind)> ManifestAssetsOf(byte[] zipBytes)
    {
        using var zip = OpenZip(zipBytes);
        using var manifest = JsonDocument.Parse(ReadEntry(zip, "manifest.json"));
        return manifest.RootElement.GetProperty("assets").EnumerateArray()
            .Select(a => (a.GetProperty("ref").GetString()!, a.GetProperty("path").GetString()!,
                a.GetProperty("sha256").GetString()!, a.GetProperty("kind").GetString()!))
            .ToList();
    }

    static List<string> SessionIdsOf(byte[] zipBytes)
    {
        using var zip = OpenZip(zipBytes);
        if (zip.GetEntry("sessions.json") == null) return new List<string>();
        using var doc = JsonDocument.Parse(ReadEntry(zip, "sessions.json"));
        return doc.RootElement.GetProperty("sessions").EnumerateArray()
            .Select(s => s.GetProperty("sessionId").GetString()!).ToList();
    }

    /// <summary>
    /// 与前端 buildLocalCheckBody 同形状的 check 请求体：清单 + 文档 + 会话态 + 会话号。
    /// 测试用导出的 zip 充当"本地快照"（内容即前端 IndexedDB 里的同一份）。
    /// </summary>
    static string CheckBodyOf(byte[] zipBytes)
    {
        using var zip = OpenZip(zipBytes);
        var body = new JsonObject
        {
            ["manifest"] = JsonNode.Parse(ReadEntry(zip, "manifest.json")),
            ["sessionIds"] = new JsonArray(SessionIdsOf(zipBytes).Select(id => (JsonNode)JsonValue.Create(id)!).ToArray()),
            ["jobs"] = JobsArrayOf(zipBytes),
            ["tasks"] = TasksArrayOf(zipBytes),
        };
        if (zip.GetEntry("layerdoc.json") != null) body["layerdoc"] = JsonNode.Parse(ReadEntry(zip, "layerdoc.json"));
        if (zip.GetEntry("session.json") != null) body["session"] = JsonNode.Parse(ReadEntry(zip, "session.json"));
        return body.ToJsonString();
    }

    static string CommitBodyOf(byte[] zipBytes, string? compositeVariantId)
    {
        using var zip = OpenZip(zipBytes);
        var body = new JsonObject
        {
            ["manifest"] = JsonNode.Parse(ReadEntry(zip, "manifest.json")),
            ["compositeVariantId"] = compositeVariantId,
        };
        if (zip.GetEntry("layerdoc.json") != null) body["layerdoc"] = JsonNode.Parse(ReadEntry(zip, "layerdoc.json"));
        if (zip.GetEntry("session.json") != null) body["session"] = JsonNode.Parse(ReadEntry(zip, "session.json"));
        body["jobs"] = JobsArrayOf(zipBytes);
        body["tasks"] = TasksArrayOf(zipBytes);
        return body.ToJsonString();
    }

    /// <summary>工程 zip 里的 sessions.json 原文（增量恢复时整份上传，不经 commit）。</summary>
    static byte[] SessionsBytesOf(byte[] zipBytes)
    {
        using var zip = OpenZip(zipBytes);
        return ReadEntry(zip, "sessions.json") ?? throw new InvalidOperationException("工程 zip 缺 sessions.json");
    }

    /// <summary>工程 zip 里的作业原文数组（无 jobs.json = 空数组）。</summary>
    static JsonArray JobsArrayOf(byte[] zipBytes)
    {
        using var zip = OpenZip(zipBytes);
        if (zip.GetEntry("jobs.json") == null) return new JsonArray();
        return JsonNode.Parse(ReadEntry(zip, "jobs.json"))!["jobs"]!.DeepClone().AsArray();
    }

    /// <summary>工程 zip 里的任务记录数组（无 tasks.json = 空数组，即老工程）。</summary>
    static JsonArray TasksArrayOf(byte[] zipBytes)
    {
        using var zip = OpenZip(zipBytes);
        if (zip.GetEntry("tasks.json") == null) return new JsonArray();
        return JsonNode.Parse(ReadEntry(zip, "tasks.json"))!["tasks"]!.DeepClone().AsArray();
    }

    /// <summary>一份带框（bbox）、阶段（stagesDeclared）与一条资产尝试的作业，挂在 sourceVersionKey 上。</summary>
    static UiSplitJob SplitJobOf(string screenId, string versionKey, string variantId) => new()
    {
        JobId = "job_restore_1",
        ScreenId = screenId,
        SourceVersionKey = versionKey,
        SourceVariantId = variantId,
        Status = "running",
        StagesDeclared = new List<string> { "align" },
        Elements = new List<UiSplitElement>
        {
            new() { Id = "e01", Name = "按钮", Category = "ui", Bbox = UiSplitBbox.From(1, 2, 3, 4) },
        },
        JobAttempts = new List<UiSplitAttempt> { new() { Seq = 1, Op = "component", VariantId = variantId } },
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };

    static async Task<(bool ScreenMissing, bool VersionMissing, bool DraftMissing, List<string> Assets, List<string> Sessions)>
        CheckAsync(StudioApp app, byte[] zipBytes)
    {
        var res = await Send(app.Router, "POST", "/api/restore/check", CheckBodyOf(zipBytes));
        Assert.Equal(200, res.Status);
        using var doc = JsonDocument.Parse(res.BodyText!);
        var root = doc.RootElement;
        return (root.GetProperty("screenMissing").GetBoolean(), root.GetProperty("versionMissing").GetBoolean(),
            root.GetProperty("draftMissing").GetBoolean(),
            root.GetProperty("missingAssets").EnumerateArray().Select(e => e.GetString()!).ToList(),
            root.GetProperty("missingSessionIds").EnumerateArray().Select(e => e.GetString()!).ToList());
    }

    static async Task UploadAssetAsync(StudioApp app, byte[] zipBytes, string screenId, (string Ref, string Path, string Sha256, string Kind) asset)
    {
        using var zip = OpenZip(zipBytes);
        var path = $"/api/restore/asset?screenId={screenId}&ref={Uri.EscapeDataString(asset.Ref)}" +
                   $"&sha256={asset.Sha256}&kind={asset.Kind}";
        var res = await Send(app.Router, "POST", path, raw: ReadEntry(zip, asset.Path),
            contentType: "application/octet-stream");
        Assert.Equal(200, res.Status);
    }

    static async Task<string> UploadCompositeAsync(StudioApp app, byte[] zipBytes, string screenId)
    {
        using var zip = OpenZip(zipBytes);
        var bytes = ReadEntry(zip, "composite.png");
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        var res = await Send(app.Router, "POST", $"/api/restore/composite?screenId={screenId}&sha256={sha}",
            raw: bytes, contentType: "application/octet-stream");
        Assert.Equal(200, res.Status);
        using var doc = JsonDocument.Parse(res.BodyText!);
        return doc.RootElement.GetProperty("variantId").GetString()!;
    }

    static async Task<byte[]> ExportAsync(StudioApp app, string screenId, string versionKey)
    {
        var res = await Send(app.Router, "GET", $"/api/project-file?screenId={screenId}&versionKey={versionKey}");
        Assert.Equal(200, res.Status);
        return res.BodyBytes!;
    }

    [Fact]
    public async Task Restore_Check_ReportsExactlyTheMissingParts_AndUploadingClearsThem()
    {
        var dir = TempDir();
        var dir2 = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, sourceVariant) = await SeedScreenAsync(app, "增量检查界面");
            await EditDraftAsync(app, screenId, versionKey, sourceVariant);
            var zipBytes = await ExportAsync(app, screenId, versionKey);
            var assets = ManifestAssetsOf(zipBytes);
            Assert.True(assets.Count >= 2); // 至少：草稿像素块 + 版本引用

            using var db2 = StudioDb.Open(Path.Combine(dir2, "studio.db"));
            var app2 = new StudioApp(db2, new Options { Root = dir2 });
            var empty = await CheckAsync(app2, zipBytes);
            Assert.True(empty.ScreenMissing);
            Assert.True(empty.VersionMissing);
            Assert.True(empty.DraftMissing);
            Assert.Equal(assets.Select(a => a.Ref), empty.Assets);

            // 只上传第一块：它不再被报缺；草稿像素块仍缺（同一变体可能有两种引用写法，它们同时补齐，不逐串比）
            await UploadAssetAsync(app2, zipBytes, screenId, assets[0]);
            var partial = await CheckAsync(app2, zipBytes);
            Assert.DoesNotContain(assets[0].Ref, partial.Assets);
            Assert.Contains(assets.First(a => a.Ref.StartsWith("draft-blob:", StringComparison.Ordinal)).Ref, partial.Assets);
            Assert.True(partial.ScreenMissing);

            // 全部上传后：资产不再缺；界面/版本/草稿仍缺（还没 commit）
            foreach (var rest in assets.Skip(1)) await UploadAssetAsync(app2, zipBytes, screenId, rest);
            var afterAssets = await CheckAsync(app2, zipBytes);
            Assert.Empty(afterAssets.Assets);
            Assert.True(afterAssets.VersionMissing);

            // commit 后：全部不缺；再 check 也不缺（不会因为"已有"而再要求上传/回写）
            var composite = await UploadCompositeAsync(app2, zipBytes, screenId);
            var commit = await Send(app2.Router, "POST", "/api/restore/commit", CommitBodyOf(zipBytes, composite));
            Assert.Equal(200, commit.Status);
            var done = await CheckAsync(app2, zipBytes);
            Assert.False(done.ScreenMissing);
            Assert.False(done.VersionMissing);
            Assert.False(done.DraftMissing);
            Assert.Empty(done.Assets);
            Assert.Empty(done.Sessions);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { Directory.Delete(dir2, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Restore_IncrementalCommit_MatchesZipImportState()
    {
        var dir = TempDir();
        var dir1 = TempDir();
        var dir2 = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, sourceVariant) = await SeedScreenAsync(app, "增量等价界面");
            await EditDraftAsync(app, screenId, versionKey, sourceVariant);
            db.CreateAgentSession(new AgentSessionRow
            {
                SessionId = "sess-restore-1", ScreenId = screenId,
                Title = "恢复会话", Status = "active", CreatedAt = 1000, UpdatedAt = 2000,
            });
            db.AppendAgentMessage("sess-restore-1",
                new AgentChatMessage { Id = "m1", Role = "user", Text = "做一张图", CreatedAt = 1001 });
            db.AppendAgentLlm("sess-restore-1",
                new AgentLlmMessage { Role = "user", Content = "做一张图", DisplayId = "m1" });
            var zipBytes = await ExportAsync(app, screenId, versionKey);

            // 路径一：zip 导入（既有口径）
            using var db1 = StudioDb.Open(Path.Combine(dir1, "studio.db"));
            var app1 = new StudioApp(db1, new Options { Root = dir1 });
            var imported = await Send(app1.Router, "POST", "/api/project-file/import",
                raw: zipBytes, contentType: "application/octet-stream", headers: FileNameHeader("等价.uisp.zip"));
            Assert.Equal(200, imported.Status);
            var zipViaImport = await ExportAsync(app1, screenId, versionKey);

            // 路径二：增量恢复（check → 只上传缺的资产与代表图 → commit）
            using var db2 = StudioDb.Open(Path.Combine(dir2, "studio.db"));
            var app2 = new StudioApp(db2, new Options { Root = dir2 });
            var check = await CheckAsync(app2, zipBytes);
            foreach (var asset in ManifestAssetsOf(zipBytes).Where(a => check.Assets.Contains(a.Ref)))
                await UploadAssetAsync(app2, zipBytes, screenId, asset);
            var composite = await UploadCompositeAsync(app2, zipBytes, screenId);
            var commit = await Send(app2.Router, "POST", "/api/restore/commit", CommitBodyOf(zipBytes, composite));
            Assert.Equal(200, commit.Status);
            // 会话原文单独整份上传（与前端恢复同口径）
            Assert.Equal(200, (await Send(app2.Router, "POST", $"/api/restore/sessions?screenId={screenId}",
                raw: SessionsBytesOf(zipBytes), contentType: "application/octet-stream")).Status);
            var zipViaRestore = await ExportAsync(app2, screenId, versionKey);

            // 两条路径恢复出的界面状态逐字一致（导出即界面状态的读出口；exportedAt 是导出时刻，忽略）
            static string Canonical(byte[] zipBytes)
            {
                using var zip = OpenZip(zipBytes);
                var manifest = JsonNode.Parse(ReadEntry(zip, "manifest.json"))!.AsObject();
                manifest.Remove("exportedAt");
                var parts = new List<string> { manifest.ToJsonString() };
                foreach (var name in new[] { "layerdoc.json", "session.json", "sessions.json" })
                    parts.Add(zip.GetEntry(name) is null ? "-" : Encoding.UTF8.GetString(ReadEntry(zip, name)));
                parts.Add(Convert.ToBase64String(ReadEntry(zip, "composite.png")));
                return string.Join("\n", parts);
            }
            // 注意：不与源界面比——zip 导入本身把版本行建成导入的编辑态（既有口径，draftHasChanges 随之为 false）。
            Assert.Equal(Canonical(zipViaImport), Canonical(zipViaRestore));

            // commit 后再 check：没有任何缺件
            var after = await CheckAsync(app2, zipBytes);
            Assert.False(after.ScreenMissing || after.VersionMissing || after.DraftMissing);
            Assert.Empty(after.Assets);
            Assert.Empty(after.Sessions);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { Directory.Delete(dir1, recursive: true); } catch { }
            try { Directory.Delete(dir2, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Restore_Commit_RefusesWhenReferencedAssetWasNotUploaded()
    {
        var dir = TempDir();
        var dir2 = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, sourceVariant) = await SeedScreenAsync(app, "缺资产界面");
            await EditDraftAsync(app, screenId, versionKey, sourceVariant);
            var zipBytes = await ExportAsync(app, screenId, versionKey);

            using var db2 = StudioDb.Open(Path.Combine(dir2, "studio.db"));
            var app2 = new StudioApp(db2, new Options { Root = dir2 });
            var res = await Send(app2.Router, "POST", "/api/restore/commit", CommitBodyOf(zipBytes, null));
            Assert.Equal(400, res.Status);
            Assert.Contains("须先恢复该资产", ErrorOf(res));
            Assert.Null(db2.GetScreen(screenId));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { Directory.Delete(dir2, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Export_Import_KeepsUiSplitJob_WithBboxAndStage()
    {
        var dir = TempDir();
        var dir2 = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, sourceVariant) = await SeedScreenAsync(app, "作业往返界面");
            ((IStudioStore)db).TrySaveUiSplitJob(UiSplitJobRows.FromJob(SplitJobOf(screenId, versionKey, sourceVariant), 0), 0);
            var zipBytes = await ExportAsync(app, screenId, versionKey);

            using var db2 = StudioDb.Open(Path.Combine(dir2, "studio.db"));
            var app2 = new StudioApp(db2, new Options { Root = dir2 });
            var imported = await Send(app2.Router, "POST", "/api/project-file/import",
                raw: zipBytes, contentType: "application/octet-stream", headers: FileNameHeader("作业.uisp.zip"));
            Assert.Equal(200, imported.Status);

            // 快照读侧：GET /api/project-file/jobs 给出同一份作业原文，并列出它引用的资产（缓存键）
            var listed = await Send(app.Router, "GET", $"/api/project-file/jobs?screenId={screenId}&versionKey={versionKey}");
            Assert.Equal(200, listed.Status);
            using (var listedDoc = JsonDocument.Parse(listed.BodyBytes!))
            {
                Assert.Equal(1, listedDoc.RootElement.GetProperty("jobs").GetArrayLength());
                Assert.Contains(sourceVariant, // 规范形：裸 variantId（不再包成 /api/gen?id=…%2F…）
                    listedDoc.RootElement.GetProperty("assetRefs").EnumerateArray().Select(e => e.GetString()));
            }

            var job = ((IStudioStore)db2).GetUiSplitJob(screenId, "job_restore_1")!.ToJob();
            Assert.Equal(3, job.Elements[0].Bbox.W);
            Assert.Equal(4, job.Elements[0].Bbox.H);
            Assert.Equal(new[] { "align" }, job.StagesDeclared);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { Directory.Delete(dir2, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Restore_CheckCommit_ReportsMissingJob_AndCommitRestoresItWithBbox()
    {
        var dir = TempDir();
        var dir2 = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, sourceVariant) = await SeedScreenAsync(app, "作业恢复界面");
            ((IStudioStore)db).TrySaveUiSplitJob(UiSplitJobRows.FromJob(SplitJobOf(screenId, versionKey, sourceVariant), 0), 0);
            var zipBytes = await ExportAsync(app, screenId, versionKey);

            using var db2 = StudioDb.Open(Path.Combine(dir2, "studio.db"));
            var app2 = new StudioApp(db2, new Options { Root = dir2 });
            var check = await Send(app2.Router, "POST", "/api/restore/check", CheckBodyOf(zipBytes));
            using (var doc = JsonDocument.Parse(check.BodyText!))
                Assert.Equal("job_restore_1", doc.RootElement.GetProperty("missingJobIds")[0].GetString());

            foreach (var asset in ManifestAssetsOf(zipBytes)) await UploadAssetAsync(app2, zipBytes, screenId, asset);
            var composite = await UploadCompositeAsync(app2, zipBytes, screenId);
            Assert.Equal(200, (await Send(app2.Router, "POST", "/api/restore/commit", CommitBodyOf(zipBytes, composite))).Status);

            var job = ((IStudioStore)db2).GetUiSplitJob(screenId, "job_restore_1")!.ToJob();
            Assert.Equal(3, job.Elements[0].Bbox.W);
            Assert.Equal(new[] { "align" }, job.StagesDeclared);
            var after = await Send(app2.Router, "POST", "/api/restore/check", CheckBodyOf(zipBytes));
            using var doc2 = JsonDocument.Parse(after.BodyText!);
            Assert.Empty(doc2.RootElement.GetProperty("missingJobIds").EnumerateArray());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { Directory.Delete(dir2, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 恢复带回的作业里有旧进程的任务号（尝试 task_5）：恢复后新分配的任务号必须越过它，否则新提取会与已采用尝试撞号（待审与采用串线）。
    /// </summary>
    [Fact]
    public async Task Restore_JobWithStaleTaskId_AdvancesTaskSequencePastIt()
    {
        var dir = TempDir();
        var dir2 = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, sourceVariant) = await SeedScreenAsync(app, "任务号恢复界面");
            var job = SplitJobOf(screenId, versionKey, sourceVariant);
            job.Elements[0].Attempts = new List<UiSplitAttempt> { new() { Seq = 1, Op = "extract", TaskId = "task_5" } };
            ((IStudioStore)db).TrySaveUiSplitJob(UiSplitJobRows.FromJob(job, 0), 0);
            var zipBytes = await ExportAsync(app, screenId, versionKey);

            using var db2 = StudioDb.Open(Path.Combine(dir2, "studio.db"));
            var app2 = new StudioApp(db2, new Options { Root = dir2 });
            var check = await Send(app2.Router, "POST", "/api/restore/check", CheckBodyOf(zipBytes));
            using (var doc = JsonDocument.Parse(check.BodyText!))
                Assert.Equal("job_restore_1", doc.RootElement.GetProperty("missingJobIds")[0].GetString());
            foreach (var asset in ManifestAssetsOf(zipBytes)) await UploadAssetAsync(app2, zipBytes, screenId, asset);
            var composite = await UploadCompositeAsync(app2, zipBytes, screenId);
            Assert.Equal(200, (await Send(app2.Router, "POST", "/api/restore/commit", CommitBodyOf(zipBytes, composite))).Status);

            var restored = ((IStudioStore)db2).GetUiSplitJob(screenId, "job_restore_1")!.ToJob();
            Assert.Equal("task_5", restored.Elements[0].Attempts.Single().TaskId);
            // 新提交（TaskRegistry 同口径分配）不得落在已恢复的 task_5 上
            Assert.True(((IStudioStore)db2).AllocateTaskSequence() > 5);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { Directory.Delete(dir2, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 尝试面板的抠图词 / 移除词取自任务记录（AttemptPanelOf → TaskRegistry）。作业原文不带任务记录时，
    /// 重部署 / 恢复后任务表里没有它，表单的提示词就空了。工程必须把任务记录一并带回并登记进任务表。
    /// </summary>
    [Fact]
    public async Task Export_Import_KeepsAttemptPrompts_FromTaskRecords()
    {
        var dir = TempDir();
        var dir2 = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var (screenId, versionKey, sourceVariant) = await SeedScreenAsync(new StudioApp(db, new Options { Root = dir }), "提示词恢复界面");
            SaveAttemptWithTaskRecord(db, screenId, versionKey, sourceVariant);
            // 重新装配：任务表从库重建（与进程重启同口径），尝试的提示词才经任务记录读得到
            var app = new StudioApp(db, new Options { Root = dir });
            Assert.Equal("抠出猫", await AttemptCutoutPromptAsync(app, screenId));
            var zipBytes = await ExportAsync(app, screenId, versionKey);

            using var db2 = StudioDb.Open(Path.Combine(dir2, "studio.db"));
            var app2 = new StudioApp(db2, new Options { Root = dir2 });
            var imported = await Send(app2.Router, "POST", "/api/project-file/import",
                raw: zipBytes, contentType: "application/octet-stream", headers: FileNameHeader("提示词.uisp.zip"));
            Assert.Equal(200, imported.Status);
            Assert.Equal("抠出猫", await AttemptCutoutPromptAsync(app2, screenId));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { Directory.Delete(dir2, recursive: true); } catch { }
        }
    }

    /// <summary>与上条同口径，走增量恢复（check → 上传 → commit）：本地快照带回的作业 + 任务记录恢复后提示词仍在。</summary>
    [Fact]
    public async Task Restore_CheckCommit_KeepsAttemptPrompts_FromTaskRecords()
    {
        var dir = TempDir();
        var dir2 = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var (screenId, versionKey, sourceVariant) = await SeedScreenAsync(new StudioApp(db, new Options { Root = dir }), "提示词增量恢复界面");
            SaveAttemptWithTaskRecord(db, screenId, versionKey, sourceVariant);
            var app = new StudioApp(db, new Options { Root = dir });
            var zipBytes = await ExportAsync(app, screenId, versionKey);

            using var db2 = StudioDb.Open(Path.Combine(dir2, "studio.db"));
            var app2 = new StudioApp(db2, new Options { Root = dir2 });
            foreach (var asset in ManifestAssetsOf(zipBytes)) await UploadAssetAsync(app2, zipBytes, screenId, asset);
            var composite = await UploadCompositeAsync(app2, zipBytes, screenId);
            Assert.Equal(200, (await Send(app2.Router, "POST", "/api/restore/commit", CommitBodyOf(zipBytes, composite))).Status);
            Assert.Equal("抠出猫", await AttemptCutoutPromptAsync(app2, screenId));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { Directory.Delete(dir2, recursive: true); } catch { }
        }
    }

    /// <summary>一条带尝试（TaskId=task_5）的作业 + 该任务的完成记录（抠图词 / 移除词 / 产物）。</summary>
    static void SaveAttemptWithTaskRecord(StudioDb db, string screenId, string versionKey, string sourceVariant)
    {
        var job = SplitJobOf(screenId, versionKey, sourceVariant);
        job.Elements[0].Attempts = new List<UiSplitAttempt> { new() { Seq = 1, Op = "extract", TaskId = "task_5", VariantId = sourceVariant } };
        ((IStudioStore)db).TrySaveUiSplitJob(UiSplitJobRows.FromJob(job, 0), 0);
        ((IStudioStore)db).CreateTask(new GenerateRecord
        {
            TaskId = "task_5", ScreenId = screenId, ContentId = "e01", Status = "done",
            Prompt = "移除文字", CutoutPrompt = "抠出猫", CreatedAt = DateTime.UtcNow,
            ResultVariantIds = new[] { VariantId.Parse(sourceVariant) },
        });
    }

    /// <summary>作业面板里第一个元素第一条尝试的抠图词（null = 恢复后丢了）。</summary>
    static async Task<string?> AttemptCutoutPromptAsync(StudioApp app, string screenId)
    {
        var res = await Send(app.Router, "GET", $"/api/ui-split/job?jobId=job_restore_1&screenId={screenId}");
        Assert.Equal(200, res.Status);
        using var doc = JsonDocument.Parse(res.BodyText!);
        var attempt = doc.RootElement.GetProperty("job").GetProperty("elements")[0].GetProperty("attempts")[0];
        return attempt.GetProperty("cutoutPrompt").GetString();
    }

    [Fact]
    public async Task Restore_JobSourceComposite_RoundTripsThroughCheckUploadCommit()
    {
        // 作业源是代表图（versioncomp- 变体）：导出 → 后端清空 → check 报缺（每个资产只报一次）→ 逐块上传 → commit → 再 check 全齐
        var dir = TempDir();
        var dir2 = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, _) = await SeedScreenAsync(app, "代表图作业界面");
            var png = TinyPng();
            var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png)).ToLowerInvariant();
            var comp = await Send(app.Router, "POST", $"/api/restore/composite?screenId={screenId}&sha256={sha}",
                raw: png, contentType: "application/octet-stream");
            Assert.Equal(200, comp.Status);
            using var compDoc = JsonDocument.Parse(comp.BodyText!);
            var sourceVariant = compDoc.RootElement.GetProperty("variantId").GetString()!;
            ((IStudioStore)db).TrySaveUiSplitJob(UiSplitJobRows.FromJob(SplitJobOf(screenId, versionKey, sourceVariant), 0), 0);
            var zipBytes = await ExportAsync(app, screenId, versionKey);

            using var db2 = StudioDb.Open(Path.Combine(dir2, "studio.db"));
            var app2 = new StudioApp(db2, new Options { Root = dir2 });
            var check = await Send(app2.Router, "POST", "/api/restore/check", CheckBodyOf(zipBytes));
            Assert.Equal(200, check.Status);
            using (var doc = JsonDocument.Parse(check.BodyText!))
            {
                var missing = doc.RootElement.GetProperty("missingAssets").EnumerateArray().Select(e => e.GetString()!).ToList();
                Assert.Contains(sourceVariant, missing);
                Assert.Equal(missing.Distinct().Count(), missing.Count);
            }

            foreach (var asset in ManifestAssetsOf(zipBytes)) await UploadAssetAsync(app2, zipBytes, screenId, asset);
            var composite2 = await UploadCompositeAsync(app2, zipBytes, screenId);
            Assert.Equal(200, (await Send(app2.Router, "POST", "/api/restore/commit", CommitBodyOf(zipBytes, composite2))).Status);

            var after = await Send(app2.Router, "POST", "/api/restore/check", CheckBodyOf(zipBytes));
            using var doc2 = JsonDocument.Parse(after.BodyText!);
            Assert.Empty(doc2.RootElement.GetProperty("missingAssets").EnumerateArray());
            Assert.Empty(doc2.RootElement.GetProperty("missingJobIds").EnumerateArray());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { Directory.Delete(dir2, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Restore_AssetUpload_AcceptsLegacyFullHashCompositeId()
    {
        // 旧代表图身份用完整 64 位哈希登记（导入路径曾如此）：内容哈希前缀即合法身份，恢复须接受
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            const string screenId = "scr_legacyhash1";
            var png = TinyPng();
            var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png)).ToLowerInvariant();
            var legacyRef = $"scr_{screenId}/versioncomp-{screenId}/ref_{sha}/v0.png";
            var res = await Send(app.Router, "POST",
                $"/api/restore/asset?screenId={screenId}&ref={Uri.EscapeDataString(legacyRef)}&sha256={sha}&kind=output",
                raw: png, contentType: "application/octet-stream");
            Assert.Equal(200, res.Status);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Restore_SessionsRaw_RestoresOnce_ThenSkipsTakenIds()
    {
        var dir = TempDir();
        var dir2 = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, sourceVariant) = await SeedScreenAsync(app, "会话占用界面");
            db.CreateAgentSession(new AgentSessionRow
            {
                SessionId = "sess-taken-1", ScreenId = screenId,
                Title = "会话", Status = "active", CreatedAt = 1000, UpdatedAt = 2000,
            });
            var zipBytes = await ExportAsync(app, screenId, versionKey);

            using var db2 = StudioDb.Open(Path.Combine(dir2, "studio.db"));
            var app2 = new StudioApp(db2, new Options { Root = dir2 });
            foreach (var asset in ManifestAssetsOf(zipBytes)) await UploadAssetAsync(app2, zipBytes, screenId, asset);
            var composite = await UploadCompositeAsync(app2, zipBytes, screenId);
            Assert.Equal(200, (await Send(app2.Router, "POST", "/api/restore/commit", CommitBodyOf(zipBytes, composite))).Status);

            // 会话原文整份上传：第一次恢复 1 条；会话号已在后端再传 = 计入 skipped、不覆盖、不报错
            var sessionsBytes = SessionsBytesOf(zipBytes);
            var first = await Send(app2.Router, "POST", $"/api/restore/sessions?screenId={screenId}",
                raw: sessionsBytes, contentType: "application/octet-stream");
            Assert.Equal(200, first.Status);
            Assert.Contains("\"restored\":1", first.BodyText);
            var again = await Send(app2.Router, "POST", $"/api/restore/sessions?screenId={screenId}",
                raw: sessionsBytes, contentType: "application/octet-stream");
            Assert.Equal(200, again.Status);
            Assert.Contains("\"skipped\":1", again.BodyText);
            Assert.Equal(1, db2.ListAgentSessions(screenId).Count);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { Directory.Delete(dir2, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Restore_Commit_LayoutAsJsonString_Refused400_AndWritesNothing()
    {
        var dir = TempDir();
        var dir2 = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, _) = await SeedScreenAsync(app, "版面字符串界面");
            var zipBytes = await ExportAsync(app, screenId, versionKey);

            // 前端曾把后端版面文本原样当字符串发来：必须明确拒收，不能存成字面量
            var body = JsonNode.Parse(CommitBodyOf(zipBytes, null))!.AsObject();
            body["manifest"]!.AsObject()["layout"] = JsonValue.Create("{\"items\":[]}");
            using var db2 = StudioDb.Open(Path.Combine(dir2, "studio.db"));
            var app2 = new StudioApp(db2, new Options { Root = dir2 });
            var res = await Send(app2.Router, "POST", "/api/restore/commit", body.ToJsonString());
            Assert.Equal(400, res.Status);
            Assert.Contains("必须是 JSON 对象", ErrorOf(res));
            Assert.Null(db2.GetScreen(screenId));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { Directory.Delete(dir2, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Restore_LayoutMissingOnExistingScreen_ReportedByCheck_AndFilledByCommit()
    {
        var dir = TempDir();
        var dir2 = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, sourceVariant) = await SeedScreenAsync(app, "版面补空界面");
            const string layout = """{"width":390,"items":[{"id":"a"}]}""";
            db.SetScreenLayout(screenId, layout, "2026-11-29T00:00:00Z");
            var zipBytes = await ExportAsync(app, screenId, versionKey);

            // 后端已有同 id 界面但版面为空：check 报 layoutMissing，commit 把工程版面补上
            using var db2 = StudioDb.Open(Path.Combine(dir2, "studio.db"));
            var app2 = new StudioApp(db2, new Options { Root = dir2 });
            db2.CreateScreen(screenId, "版面补空界面", "2026-11-29T00:00:00Z");
            var check = await Send(app2.Router, "POST", "/api/restore/check", CheckBodyOf(zipBytes));
            using (var doc = JsonDocument.Parse(check.BodyText!))
                Assert.True(doc.RootElement.GetProperty("layoutMissing").GetBoolean());

            foreach (var asset in ManifestAssetsOf(zipBytes)) await UploadAssetAsync(app2, zipBytes, screenId, asset);
            var composite = await UploadCompositeAsync(app2, zipBytes, screenId);
            Assert.Equal(200, (await Send(app2.Router, "POST", "/api/restore/commit", CommitBodyOf(zipBytes, composite))).Status);
            Assert.Equal(JsonNode.Parse(layout)!.ToJsonString(),
                JsonNode.Parse(db2.GetScreen(screenId)!.LayoutJson!)!.ToJsonString());

            var after = await Send(app2.Router, "POST", "/api/restore/check", CheckBodyOf(zipBytes));
            using var doc2 = JsonDocument.Parse(after.BodyText!);
            Assert.False(doc2.RootElement.GetProperty("layoutMissing").GetBoolean());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { Directory.Delete(dir2, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Restore_AssetUpload_RejectsBytesThatDoNotMatchSha256()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            var (screenId, versionKey, sourceVariant) = await SeedScreenAsync(app, "哈希校验界面");
            await EditDraftAsync(app, screenId, versionKey, sourceVariant);
            var zipBytes = await ExportAsync(app, screenId, versionKey);
            var asset = ManifestAssetsOf(zipBytes)[0];

            var wrong = new string('0', 64);
            var res = await Send(app.Router, "POST",
                $"/api/restore/asset?screenId={screenId}&ref={Uri.EscapeDataString(asset.Ref)}&sha256={wrong}&kind={asset.Kind}",
                raw: ReadEntry(OpenZip(zipBytes), asset.Path), contentType: "application/octet-stream");
            Assert.Equal(400, res.Status);
            Assert.Contains("哈希不符", ErrorOf(res));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }
}
