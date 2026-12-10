using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SpritePipeline.Core.Media;
using Xunit;

namespace SpritePipelineCore.Tests;

/// <summary>
/// 图层文档规则（LayerDocOps）单测。这些规则原先只在前端 <c>image/layerDoc.ts</c>，
/// 收归后端后必须逐条锁住语义——前端的老用例（smartLayer.test.ts 里 applyRemoveSplitDoc 那条）判据平行搬到这里。
/// </summary>
public class LayerDocOpsTest
{
    /// <summary>与前端 createMockDoc 同形状：800x600、单层 L1、挂了蒙版。</summary>
    static string Doc(bool withMask = true) => $$"""
    {
      "canvas": { "w": 800, "h": 600, "bg": null },
      "layers": [
        {
          "id": "L1",
          "name": "底图",
          "url": "/api/gen?id=bg.png",
          {{(withMask ? "\"hasMask\": true, \"maskUrl\": \"/api/gen?id=mask.png\"," : "")}}
          "x": 0, "y": 0, "w": 800, "h": 600,
          "opacity": 1, "visible": true
        }
      ]
    }
    """;

    static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
    static System.Text.Json.Nodes.JsonNode Node(string json) => System.Text.Json.Nodes.JsonNode.Parse(json)!;

    // ─────────────────────── 移除拆图 ───────────────────────

    /// <summary>照前端的判据逐条比：换底图、蒙版保留但停用显影、上方插智能层、焦点切过去。</summary>
    [Fact]
    public void ApplyRemoveSplit_ReplacesBackgroundDisablesMaskAndInsertsSmartLayerAbove()
    {
        var result = LayerDocOps.ApplyRemoveSplit(Doc(), "L1", new LayerDocOps.RemoveSplitParams
        {
            RepairedUrl = "/api/gen?id=repaired_bg.png",
            CutoutUrl = "/api/gen?id=cutout.png",
            SourceUrl = "/api/gen?id=cutout_hd.png",
            SrcW = 2048,
            SrcH = 2048,
            X = 120,
            Y = 180,
            W = 220,
            H = 310,
            SmartParams = Node("""{"workflowId":"remove-split"}"""),
        });

        var doc = Parse(result.DocJson);
        var layers = doc.GetProperty("layers");
        Assert.Equal(2, layers.GetArrayLength());

        // 底图：url 换新、蒙版数据保留、显影停用、标 edited
        var bg = layers[0];
        Assert.Equal("/api/gen?id=repaired_bg.png", bg.GetProperty("url").GetString());
        Assert.True(bg.GetProperty("hasMask").GetBoolean());
        Assert.Equal("/api/gen?id=mask.png", bg.GetProperty("maskUrl").GetString());
        Assert.True(bg.GetProperty("maskDisabled").GetBoolean());
        Assert.True(bg.GetProperty("edited").GetBoolean());

        // 智能层紧邻上方，几何/原生尺寸/资源全对
        var smart = layers[1];
        Assert.Equal(result.SmartLayerId, smart.GetProperty("id").GetString());
        Assert.Equal("smart", smart.GetProperty("kind").GetString());
        Assert.Equal("/api/gen?id=cutout.png", smart.GetProperty("url").GetString());
        Assert.Equal("/api/gen?id=cutout_hd.png", smart.GetProperty("sourceUrl").GetString());
        Assert.Equal(2048, smart.GetProperty("srcW").GetInt32());
        Assert.Equal(2048, smart.GetProperty("srcH").GetInt32());
        Assert.Equal(120, smart.GetProperty("x").GetDouble());
        Assert.Equal(180, smart.GetProperty("y").GetDouble());
        Assert.Equal(220, smart.GetProperty("w").GetDouble());
        Assert.Equal(310, smart.GetProperty("h").GetDouble());
        Assert.Equal(1, smart.GetProperty("opacity").GetDouble());
        Assert.True(smart.GetProperty("visible").GetBoolean());
        Assert.Equal("remove-split", smart.GetProperty("smartParams").GetProperty("workflowId").GetString());

        // 焦点切到新层；名字按底图名派生
        Assert.Equal(result.SmartLayerId, doc.GetProperty("selectedId").GetString());
        Assert.Equal("底图 智能主体", smart.GetProperty("name").GetString());
    }

