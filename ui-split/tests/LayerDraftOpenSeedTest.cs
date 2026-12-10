using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkiaSharp;
using SpritePipeline.Core.Canvases;
using SpritePipeline.Core.Gen;
using UiSplitServer.Db;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// 草稿 open 种子（LayerDraftService.Open → SeedDocOf）的回归：
/// 版本没有 layerDoc 时，open 必须种出单层「底图」文档——像素指向版本代表图（/api/gen?id= 直链）、
/// 尺寸按版本条目记录（缺失时读真实 PNG 字节的文件头）、几何原点铺满画布。
/// 这份种子是编辑器装载链路（LayerEditor 打开草稿）的源头：种错尺寸/引用，编辑器一打开就是空白画布。
/// </summary>
public class LayerDraftOpenSeedTest
{
    static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ui-split-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>真 PNG 字节（测试里经 SkiaSharp 编码，种子读尺寸走同一条 ImageDims 文件头解析）。</summary>
    static byte[] PngBytes(int w, int h)
    {
        using var bmp = new SKBitmap(w, h);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    static LayerDraftService NewService(StudioDb db, AssetStore assets, string dir)
        => new(db, new LayerDraftHistory(), events: null, Path.Combine(dir, "assetroot"), assets);

    [Fact]
    public void Open_SeedsBaseLayerFromVersionImage_WithRecordedSize()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var assets = new AssetStore(db, Path.Combine(dir, "assets"));
            var now = DateTime.UtcNow.ToString("o");
            db.CreateScreen("scr_seed", "种子界面", now);

            // 版本代表图：真 PNG 字节经 AssetStore 落盘 + 登记（4x3，与版本条目记录一致）。
            var variant = assets.Save("scr_seed", contentId: "scr_seed", taskId: "import_seed", variantIndex: 0, PngBytes(4, 3), "png");
            db.SaveVersion(new StudioDb.VersionRow("scr_seed", "v1", variant.ToString(), LayerDoc: null, 4, 3, now));
            db.SetCurrentVersion("scr_seed", "v1", now);

            var svc = NewService(db, assets, dir);
            var draft = svc.Open(new LayerDraftKey("scr_seed", "v1"));

            Assert.Equal(1, draft.Revision);
            Assert.Equal(0, draft.Cursor);
            using var doc = JsonDocument.Parse(draft.Doc);
            var root = doc.RootElement;
            Assert.Equal(4, root.GetProperty("canvas").GetProperty("w").GetInt32());
            Assert.Equal(3, root.GetProperty("canvas").GetProperty("h").GetInt32());
            var layers = root.GetProperty("layers");
            Assert.Equal(1, layers.GetArrayLength());
            var l0 = layers[0];
            Assert.Equal("底图", l0.GetProperty("name").GetString());
            Assert.Equal("pixel", l0.GetProperty("kind").GetString());
            Assert.Equal($"/api/gen?id={variant}", l0.GetProperty("url").GetString());
            Assert.Equal(4, l0.GetProperty("srcW").GetInt32());
            Assert.Equal(3, l0.GetProperty("srcH").GetInt32());
            Assert.Equal(0, l0.GetProperty("x").GetInt32());
            Assert.Equal(0, l0.GetProperty("y").GetInt32());
            Assert.Equal(4, l0.GetProperty("w").GetInt32());
            Assert.Equal(3, l0.GetProperty("h").GetInt32());
            Assert.True(l0.GetProperty("visible").GetBoolean());

            // 已有草稿原样返回：再次 open 不被种子覆盖（草稿是人正在改的状态）。
            // 内容相等（经存储回读只差 JSON 序列化的转义形态，按节点树比，不按字符串比）。
            var again = svc.Open(new LayerDraftKey("scr_seed", "v1"));
            Assert.Equal(draft.Revision, again.Revision);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(draft.Doc), JsonNode.Parse(again.Doc)));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Open_ReadsSizeFromRealPngBytes_WhenVersionRowMissingDims()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var assets = new AssetStore(db, Path.Combine(dir, "assets"));
            var now = DateTime.UtcNow.ToString("o");
            db.CreateScreen("scr_dims", "尺寸缺失", now);

            // 版本条目 Width/Height 缺失（0）：种子必须读代表图字节解析尺寸，不落 0。
            var variant = assets.Save("scr_dims", contentId: "scr_dims", taskId: "import_dims", variantIndex: 0, PngBytes(7, 5), "png");
            db.SaveVersion(new StudioDb.VersionRow("scr_dims", "v1", variant.ToString(), LayerDoc: null, 0, 0, now));

            var svc = NewService(db, assets, dir);
            var draft = svc.Open(new LayerDraftKey("scr_dims", "v1"));

            using var doc = JsonDocument.Parse(draft.Doc);
            Assert.Equal(7, doc.RootElement.GetProperty("canvas").GetProperty("w").GetInt32());
            Assert.Equal(5, doc.RootElement.GetProperty("canvas").GetProperty("h").GetInt32());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Open_UsesVersionLayerDoc_Verbatim()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var assets = new AssetStore(db, Path.Combine(dir, "assets"));
            var now = DateTime.UtcNow.ToString("o");
            db.CreateScreen("scr_doc", "带文档", now);

            var variant = assets.Save("scr_doc", contentId: "scr_doc", taskId: "import_doc", variantIndex: 0, PngBytes(2, 2), "png");
            var layerDoc = """{"canvas":{"w":2,"h":2,"bg":null},"layers":[{"id":"L9","kind":"pixel","name":"自带来","url":"/api/gen?id=X","srcW":2,"srcH":2,"x":0,"y":0,"w":2,"h":2,"opacity":1.0,"visible":true}]}""";
            db.SaveVersion(new StudioDb.VersionRow("scr_doc", "v1", variant.ToString(), layerDoc, 2, 2, now));

            var svc = NewService(db, assets, dir);
            var draft = svc.Open(new LayerDraftKey("scr_doc", "v1"));

            // 版本自带 layerDoc（图层属于版本）原样做种子，不再叠一层底图。
            Assert.Equal(layerDoc, draft.Doc);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Open_UnknownScreenOrVersion_ThrowsArgument()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var assets = new AssetStore(db, Path.Combine(dir, "assets"));
            var now = DateTime.UtcNow.ToString("o");
            db.CreateScreen("scr_ok", "正常", now);
            var variant = assets.Save("scr_ok", contentId: "scr_ok", taskId: "import_ok", variantIndex: 0, PngBytes(2, 2), "png");
            db.SaveVersion(new StudioDb.VersionRow("scr_ok", "v1", variant.ToString(), null, 2, 2, now));

            var svc = NewService(db, assets, dir);
            Assert.Throws<ArgumentException>(() => svc.Open(new LayerDraftKey("scr_ghost", "v1")));
            Assert.Throws<ArgumentException>(() => svc.Open(new LayerDraftKey("scr_ok", "v_missing")));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