    /// <summary>没有蒙版的图层不该被凭空加上 maskDisabled。</summary>
    [Fact]
    public void ApplyRemoveSplit_NoMask_DoesNotAddMaskDisabled()
    {
        var result = LayerDocOps.ApplyRemoveSplit(Doc(withMask: false), "L1", new LayerDocOps.RemoveSplitParams
        {
            CutoutUrl = "/c.png",
            SrcW = 10,
            SrcH = 10,
            W = 10,
            H = 10,
        });
        var bg = Parse(result.DocJson).GetProperty("layers")[0];
        Assert.False(bg.TryGetProperty("maskDisabled", out _));
        // repairedUrl 缺省 = 沿用原 url（不强改成 null）
        Assert.Equal("/api/gen?id=bg.png", bg.GetProperty("url").GetString());
    }

    /// <summary>目标图层不存在：照实报错，不猜、不在末尾乱插。</summary>
    [Fact]
    public void ApplyRemoveSplit_UnknownTarget_Throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            LayerDocOps.ApplyRemoveSplit(Doc(), "L99", new LayerDocOps.RemoveSplitParams
            {
                CutoutUrl = "/c.png",
                SrcW = 1,
                SrcH = 1,
                W = 1,
                H = 1,
            }));
        Assert.Contains("L99", ex.Message);
    }

    // ─────────────────────── 文字层 ───────────────────────

    /// <summary>新建文字层：kind=text + 后端渲染的位图 url + 文字属性；前端合成按位图画。</summary>
    [Fact]
    public void UpsertTextLayer_CreatesTextLayerWithRenderedBitmap()
    {
        var result = LayerDocOps.UpsertTextLayer(Doc(withMask: false), new LayerDocOps.TextLayerParams
        {
            Name = "标题",
            Url = "/text-render-1.png",
            SrcW = 400,
            SrcH = 80,
            X = 100,
            Y = 60,
            W = 400,
            H = 80,
            Z = 50,
            Text = Node("""{"content":"开始游戏","fontSize":48,"color":"#ffcc00"}"""),
        });

        var layers = Parse(result.DocJson).GetProperty("layers");
        var text = layers[1];
        Assert.Equal("text", text.GetProperty("kind").GetString());
        Assert.Equal("标题", text.GetProperty("name").GetString());
        Assert.Equal("/text-render-1.png", text.GetProperty("url").GetString());
        Assert.Equal("开始游戏", text.GetProperty("text").GetProperty("content").GetString());
        Assert.Equal(48, text.GetProperty("text").GetProperty("fontSize").GetInt32());
        Assert.Equal(result.LayerId, text.GetProperty("id").GetString());
    }

    /// <summary>改已有文字层：换渲染图与属性，不新增图层、不改可见性之外的既有状态。</summary>
    [Fact]
    public void UpsertTextLayer_UpdatesExisting()
    {
        var doc = LayerDocOps.UpsertTextLayer(Doc(withMask: false), new LayerDocOps.TextLayerParams
        {
            Name = "标题", Url = "/v1.png", SrcW = 10, SrcH = 10, W = 10, H = 10,
            Text = Node("""{"content":"开始"}"""),
        }).DocJson;

        var result = LayerDocOps.UpsertTextLayer(doc, new LayerDocOps.TextLayerParams
        {
            LayerId = "L2",
            Url = "/v2.png",
            SrcW = 20,
            SrcH = 20,
            X = 5,
            Y = 5,
            W = 20,
            H = 20,
            Text = Node("""{"content":"继续"}"""),
        });

        var layers = Parse(result.DocJson).GetProperty("layers");
        Assert.Equal(2, layers.GetArrayLength());
        Assert.Equal("/v2.png", layers[1].GetProperty("url").GetString());
        Assert.Equal("继续", layers[1].GetProperty("text").GetProperty("content").GetString());
        Assert.Equal("标题", layers[1].GetProperty("name").GetString()); // 名字没给 = 保留
    }

    /// <summary>换像素：按图层 id 改 url/sourceUrl，几何与尺寸、其它层都不动；id 不存在报错，不按名字猜。</summary>
    [Fact]
    public void ReplaceLayerUrl_SwapsUrlByIdKeepsGeometry_AndRejectsMissingLayer()
    {
        const string doc = """{"canvas":{"w":200,"h":100},"layers":[{"id":"L1","kind":"pixel","name":"底图","url":"/api/gen?id=old","srcW":200,"srcH":100,"x":0,"y":0,"w":200,"h":100,"opacity":1,"visible":true},{"id":"L2","kind":"smart","name":"背景框","url":"/api/gen?id=cut","x":10,"y":10,"w":90,"h":60}],"selectedId":"L1"}""";
        var result = JsonDocument.Parse(LayerDocOps.ReplaceLayerUrl(doc, "L1", "/api/gen?id=new")).RootElement;
        var layers = result.GetProperty("layers");
        Assert.Equal("/api/gen?id=new", layers[0].GetProperty("url").GetString());
        Assert.Equal("/api/gen?id=new", layers[0].GetProperty("sourceUrl").GetString());
        Assert.Equal(200, layers[0].GetProperty("srcW").GetInt32());
        Assert.Equal(200, layers[0].GetProperty("w").GetInt32());
        Assert.Equal("/api/gen?id=cut", layers[1].GetProperty("url").GetString()); // 其它层不动

        Assert.Throws<InvalidOperationException>(() => LayerDocOps.ReplaceLayerUrl(doc, "L99", "/api/gen?id=new"));
        Assert.Throws<InvalidOperationException>(() => LayerDocOps.ReplaceLayerUrl(doc, "L1", ""));
    }

    /// <summary>锁定层不能删（一切删层经 RemoveLayer 这一个闸门）；未锁定层照常删。</summary>
    [Fact]
    public void RemoveLayer_LockedLayer_Refuses_UnlockedLayer_Removes()
    {
        const string doc = """{"canvas":{"w":200,"h":100},"layers":[{"id":"L1","name":"原图","locked":true,"url":"/api/gen?id=a","x":0,"y":0,"w":200,"h":100,"opacity":1,"visible":true},{"id":"L2","name":"元素甲","url":"/api/gen?id=b","x":0,"y":0,"w":10,"h":10,"opacity":1,"visible":true}],"selectedId":"L2"}""";

        var ex = Assert.Throws<InvalidOperationException>(() => LayerDocOps.RemoveLayer(doc, "L1"));
        Assert.Contains("「原图」已锁定", ex.Message);
        Assert.Contains("先解锁再删除", ex.Message);

        var after = JsonDocument.Parse(LayerDocOps.RemoveLayer(doc, "L2")).RootElement.GetProperty("layers");
        Assert.Equal(1, after.GetArrayLength());
        Assert.Equal("L1", after[0].GetProperty("id").GetString());
    }

    /// <summary>锁定层的像素编辑照常生效：锁定只挡删与挪，不挡换像素。</summary>
    [Fact]
    public void ReplaceLayerUrl_LockedLayer_StillEditsPixels()
    {
        const string doc = """{"canvas":{"w":200,"h":100},"layers":[{"id":"L1","name":"工作底图","locked":true,"url":"/api/gen?id=old","x":0,"y":0,"w":200,"h":100,"opacity":1,"visible":true}]}""";
        var result = JsonDocument.Parse(LayerDocOps.ReplaceLayerUrl(doc, "L1", "/api/gen?id=new")).RootElement;
        Assert.Equal("/api/gen?id=new", result.GetProperty("layers")[0].GetProperty("url").GetString());
    }

    /// <summary>开工复制底图：工作底图默认锁定，原图锁定；工作底图是锁定层，但挖空（ApplyRemoveSplit）照常改它的像素。</summary>
    [Fact]
    public void SplitBaseSetup_WorkingBaseLockedByDefault_AndStillEditable()
    {
        const string doc = """{"canvas":{"w":200,"h":100},"layers":[{"id":"L1","name":"底图","url":"/api/gen?id=bg","x":0,"y":0,"w":200,"h":100,"opacity":1,"visible":true}]}""";
        var setupDoc = LayerDocOps.SplitBaseSetup(doc, "L1");
        var setup = JsonDocument.Parse(setupDoc).RootElement.GetProperty("layers");
        Assert.Equal(2, setup.GetArrayLength());
        Assert.True(setup[0].GetProperty("locked").GetBoolean());          // 原图
        Assert.True(setup[1].GetProperty("locked").GetBoolean());          // 工作底图
        var workingId = setup[1].GetProperty("id").GetString()!;

        var edited = LayerDocOps.ApplyRemoveSplit(setupDoc, workingId, new LayerDocOps.RemoveSplitParams
        {
            CutoutUrl = "/api/gen?id=cut", RepairedUrl = "/api/gen?id=repaired", SrcW = 10, SrcH = 10, W = 10, H = 10,
        });
        var layers = JsonDocument.Parse(edited.DocJson).RootElement.GetProperty("layers");
        Assert.Equal(3, layers.GetArrayLength());
        Assert.Equal("/api/gen?id=repaired", layers[1].GetProperty("url").GetString());   // 工作底图换像素
        Assert.True(layers[1].GetProperty("locked").GetBoolean());                        // 锁定不被像素编辑清掉
    }

    /// <summary>文档本身坏了：明确报错，不静默产出一份空文档。</summary>
    [Fact]
    public void ParseDoc_BrokenJson_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => LayerDocOps.UpsertTextLayer("not json", new LayerDocOps.TextLayerParams
        {
            Url = "/x.png", SrcW = 1, SrcH = 1, W = 1, H = 1,
        }));
        Assert.Throws<InvalidOperationException>(() => LayerDocOps.UpsertTextLayer("""{"canvas":{"w":1,"h":1}}""",
            new LayerDocOps.TextLayerParams { Url = "/x.png", SrcW = 1, SrcH = 1, W = 1, H = 1 }));
    }

    // ─────────────────────── 视图标记（无损操作） ───────────────────────

    /// <summary>两层文档：L1 底、L2 上；可指定各层的视图标记（null = 该键不写，即缺省）。</summary>
    static string TwoLayers(bool? l1Visible, bool? l1Locked, bool? l2Visible, bool? l2Locked, bool? l2MaskDisabled = null)
    {
        static string Flags(bool? visible, bool? locked, bool? maskDisabled)
        {
            var parts = new List<string>();
            if (visible is { } v) parts.Add($"\"visible\": {(v ? "true" : "false")}");
            if (locked is { } l) parts.Add($"\"locked\": {(l ? "true" : "false")}");
            if (maskDisabled is { } m) parts.Add($"\"maskDisabled\": {(m ? "true" : "false")}");
            return parts.Count == 0 ? "" : ", " + string.Join(", ", parts);
        }
        return "{\"canvas\":{\"w\":10,\"h\":10,\"bg\":null},\"layers\":["
             + "{\"id\":\"L1\",\"name\":\"底\",\"url\":\"/a\"" + Flags(l1Visible, l1Locked, null) + "},"
             + "{\"id\":\"L2\",\"name\":\"上\",\"url\":\"/b\"" + Flags(l2Visible, l2Locked, l2MaskDisabled) + "}"
             + "]}";
    }

    static bool? FlagOf(string docJson, string layerId, string key)
    {
        foreach (var layer in JsonDocument.Parse(docJson).RootElement.GetProperty("layers").EnumerateArray())
        {
            if (layer.GetProperty("id").GetString() != layerId) continue;
            return layer.TryGetProperty(key, out var v) ? v.GetBoolean() : null;
        }
        throw new InvalidOperationException($"图层 {layerId} 不在文档里");
    }

    [Fact]
    public void ViewFlagKeys_IsTheSingleListOfThreeFlags()
    {
        Assert.Equal(new[] { "visible", "locked", "maskDisabled" }, LayerDocOps.ViewFlagKeys);
    }

    [Fact]
    public void OverlayViewFlags_StepDidNotTouchFlag_TakesCurrentFlag_UndoBrushKeepsVisibility()
    {
        // 笔刷步：前后快照的显隐 / 锁定 / 蒙版开关都没变；当前文档里 L2 已被隐藏 → 撤销它之后仍隐藏。
        var stepBefore = TwoLayers(l1Visible: true, l1Locked: null, l2Visible: true, l2Locked: null);
        var stepAfter = TwoLayers(l1Visible: true, l1Locked: null, l2Visible: true, l2Locked: null);
        var current = TwoLayers(l1Visible: true, l1Locked: null, l2Visible: false, l2Locked: null);

        var merged = LayerDocOps.OverlayViewFlags(stepBefore, current, stepBefore, stepAfter);

        Assert.Equal(false, FlagOf(merged, "L2", "visible"));
    }

    [Fact]
    public void OverlayViewFlags_StepChangedMaskFlag_TakesTargetFlag_UndoAiEditReEnablesMask()
    {
        // AI 编辑步把 L2 的蒙版显影停用（缺省 → true）；当前文档仍是停用。撤销这一步 → 回到目标快照的缺省（显影恢复）。
        var stepBefore = TwoLayers(l1Visible: true, l1Locked: null, l2Visible: true, l2Locked: null, l2MaskDisabled: null);
        var stepAfter = TwoLayers(l1Visible: true, l1Locked: null, l2Visible: true, l2Locked: null, l2MaskDisabled: true);
        var current = stepAfter;

        var merged = LayerDocOps.OverlayViewFlags(stepBefore, current, stepBefore, stepAfter);

        Assert.Null(FlagOf(merged, "L2", "maskDisabled"));
    }

    [Fact]
    public void OverlayViewFlags_StepChangedLock_RevertedOnUndo_WhileUnchangedFlagsFollowCurrent()
    {
        // 工作底图开工时被这一步锁定：撤销它要拿掉锁（目标值）；这一步没动的显隐取当前文档（已隐藏）。
        var stepBefore = TwoLayers(l1Visible: true, l1Locked: null, l2Visible: true, l2Locked: null);
        var stepAfter = TwoLayers(l1Visible: true, l1Locked: true, l2Visible: true, l2Locked: true);
        var current = TwoLayers(l1Visible: false, l1Locked: true, l2Visible: false, l2Locked: true);

        var merged = LayerDocOps.OverlayViewFlags(stepBefore, current, stepBefore, stepAfter);

        Assert.Null(FlagOf(merged, "L1", "locked"));
        Assert.Equal(false, FlagOf(merged, "L1", "visible"));
    }

    [Fact]
    public void OverlayViewFlags_RedoTarget_UsesStepAfterForChangedFlags()
    {
        // 重做：目标是 DocAfter。这一步把 L1 锁上了 → 重做后锁上；没动的显隐仍取当前。
        var stepBefore = TwoLayers(l1Visible: true, l1Locked: null, l2Visible: true, l2Locked: null);
        var stepAfter = TwoLayers(l1Visible: true, l1Locked: true, l2Visible: true, l2Locked: null);
        var current = TwoLayers(l1Visible: false, l1Locked: null, l2Visible: true, l2Locked: null);

        var merged = LayerDocOps.OverlayViewFlags(stepAfter, current, stepBefore, stepAfter);

        Assert.Equal(true, FlagOf(merged, "L1", "locked"));
        Assert.Equal(false, FlagOf(merged, "L1", "visible"));
    }

    [Fact]
    public void OverlayViewFlags_LayerOnlyInTarget_KeepsItsOwnFlags()
    {
        // 目标里有 L9（当前文档里已不存在）：它的标记保留自己的，不被覆盖、不报错。
        var target = "{\"layers\":[{\"id\":\"L1\",\"visible\":true},{\"id\":\"L9\",\"visible\":true,\"locked\":true}]}";
        var source = "{\"layers\":[{\"id\":\"L1\",\"visible\":false}]}";

        var merged = LayerDocOps.OverlayViewFlags(target, source, target, target);

        Assert.Equal(false, FlagOf(merged, "L1", "visible"));
        Assert.Equal(true, FlagOf(merged, "L9", "visible"));
        Assert.Equal(true, FlagOf(merged, "L9", "locked"));
    }

    [Fact]
    public void OverlayViewFlags_NothingChanged_ReturnsTargetTextUnchanged()
    {
        var doc = TwoLayers(l1Visible: true, l1Locked: null, l2Visible: false, l2Locked: null);
        Assert.Same(doc, LayerDocOps.OverlayViewFlags(doc, doc, doc, doc));
    }

    [Fact]
    public void OverlayViewFlags_DoesNotTouchNonViewFields()
    {
        // 结构字段（opacity / 像素 url）即使两边不同，也只能取 target 的；未被这一步改动的 visible 取当前。
        var target = "{\"layers\":[{\"id\":\"L1\",\"url\":\"/old\",\"opacity\":0.4,\"visible\":true}]}";
        var source = "{\"layers\":[{\"id\":\"L1\",\"url\":\"/new\",\"opacity\":1,\"visible\":false}]}";

        var merged = JsonDocument.Parse(LayerDocOps.OverlayViewFlags(target, source, target, target)).RootElement.GetProperty("layers")[0];

        Assert.Equal("/old", merged.GetProperty("url").GetString());
        Assert.Equal(0.4, merged.GetProperty("opacity").GetDouble());
        Assert.False(merged.GetProperty("visible").GetBoolean());
    }

    // ─────────────────────── 替换图层（重抠：编辑而非删除） ───────────────────────

    [Fact]
    public void ReplaceLayer_NewLandsInOldSlot_CarriesLockAndVisibility()
    {
        // 真实重抠的形状：新层落在旧层下面（[原图, 工作底图, 新, 旧]）；旧层锁定、隐藏。替换后新层占旧层的位，带走锁定与隐藏。
        const string doc = """{"canvas":{"w":10,"h":10},"layers":[{"id":"L1","name":"原图","role":"split-original","locked":true,"url":"/a"},{"id":"L2","name":"工作底图","role":"split-working-base","locked":true,"url":"/b"},{"id":"L4","name":"甲","url":"/n","visible":true},{"id":"L3","name":"甲","locked":true,"visible":false,"url":"/o"}]}""";

        var layers = JsonDocument.Parse(LayerDocOps.ReplaceLayer(doc, "L3", "L4")).RootElement.GetProperty("layers");

        Assert.Equal(3, layers.GetArrayLength());
        Assert.Equal(new[] { "L1", "L2", "L4" }, layers.EnumerateArray().Select(l => l.GetProperty("id").GetString()).ToArray());
        Assert.True(layers[2].GetProperty("locked").GetBoolean());
        Assert.False(layers[2].GetProperty("visible").GetBoolean());
    }

    [Fact]
    public void ReplaceLayer_NewAboveOld_LandsInOldSlot()
    {
        const string doc = """{"canvas":{"w":10,"h":10},"layers":[{"id":"L1","name":"底","url":"/a"},{"id":"L3","name":"甲","locked":true,"url":"/o"},{"id":"L4","name":"甲","url":"/n"}]}""";

        var layers = JsonDocument.Parse(LayerDocOps.ReplaceLayer(doc, "L3", "L4")).RootElement.GetProperty("layers");

        Assert.Equal(new[] { "L1", "L4" }, layers.EnumerateArray().Select(l => l.GetProperty("id").GetString()).ToArray());
        Assert.True(layers[1].GetProperty("locked").GetBoolean());
    }

    [Fact]
    public void ReplaceLayer_UnknownLayer_Throws()
    {
        const string doc = """{"canvas":{"w":10,"h":10},"layers":[{"id":"L1","name":"底","url":"/a"}]}""";
        Assert.Throws<InvalidOperationException>(() => LayerDocOps.ReplaceLayer(doc, "L9", "L1"));
        Assert.Throws<InvalidOperationException>(() => LayerDocOps.ReplaceLayer(doc, "L1", "L9"));
    }

    // ─────────────────────── 工作底图备份与放回（拆 UI） ───────────────────────

    /// <summary>开工后的文档：L1 原图（最下、锁定）、L2 工作底图（锁定）、L3 元素甲。</summary>
    const string SplitStartDoc = """{"canvas":{"w":10,"h":10},"layers":[{"id":"L1","name":"原图","role":"split-original","locked":true,"url":"/a"},{"id":"L2","name":"工作底图","role":"split-working-base","locked":true,"url":"/b"},{"id":"L3","name":"甲","url":"/c"}]}""";

    [Fact]
    public void WorkingBaseSnapshotOf_ReturnsIdJsonAndIndex_AndNullWhenAbsent()
    {
        var snap = LayerDocOps.WorkingBaseSnapshotOf(SplitStartDoc);
        Assert.NotNull(snap);
        Assert.Equal("L2", snap!.Id);
        Assert.Equal(1, snap.Index);
        Assert.Contains("\"role\":\"split-working-base\"", snap.LayerJson);

        const string noBase = """{"canvas":{"w":10,"h":10},"layers":[{"id":"L1","name":"原图","role":"split-original","locked":true,"url":"/a"},{"id":"L3","name":"甲","url":"/c"}]}""";
        Assert.Null(LayerDocOps.WorkingBaseSnapshotOf(noBase));
    }

    [Fact]
    public void RestoreWorkingBase_InsertsAtRecordedIndex_WithSameId()
    {
        var backup = LayerDocOps.WorkingBaseSnapshotOf(SplitStartDoc)!;
        const string noBase ="""{"canvas":{"w":10,"h":10},"layers":[{"id":"L1","name":"原图","role":"split-original","locked":true,"url":"/a"},{"id":"L3","name":"甲","url":"/c"}]}""";

        var restored = LayerDocOps.RestoreWorkingBase(noBase, backup.LayerJson, backup.Index);

        Assert.Equal("L2", restored.LayerId);
        var layers = JsonDocument.Parse(restored.DocJson).RootElement.GetProperty("layers");
        Assert.Equal(new[] { "L1", "L2", "L3" }, layers.EnumerateArray().Select(l => l.GetProperty("id").GetString()).ToArray());
        Assert.Equal("split-working-base", layers[1].GetProperty("role").GetString());
        Assert.True(layers[1].GetProperty("locked").GetBoolean());
    }

    [Fact]
    public void RestoreWorkingBase_InvalidIndex_LandsJustAboveOriginal()
    {
        var backup = LayerDocOps.WorkingBaseSnapshotOf(SplitStartDoc)!;
        const string noBase = """{"canvas":{"w":10,"h":10},"layers":[{"id":"L1","name":"原图","role":"split-original","locked":true,"url":"/a"},{"id":"L3","name":"甲","url":"/c"}]}""";

        var restored = LayerDocOps.RestoreWorkingBase(noBase, backup.LayerJson, 0);   // 0 = 压到原图下面，非法 → 夹到原图之上

        var layers = JsonDocument.Parse(restored.DocJson).RootElement.GetProperty("layers");
        Assert.Equal("L1", layers[0].GetProperty("id").GetString());
        Assert.Equal("L2", layers[1].GetProperty("id").GetString());
    }

    [Fact]
    public void RestoreWorkingBase_IdTakenByAnotherLayer_GetsFreshId()
    {
        var backup = LayerDocOps.WorkingBaseSnapshotOf(SplitStartDoc)!;
        // 工作底图被删后，新层复用了它的 id L2：放回时不能撞号。
        const string reused = """{"canvas":{"w":10,"h":10},"layers":[{"id":"L1","name":"原图","role":"split-original","locked":true,"url":"/a"},{"id":"L2","name":"新文字","url":"/t"}]}""";

        var restored = LayerDocOps.RestoreWorkingBase(reused, backup.LayerJson, backup.Index);

        Assert.NotEqual("L2", restored.LayerId);
        var layers = JsonDocument.Parse(restored.DocJson).RootElement.GetProperty("layers");
        Assert.Equal(3, layers.GetArrayLength());
        Assert.Equal(restored.LayerId, layers[1].GetProperty("id").GetString());   // 备份下标 1 = 原图之上，新 id 的层落在那里
        Assert.Equal("新文字", layers[2].GetProperty("name").GetString());        // 撞号的旧层原样保留在它上面
    }

    [Fact]
    public void RestoreWorkingBase_NoOriginalLayer_Throws()
    {
        var backup = LayerDocOps.WorkingBaseSnapshotOf(SplitStartDoc)!;
        const string noOriginal = """{"canvas":{"w":10,"h":10},"layers":[{"id":"L3","name":"甲","url":"/c"}]}""";
        Assert.Throws<InvalidOperationException>(() => LayerDocOps.RestoreWorkingBase(noOriginal, backup.LayerJson, backup.Index));
    }

    [Fact]
    public void ApplyViewPatch_SetsOnlyGivenFlags_AndRejectsUnknownLayer()
    {
        var doc = TwoLayers(l1Visible: true, l1Locked: null, l2Visible: true, l2Locked: null);

        var after = LayerDocOps.ApplyViewPatch(doc, new Dictionary<string, LayerDocOps.ViewFlagsPatch>
        {
            ["L2"] = new LayerDocOps.ViewFlagsPatch(Visible: false, Locked: true),
        });

        Assert.Equal(true, FlagOf(after, "L1", "visible"));           // 没点名的层不动
        Assert.Equal(false, FlagOf(after, "L2", "visible"));
        Assert.Equal(true, FlagOf(after, "L2", "locked"));
        Assert.Null(FlagOf(after, "L2", "maskDisabled"));              // 没给的项不写

        Assert.Throws<InvalidOperationException>(() => LayerDocOps.ApplyViewPatch(doc, new Dictionary<string, LayerDocOps.ViewFlagsPatch>
        {
            ["L404"] = new LayerDocOps.ViewFlagsPatch(Visible: false),
        }));
    }

    // ─────────────────────────── SameContent（草稿有没有改动） ───────────────────────────

    [Fact]
    public void SameContent_KeyOrderDoesNotMatter()
    {
        var a = "{\"canvas\":{\"w\":4,\"h\":4},\"layers\":[{\"id\":\"L1\",\"x\":0,\"visible\":true}]}";
        var b = "{\"layers\":[{\"visible\":true,\"x\":0,\"id\":\"L1\"}],\"canvas\":{\"h\":4,\"w\":4}}";
        Assert.True(LayerDocOps.SameContent(a, b));
    }

    [Fact]
    public void SameContent_NumbersCompareByValue_IntAndDecimalEqual()
    {
        var a = "{\"layers\":[{\"id\":\"L1\",\"x\":1,\"opacity\":1}]}";
        var b = "{\"layers\":[{\"id\":\"L1\",\"x\":1.0,\"opacity\":1.00}]}";
        Assert.True(LayerDocOps.SameContent(a, b));
        Assert.False(LayerDocOps.SameContent(a, "{\"layers\":[{\"id\":\"L1\",\"x\":2,\"opacity\":1}]}"));
    }

    [Fact]
    public void SameContent_MissingVisible_DefaultsToTrue()
    {
        var missing = "{\"layers\":[{\"id\":\"L1\"}]}";
        Assert.True(LayerDocOps.SameContent(missing, "{\"layers\":[{\"id\":\"L1\",\"visible\":true}]}"));
        Assert.False(LayerDocOps.SameContent(missing, "{\"layers\":[{\"id\":\"L1\",\"visible\":false}]}"));
    }

    [Fact]
    public void SameContent_MissingLockedAndMaskDisabled_DefaultToFalse()
    {
        var missing = "{\"layers\":[{\"id\":\"L1\"}]}";
        Assert.True(LayerDocOps.SameContent(missing, "{\"layers\":[{\"id\":\"L1\",\"locked\":false,\"maskDisabled\":false}]}"));
        Assert.False(LayerDocOps.SameContent(missing, "{\"layers\":[{\"id\":\"L1\",\"locked\":true}]}"));
        Assert.False(LayerDocOps.SameContent(missing, "{\"layers\":[{\"id\":\"L1\",\"maskDisabled\":true}]}"));
    }

    [Fact]
    public void SameContent_LayerOrderMatters()
    {
        var a = "{\"layers\":[{\"id\":\"L1\"},{\"id\":\"L2\"}]}";
        var b = "{\"layers\":[{\"id\":\"L2\"},{\"id\":\"L1\"}]}";
        Assert.False(LayerDocOps.SameContent(a, b));
    }

    [Fact]
    public void SameContent_AnyOtherFieldDifference_IsAChange()
    {
        var a = "{\"layers\":[{\"id\":\"L1\",\"name\":\"底图\",\"url\":\"/api/gen?id=v1\"}]}";
        Assert.False(LayerDocOps.SameContent(a, "{\"layers\":[{\"id\":\"L1\",\"name\":\"改名\",\"url\":\"/api/gen?id=v1\"}]}"));
        Assert.False(LayerDocOps.SameContent(a, "{\"layers\":[{\"id\":\"L1\",\"name\":\"底图\",\"url\":\"/api/gen?id=v2\"}]}"));
        Assert.False(LayerDocOps.SameContent(a, "{\"layers\":[{\"id\":\"L1\",\"name\":\"底图\"}]}"));
    }

    [Fact]
    public void SameContent_StringDigitIsNotANumber()
    {
        Assert.False(LayerDocOps.SameContent("{\"layers\":[{\"id\":\"1\"}]}", "{\"layers\":[{\"id\":1}]}"));
    }

    [Fact]
    public void SameContent_BrokenJson_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => LayerDocOps.SameContent("{not json", "{\"layers\":[]}"));
    }
}
