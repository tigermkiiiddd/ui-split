using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Media;
using SpritePipeline.Core.Providers;
using SpritePipeline.Core.Server;
using SpritePipeline.Core.UiSplit;
using GenTaskStatus = SpritePipeline.Core.Tasks.TaskStatus;

namespace UiSplitServer;

/// <summary>
/// 图层编辑器的 AI 编辑路由（身份键 = screenId，母产品 projectId/canvasId/nodeId/versionKey 四元组在 ui-split 收拢为一元）。
///
/// 四个动作（母产品同名实现移植，语义与字段一一对应）：
/// - <c>POST /api/editor/text-render</c>：文字属性 + 文字框 → 渲染位图 + 放置（层 x/y、超框报告）。**唯一渲染处** = 共享层
///   <see cref="TextRender"/>；编辑器把返回的位图当普通位图层画，agent 对比与人看到的必然是同一张。
/// - <c>POST /api/editor/inpaint</c>：按蒙版局部重绘/移除（任务角色 <c>editor_inpaint</c>），等任务到终态后同步返回。
/// - <c>POST /api/editor/outpaint</c>：AI 扩图（任务角色 <c>editor_outpaint</c>）。扩图量由后端**量源图的透明边距**得出，
///   前端不传像素；出图后裁掉 16 对齐多补的零头，成品尺寸恒等于用户画布。
/// - <c>POST /api/editor/remove-split</c>：移除 + 抠图二合一（任务角色 <c>remove_split</c>），产出背景图与透明抠图两张。
///
/// 另有两条同族薄路由（同样是母产品同名移植、编辑器流程直接依赖，缺了动作会在半路 404）：
/// - <c>GET /api/fonts</c>：字体清单（单源 <see cref="TextRender.ListFonts"/>，文字工具的下拉来源）。
/// - <c>POST /api/layerdoc/apply-remove-split</c>：抠图结果落成智能图层（规则单源在共享层 <see cref="LayerDocOps"/>，
///   编辑器把内存文档发上来、拿回变换后的文档）。
///
/// 三条任务通道路由对前端都是**同步语义**（等终态再回），但底层任务仍走 <see cref="Tasks"/>：
/// 有 taskId、过本地显卡闸门、进「记录」面板、重启可续。超时如实回「还在跑」并带 taskId，不取消任务。
/// 蒙版极性沿用编辑器口径：**透明（alpha=0）= 涂过 = 编辑区**，这里原样透传，不取反。
/// </summary>
public sealed partial class StudioApp
{
    /// <summary>编辑器任务通道的等待上限（母产品同值 10 分钟）。</summary>
    static readonly TimeSpan EditorTaskTimeout = TimeSpan.FromMinutes(10);

    /// <summary>移除拆图 / 局部编辑的任务角色名（providers.json capabilities.tasks 里的字面量，单一出处）。</summary>
    const string RemoveSplitRole = "remove_split";
    const string EditorInpaintRole = "editor_inpaint";
    const string EditorOutpaintRole = "editor_outpaint";
    /// <summary>编辑器产物的内容键缺省（母产品同值）：编辑器请求不带 contentId 时用它。</summary>
    const string EditorContentId = "editor";

    internal void RegisterEditorRoutes()
    {
        // GET /api/fonts?screenId= — 系统字体 + 用户上传字体（ui-split 单根 &lt;root&gt;/assets/fonts/）。
        // 清单单源在 TextRender.ListFonts（与拆 UI 的 ui_split_fonts 同一实现，不另写一份）。
        Router.MapGet("/api/fonts", (req, ct) =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "screenId");
            var (system, user) = TextRender.ListFonts(string.IsNullOrEmpty(screenId) ? null : AppOptions.Root);
            return Task.FromResult(Json(200, new { ok = true, system, user }));
        });

        // GET /api/cutout-prompts — 抠图预制词库（单源 config/cutout_prompt_presets.json，§13）。
        // 「AI 移除拆图」弹窗的按钮词只认这一份。
        // 词库缺失/解析失败 = 500 如实报（不拿前端写死的镜像顶上）。
        Router.MapGet("/api/cutout-prompts", (_, _) =>
        {
            try
            {
                var c = CutoutPromptCatalog.LoadOrThrow(AppOptions.Root);
                return Task.FromResult(Json(200, new
                {
                    ok = true,
                    targets = c.Targets,
                    keepTail = c.KeepTail,
                    completeBody = c.CompleteBody,
                    nearRemoveTemplate = c.NearRemoveTemplate,
                    keepShadowBody = c.KeepShadowBody,
                }));
            }
            catch (InvalidOperationException ex)
            {
                PipeLog.Error("CutoutPrompts", ex.Message);
                return Task.FromResult(JsonError(500, ex.Message));
            }
        });

        // GET /api/style-presets — 生图风格词库（单源 config/style_presets.json，§13）。
        // 词库缺失/解析失败 = 500 如实报（不拿前端写死的第二份顶上）。
        Router.MapGet("/api/style-presets", (_, _) =>
        {
            try
            {
                var c = StylePresetCatalog.LoadOrThrow(AppOptions.Root);
                return Task.FromResult(Json(200, new { ok = true, categories = c.Categories }));
            }
            catch (InvalidOperationException ex)
            {
                PipeLog.Error("StylePreset", ex.Message);
                return Task.FromResult(JsonError(500, ex.Message));
            }
        });

        // POST /api/editor/text-render — 文字属性 + 文字框 → 渲染位图 + 放置（层 x/y、超框报告）。
        // body: { screenId, content, font?, fontSize, fill?, stroke?, glow?, shadow?, bold?, italic?,
        //         letterSpacing?, lineHeight?, hAlign?, vAlign?, opacity?, box:{x,y,w?,h?}, contentId? }
        // 200: { ok, variantId, url, width, height, margin, layerX, layerY, fit }
        Router.MapPost("/api/editor/text-render", (req, ct) =>
        {
            var body = ParseBody(req.Body);
            if (body.ValueKind != JsonValueKind.Object)
                return Task.FromResult(JsonError(400, "bad body"));
            var (screenId, screenErr) = RequireEditorScreen(req, StrOf(body, "screenId"));
            if (screenErr != null) return Task.FromResult(screenErr);

            // 文字框必填（§20：曾缺省落画布左上 (0,0)，文字「按画布对齐」）。宽高可空 = 框即字。
            TextRender.TextFrame? frame;
            try
            {
                frame = TextFrameOf(body);
            }
            catch (InvalidOperationException ex)
            {
                return Task.FromResult(JsonError(400, ex.Message));
            }
            if (frame == null)
                return Task.FromResult(JsonError(400,
                    "缺文字框 box（x、y 必填，w/h 可空=框即字）：文字按自己的框对齐，不按画布对齐"));

            var contentId = StrOf(body, "contentId") is { Length: > 0 } cid ? cid : EditorContentId;
            if (!AssetStore.IsSafePathSegment(contentId))
                return Task.FromResult(JsonError(400, $"contentId 不是安全的单一路径段: '{contentId}'"));

            try
            {
                // 字号/内容/效果/对齐的合法性全在 TextRender.Render 一处校验（不在这里抄第二份判据）。
                var request = new TextRender.Request
                {
                    Content = StrOf(body, "content") ?? "",
                    Font = StrOf(body, "font"),
                    FontSize = NumOf(body, "fontSize") ?? 0,
                    Fill = TextEffect<TextRender.PaintSpec>(body, "fill"),
                    Stroke = TextEffect<TextRender.StrokeSpec>(body, "stroke"),
                    Glow = TextEffect<TextRender.GlowSpec>(body, "glow"),
                    Shadow = TextEffect<TextRender.ShadowSpec>(body, "shadow"),
                    Bold = BoolOf(body, "bold") ?? false,
                    Italic = BoolOf(body, "italic") ?? false,
                    LetterSpacing = NumOf(body, "letterSpacing") ?? 0,
                    LineHeight = NumOf(body, "lineHeight") ?? 1.3,
                    HAlign = StrOf(body, "hAlign") ?? "left",
                    VAlign = StrOf(body, "vAlign") ?? "top",
                    Opacity = NumOf(body, "opacity") ?? 1,
                };
                // 用户上传字体：<root>/assets/fonts/（与拆 UI 文字层同一个读取实现）。
                var rendered = TextRender.Render(request,
                    name => UiSplitService.ReadUserFont(AppOptions.Root, name));
                var placement = TextRender.Place(rendered, frame, request.HAlign, request.VAlign);

                // 变体落盘（编辑器要 url 可加载；层 x/y 已含效果外扩的 margin 偏移）。
                var variant = Assets.Save(screenId!, contentId,
                    "txtr_" + Guid.NewGuid().ToString("N")[..9], 0, rendered.Png, "png");
                PipeLog.Info("Api",
                    $"POST /api/editor/text-render screen={screenId} variant={variant} {rendered.Width}x{rendered.Height} " +
                    $"font={request.Font ?? "(默认)"} box=({frame.X},{frame.Y},{frame.W?.ToString() ?? "墨迹"}x{frame.H?.ToString() ?? "墨迹"})");
                return Task.FromResult(Json(200, new
                {
                    ok = true,
                    variantId = variant.ToString(),
                    url = "/api/gen?id=" + variant,
                    width = rendered.Width,
                    height = rendered.Height,
                    margin = rendered.Margin,
                    layerX = placement.LayerX,
                    layerY = placement.LayerY,
                    fit = placement.Fit,
                }));
            }
            catch (InvalidOperationException ex)
            {
                return Task.FromResult(JsonError(400, ex.Message));
            }
        });

        // POST /api/layerdoc/apply-remove-split — 抠图结果落成智能图层（「AI 移除拆图」拿到产物后的落层一步）。
        // body: { docJson, targetLayerId, cutoutUrl, repairedUrl?, sourceUrl?, srcW, srcH, x, y, w, h, smartName?, smartParams? }
        // 200: { ok, docJson, smartLayerId }
        // 无状态：不落库、不读画布、不播事件——规则单源在共享层 LayerDocOps（编辑器与拆 UI 流水线同一实现）。
        Router.MapPost("/api/layerdoc/apply-remove-split", (req, ct) =>
        {
            var body = ParseBody(req.Body);
            if (body.ValueKind != JsonValueKind.Object)
                return Task.FromResult(JsonError(400, "bad body"));
            var docJson = StrOf(body, "docJson");
            var targetLayerId = StrOf(body, "targetLayerId");
            var cutoutUrl = StrOf(body, "cutoutUrl");
            if (string.IsNullOrWhiteSpace(docJson)) return Task.FromResult(JsonError(400, "docJson 必填"));
            if (string.IsNullOrWhiteSpace(targetLayerId)) return Task.FromResult(JsonError(400, "targetLayerId 必填"));
            if (string.IsNullOrWhiteSpace(cutoutUrl)) return Task.FromResult(JsonError(400, "cutoutUrl 必填"));
            try
            {
                var result = LayerDocOps.ApplyRemoveSplit(docJson, targetLayerId, new LayerDocOps.RemoveSplitParams
                {
                    RepairedUrl = StrOf(body, "repairedUrl"),
                    CutoutUrl = cutoutUrl,
                    SourceUrl = StrOf(body, "sourceUrl"),
                    SrcW = IntOf(body, "srcW") ?? 0,
                    SrcH = IntOf(body, "srcH") ?? 0,
                    X = NumOf(body, "x") ?? 0,
                    Y = NumOf(body, "y") ?? 0,
                    W = NumOf(body, "w") ?? 0,
                    H = NumOf(body, "h") ?? 0,
                    SmartName = StrOf(body, "smartName"),
                    SmartParams = ObjectOf(body, "smartParams"),
                });
                return Task.FromResult(Json(200, new { ok = true, docJson = result.DocJson, smartLayerId = result.SmartLayerId }));
            }
            catch (InvalidOperationException ex)
            {
                // 规则拒绝照实回（文档缺 layers、目标层不存在…），不在下游猜。
                return Task.FromResult(JsonError(400, ex.Message));
            }
        });

        // POST /api/editor/inpaint — 编辑器 AI 局部编辑（任务角色 editor_inpaint，移除/局部重绘）：
        // 前端在图层上涂蒙版后调用（蒙版极性：透明=编辑区）。prompt 可空：空=移除，是否合法由模型能力
        // promptOptional 决定（与提交服务同一判据）。
        // body: { screenId?, sourceRef?|layerUrl?, sourceBase64?|imageBase64?, maskRef?|maskUrl?, maskBase64?,
        //         prompt, maxSampleEdge?, colorRestore?, maskFill?, steps?, seed? }
        // 200: { ok, taskId, editedVariantId, width, height }
        Router.MapPost("/api/editor/inpaint", async (req, ct) =>
        {
            var body = ParseBody(req.Body);
            var (screenId, screenErr) = RequireEditorScreen(req, StrOf(body, "screenId"));
            if (screenErr != null) return screenErr;
            var prompt = (StrOf(body, "prompt") ?? "").Trim();

            // 1. 编辑源图与蒙版（与 remove-split 共用同一个读取入口）。
            var (sourceBytes, srcErr) = ReadEditorImageInput(
                StrOf(body, "sourceBase64"), StrOf(body, "imageBase64"),
                StrOf(body, "sourceRef"), StrOf(body, "layerUrl"), "source");
            if (srcErr != null) return Json(400, new { error = srcErr });
            if (sourceBytes == null) return Json(400, new { error = "sourceRef 或 sourceBase64 必填" });

            var (maskBytes, maskErr) = ReadEditorImageInput(
                StrOf(body, "maskBase64"), null, StrOf(body, "maskRef"), StrOf(body, "maskUrl"), "mask");
            if (maskErr != null) return Json(400, new { error = maskErr });
            if (maskBytes is not { Length: > 0 })
                return Json(400, new { error = "maskRef 或 maskBase64 必填（局部编辑按蒙版圈定改画范围）" });

            // 2. 按任务角色查找模型配置与 Provider（唯一入口，无兜底）。
            var (provider, model, taskErr) = Config.ResolveForTask(EditorInpaintRole);
            if (provider == null || model == null) return Json(503, new { error = taskErr });
            if (prompt.Length == 0 && !model.Capabilities.PromptOptional)
                return Json(400, new { error = "prompt 必填：当前模型不支持空提示词" });

            var request = new ImageTaskRequest
            {
                Prompt = prompt,
                Refs = new[] { sourceBytes },
                // 蒙版原样透传：透明（alpha=0）= 涂过 = 编辑区，这里的链不取反（见 AGENTS「蒙版极性」）。
                Mask = maskBytes,
                Model = model.Id,
                MaxSampleEdge = IntOf(body, "maxSampleEdge") ?? model.Capabilities.MaxSampleEdgeDefault ?? 2048,
                ColorRestore = NumOf(body, "colorRestore") ?? model.Capabilities.ColorRestoreDefault ?? 1.0,
                MaskFill = BoolOf(body, "maskFill") ?? model.Capabilities.MaskFillDefault ?? true,
                Steps = IntOf(body, "steps") ?? model.Capabilities.StepsDefault ?? 9,
                Seed = IntOf(body, "seed"),
            };

            string taskId;
            try
            {
                taskId = Tasks.SubmitImageTaskWithRole(provider, model, EditorInpaintRole, request,
                    screenId!, EditorContentId, Array.Empty<string>(), secret: EditorSplitSecret(provider, req));
            }
            catch (InvalidOperationException ex)
            {
                PipeLog.Warn("Api", $"POST /api/editor/inpaint 被拒 screen={screenId}: {ex.Message}");
                return Json(400, new { error = ex.Message });
            }
            catch (Exception ex)
            {
                PipeLog.Error("Api", $"POST /api/editor/inpaint 提交失败: {ex.Message}");
                return Json(500, new { error = $"提交失败: {ex.Message}" });
            }

            // 3. 等它到终态：编辑器对前端是同步语义，超时就如实报「还在跑」并带 taskId（任务不取消）。
            var (rec, waitErr) = await WaitEditorTaskAsync(taskId, ct);
            if (waitErr != null) return waitErr;

            var editedVariantId = rec!.ResultVariantIds.FirstOrDefault();
            if (string.IsNullOrEmpty(editedVariantId.ToString()))
                return Json(500, new { error = "局部编辑期望获得 1 张产物（编辑后的整图），实际返回 0 张", taskId });

            var (w, h) = MeasureVariantDims(editedVariantId.ToString());
            PipeLog.Info("Api", $"POST /api/editor/inpaint 完成 screen={screenId} task={taskId} edited={editedVariantId}({w}x{h})");
            return Json(200, new
            {
                ok = true,
                taskId,
                editedVariantId = editedVariantId.ToString(),
                width = w,
                height = h,
            });
        });

        // POST /api/editor/outpaint — 编辑器 AI 扩图（任务角色 editor_outpaint）。
        // 与「AI 局部编辑 / 移除拆图」的区别：局部编辑吃 **mask**（表达「改哪里」）；扩图吃 **透明边距**
        // （表达「往哪扩多少」），两者是不同语义的几何量，不能互相顶替，也不共用同一个工作流与 LoRA。
        // body: { screenId?, sourceRef?|layerUrl?, sourceBase64?|imageBase64?, prompt, maxSampleEdge?, colorRestore?, steps?, seed? }
        // 200: { ok, taskId, variantId, width, height, pads:{left,right,top,bottom}, generatedPads:{…} }
        Router.MapPost("/api/editor/outpaint", async (req, ct) =>
        {
            var body = ParseBody(req.Body);
            var (screenId, screenErr) = RequireEditorScreen(req, StrOf(body, "screenId"));
            if (screenErr != null) return screenErr;

            // 1. 读取扩图源图（只需要图：扩多少由它自己的透明边距决定）。
            var (sourceBytes, srcErr) = ReadEditorImageInput(
                StrOf(body, "sourceBase64"), StrOf(body, "imageBase64"),
                StrOf(body, "sourceRef"), StrOf(body, "layerUrl"), "source");
            if (srcErr != null) return Json(400, new { error = srcErr });
            if (sourceBytes == null) return Json(400, new { error = "sourceRef 或 sourceBase64 必填" });

            // 2. 按任务角色查找模型（唯一入口，无兜底）。
            var (provider, model, taskErr) = Config.ResolveForTask(EditorOutpaintRole);
            if (provider == null || model == null) return Json(503, new { error = taskErr });

            // 2b. 扩图描述必填（实测结论 2026-11-13）：模板写死句只说「去掉灰色」，不说「延续什么」——
            // 空描述时模型把外扩区填成单色底，成了一张没有内容的补丁图。这条链的必要输入，不是润色。
            var prompt = (StrOf(body, "prompt") ?? "").Trim();
            if (prompt.Length == 0 && !model.Capabilities.PromptOptional)
                return Json(400, new { error = "扩图描述必填：请写明外扩区要延续什么（如「蓝天与草地向外自然延展，保持原有光影」）——留空会得到一张没有内容的底色补丁" });

            // 3. 先量一次 pads：既用于立即回复前端（让 UI 能显示「扩了多少」），也用于「没有可扩区域」的早退——
            // 不必等一整个采样周期才发现没东西可扩。
            OutpaintPlan plan;
            try
            {
                plan = OutpaintGeometry.MeasureOutpaintPads(sourceBytes, model.Id);
            }
            catch (InvalidOperationException ex)
            {
                return Json(400, new { error = ex.Message });
            }

            var request = new ImageTaskRequest
            {
                Prompt = prompt,
                Refs = new[] { sourceBytes },
                Model = model.Id,
                MaxSampleEdge = IntOf(body, "maxSampleEdge") ?? model.Capabilities.MaxSampleEdgeDefault ?? 2048,
                ColorRestore = NumOf(body, "colorRestore") ?? model.Capabilities.ColorRestoreDefault ?? 1.0,
                Steps = IntOf(body, "steps") ?? model.Capabilities.StepsDefault ?? 9,
                Seed = IntOf(body, "seed"),
            };

            string taskId;
            try
            {
                // 扩图不属拆图链角色（无 splitChannel 闸），凭据走任务通道缺省解析（bundle env）。
                taskId = Tasks.SubmitImageTaskWithRole(provider, model, EditorOutpaintRole, request,
                    screenId!, EditorContentId, Array.Empty<string>());
            }
            catch (InvalidOperationException ex)
            {
                PipeLog.Warn("Api", $"POST /api/editor/outpaint 被拒 screen={screenId}: {ex.Message}");
                return Json(400, new { error = ex.Message });
            }
            catch (Exception ex)
            {
                PipeLog.Error("Api", $"POST /api/editor/outpaint 提交异常: {ex.Message}");
                return Json(500, new { error = $"提交失败: {ex.Message}" });
            }

            // 4. 等它到终态：编辑器对前端是同步语义，超时如实报「还在跑」并带 taskId（任务不取消）。
            //    超时回执额外带 pads（前端要能显示「扩了多少」），其余判定与另两条通道路由同一实现。
            var (rec, waitErr) = await WaitEditorTaskAsync(taskId, ct,
                extraTimeoutFields: new() { ["pads"] = PadsView(plan.Wanted) });
            if (waitErr != null) return waitErr;

            var variantId = rec!.ResultVariantIds.FirstOrDefault();
            if (string.IsNullOrEmpty(variantId.ToString()))
                return Json(500, new { error = "扩图期望获得 1 张产物（外扩补全后的整图），实际返回 0 张", taskId });

            var (w, h) = MeasureVariantDims(variantId.ToString());
            PipeLog.Info("Api",
                $"POST /api/editor/outpaint 完成 screen={screenId} task={taskId} variant={variantId}({w}x{h}) " +
                $"wanted={plan.Wanted} generated={plan.Generated}");
            return Json(200, new
            {
                ok = true,
                taskId,
                variantId = variantId.ToString(),
                width = w,
                height = h,
                pads = PadsView(plan.Wanted),
                generatedPads = PadsView(plan.Generated),
            });
        });

        // POST /api/editor/remove-split — 移除 + 抠图二合一（任务角色 remove_split）：
        // 同步等待产出背景图与透明抠图 PNG 变体，并返回两者的尺寸。
        // body: { screenId?, sourceRef?|layerUrl?, sourceBase64?|imageBase64?, maskRef?|maskUrl?, maskBase64?,
        //         prompt?, cutoutPrompt?, maxSampleEdge?, colorRestore?, maskFill?,
        //         removeCropExpand?, cutoutCropExpand?, bbox?:{x,y,w,h} }
        // 200: { ok, taskId, backgroundVariantId, cutoutVariantId, width, height, cutoutWidth, cutoutHeight, bbox }
        Router.MapPost("/api/editor/remove-split", async (req, ct) =>
        {
            var body = ParseBody(req.Body);
            var (screenId, screenErr) = RequireEditorScreen(req, StrOf(body, "screenId"));
            if (screenErr != null) return screenErr;

            // 抠图提示词不许留空（§18 同一判定：CutoutPromptRules）；移除提示词才可以空。
            var cutoutPrompt = StrOf(body, "cutoutPrompt");
            if (CutoutPromptRules.IsBlank(cutoutPrompt))
                return Json(400, new { error = "抠图提示词不能为空：要写清抠的是什么（如「金黄色圆形金币图标」）；移除提示词可以留空" });

            // 1-2. 读取编辑源图与可选 mask（与 inpaint 路由共用同一个读取入口）。
            var (sourceBytes, srcErr) = ReadEditorImageInput(
                StrOf(body, "sourceBase64"), StrOf(body, "imageBase64"),
                StrOf(body, "sourceRef"), StrOf(body, "layerUrl"), "source");
            if (srcErr != null) return Json(400, new { error = srcErr });
            if (sourceBytes == null) return Json(400, new { error = "sourceRef 或 sourceBase64 必填" });

            var (maskBytes, maskErr) = ReadEditorImageInput(
                StrOf(body, "maskBase64"), null, StrOf(body, "maskRef"), StrOf(body, "maskUrl"), "mask");
            if (maskErr != null) return Json(400, new { error = maskErr });

            // 3. 按任务角色查找模型配置与 Provider（唯一入口，无兜底）。
            var (provider, model, taskErr) = Config.ResolveForTask(RemoveSplitRole);
            if (provider == null || model == null) return Json(503, new { error = taskErr });

            // 蒙版外扩（§16 声明制）：模型未声明区间=不透传（模板值生效）；声明了则给了的值必须落在区间内，
            // 越界直接 400、不夹到边界（§20）。判定单源在 UiSplitService.ValidateCropExpand。
            var removeCropExpand = NumOf(body, "removeCropExpand");
            var cutoutCropExpand = NumOf(body, "cutoutCropExpand");
            try
            {
                UiSplitService.ValidateCropExpand("removeCropExpand", removeCropExpand, model.Capabilities.CropExpandRange);
                UiSplitService.ValidateCropExpand("cutoutCropExpand", cutoutCropExpand, model.Capabilities.CropExpandRange);
            }
            catch (InvalidOperationException ex)
            {
                return Json(400, new { error = ex.Message });
            }

            var request = new ImageTaskRequest
            {
                Prompt = StrOf(body, "prompt") ?? "",
                CutoutPrompt = cutoutPrompt,
                Refs = new[] { sourceBytes },
                // 蒙版原样透传：透明（alpha=0）= 涂过 = 编辑区。
                Mask = maskBytes,
                Model = model.Id,
                MaxSampleEdge = IntOf(body, "maxSampleEdge") ?? model.Capabilities.MaxSampleEdgeDefault ?? 2048,
                ColorRestore = NumOf(body, "colorRestore") ?? model.Capabilities.ColorRestoreDefault ?? 1.0,
                CutoutColorRestore = NumOf(body, "cutoutColorRestore") ?? 1.0,
                MaskFill = BoolOf(body, "maskFill") ?? model.Capabilities.MaskFillDefault ?? true,
                RemoveCropExpand = removeCropExpand,
                CutoutCropExpand = cutoutCropExpand,
                Steps = IntOf(body, "steps") ?? model.Capabilities.StepsDefault ?? 9,
                Seed = IntOf(body, "seed"),
            };

            string taskId;
            try
            {
                taskId = Tasks.SubmitImageTaskWithRole(provider, model, RemoveSplitRole, request,
                    screenId!, EditorContentId, Array.Empty<string>(), secret: EditorSplitSecret(provider, req));
            }
            catch (InvalidOperationException ex)
            {
                PipeLog.Warn("Api", $"POST /api/editor/remove-split 被拒 screen={screenId}: {ex.Message}");
                return Json(400, new { error = ex.Message });
            }
            catch (Exception ex)
            {
                PipeLog.Error("Api", $"POST /api/editor/remove-split 提交失败: {ex.Message}");
                return Json(500, new { error = $"提交失败: {ex.Message}" });
            }

            var (rec, waitErr) = await WaitEditorTaskAsync(taskId, ct);
            if (waitErr != null) return waitErr;

            var images = rec!.ResultVariantIds;
            if (images.Length < 2)
                return Json(500, new { error = $"移除+拆图二合一期望获得 2 张产物（背景与抠图），实际仅返回 {images.Length} 张", taskId });

            var bgVariantId = images[0];
            var cutoutVariantId = images[1];
            var (bgW, bgH) = MeasureVariantDims(bgVariantId.ToString());
            var (cutW, cutH) = MeasureVariantDims(cutoutVariantId.ToString());

            // 裁剪矩形优先取任务记录（工作流解析结果），其次是请求体带来的 bbox，最后回落到抠图尺寸。
            var bodyBbox = BboxOf(body);
            var cropX = rec.CropX ?? bodyBbox?.X ?? 0;
            var cropY = rec.CropY ?? bodyBbox?.Y ?? 0;
            var cropW = rec.CropW ?? bodyBbox?.W ?? cutW;
            var cropH = rec.CropH ?? bodyBbox?.H ?? cutH;

            PipeLog.Info("Api",
                $"POST /api/editor/remove-split 完成 screen={screenId} task={taskId} " +
                $"bg={bgVariantId}({bgW}x{bgH}) cutout={cutoutVariantId}({cutW}x{cutH}) crop=({cropX},{cropY},{cropW}x{cropH})");
            return Json(200, new
            {
                ok = true,
                taskId,
                backgroundVariantId = bgVariantId.ToString(),
                cutoutVariantId = cutoutVariantId.ToString(),
                width = bgW,
                height = bgH,
                cutoutWidth = cutW,
                cutoutHeight = cutH,
                bbox = new { x = cropX, y = cropY, w = cropW, h = cropH },
            });
        });
    }

    // ─────────────────────────── 共用入口（§18：一条动作一套实现） ───────────────────────────

    /// <summary>
    /// 编辑器路由的身份键解析：query 的 screenId 优先，body 兜底；缺 = 400，不存在/非本账号 = 404。
    /// ui-split 没有 projectId/canvasId 维度——screenId 就是唯一寻址身份，不做任何兼容垫片。
    /// </summary>
    (string? ScreenId, ApiResponse? Error) RequireEditorScreen(ApiRequest req, string? bodyScreenId)
    {
        var screenId = HttpServer.QueryParam(req.Query, "screenId");
        if (string.IsNullOrEmpty(screenId)) screenId = bodyScreenId ?? "";
        if (string.IsNullOrWhiteSpace(screenId))
            return (null, JsonError(400, "screenId required（编辑器 AI 任务按界面寻址）"));
        // 存在性守卫（§18 唯一判定）：查无此界面 = 404。
        var ownerErr = RequireScreen(screenId);
        if (ownerErr != null) return (null, ownerErr);
        return (screenId, null);
    }

    /// <summary>
    /// 编辑器请求里的图 / 蒙版输入（inpaint、outpaint、remove-split 共用，容忍顺序必须一致）：
    /// base64 优先（前端涂完蒙版直接传画布 dataURL），其次变体引用（裸 variantId 或 /api/gen?id=… 直链）。
    /// 其它引用形态（本机路径、res://、draft-blob:）明确拒绝——ui-split 的资产只有变体一种身份，
    /// 静默当空会让下游报一个跟真实原因无关的错。
    /// </summary>
    (byte[]? Bytes, string? Error) ReadEditorImageInput(
        string? primaryBase64, string? fallbackBase64,
        string? primaryRef, string? fallbackRef, string label)
    {
        var b64 = !string.IsNullOrWhiteSpace(primaryBase64) ? primaryBase64 : fallbackBase64;
        if (!string.IsNullOrWhiteSpace(b64))
        {
            try
            {
                var raw = b64.Trim();
                var comma = raw.IndexOf(',');
                if (comma >= 0) raw = raw[(comma + 1)..];
                return (Convert.FromBase64String(raw), null);
            }
            catch (Exception ex)
            {
                return (null, $"{label}Base64 解码失败: {ex.Message}");
            }
        }
        var reference = !string.IsNullOrWhiteSpace(primaryRef) ? primaryRef : fallbackRef;
        if (string.IsNullOrWhiteSpace(reference)) return (null, null);
        var variantId = VariantRefResolver.VariantIdOfRef(reference);
        if (variantId == null)
            return (null, $"{label}引用无法解析: '{reference}'（需为变体 id 或 /api/gen?id=… 直链）");
        try
        {
            var bytes = Assets.Load(VariantId.Parse(variantId));
            return bytes == null ? (null, $"{label}变体不存在或不可读: '{variantId}'") : (bytes, null);
        }
        catch (Exception ex)
        {
            return (null, $"{label}变体 id 非法: '{variantId}'（{ex.Message}）");
        }
    }

    /// <summary>量一个已落盘变体的像素尺寸（只读文件头，不解整张）。取不到返回 (0,0)。</summary>
    (int W, int H) MeasureVariantDims(string variantId)
    {
        try
        {
            var bytes = Assets.Load(VariantId.Parse(variantId));
            return bytes != null && ImageDims.TryRead(bytes) is { } d ? (d.W, d.H) : (0, 0);
        }
        catch (FormatException)
        {
            return (0, 0);
        }
    }

    /// <summary>拆图链角色的提交凭据（单源 = <see cref="UiSplitService.SecretFor"/>）：bundle env（.env），免鉴权 provider = null。</summary>
    ProviderSecret? EditorSplitSecret(Provider provider, ApiRequest req)
        => UiSplitService.SecretFor(provider, Config);

    /// <summary>
    /// 「提交 → 等终态」的共用收尾：超时如实回「还在跑」并带 taskId（不取消任务），失败如实回原因。
    /// 成功返回记录，由调用方按各自产物契约取值。
    /// <paramref name="extraTimeoutFields"/> = 超时回执要额外带的字段（如扩图的 pads），其余字段三条路由完全一致。
    /// </summary>
    async Task<(SpritePipeline.Core.Tasks.GenerateRecord? Record, ApiResponse? Error)> WaitEditorTaskAsync(
        string taskId, CancellationToken ct, Dictionary<string, object?>? extraTimeoutFields = null)
    {
        var done = await Tasks.WaitForCompletionAsync(taskId, EditorTaskTimeout, ct);
        if (done?.Record == null)
        {
            var timeout = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["error"] = "任务等待超时，仍在后台运行",
                ["taskId"] = taskId,
                ["running"] = true,
            };
            if (extraTimeoutFields != null)
                foreach (var kv in extraTimeoutFields) timeout[kv.Key] = kv.Value;
            return (null, Json(504, timeout));
        }
        if (done.Status != GenTaskStatus.Done)
        {
            var msg = string.IsNullOrEmpty(done.Record.Error)
                ? $"任务{done.Status.ToString().ToLowerInvariant()}"
                : done.Record.Error;
            return (null, Json(500, new { error = msg, taskId }));
        }
        return (done.Record, null);
    }

    /// <summary>四边外扩像素的响应形态（前端 OutpaintPads 契约：left/right/top/bottom）。</summary>
    static object PadsView(OutpaintPads p) => new { left = p.Left, right = p.Right, top = p.Top, bottom = p.Bottom };

    /// <summary>文字框（画布像素）：x/y 必填，w/h 为 null = 按墨迹尺寸（框即字）。缺 box = null（调用方报 400）。</summary>
    static TextRender.TextFrame? TextFrameOf(JsonElement body)
    {
        if (!body.TryGetProperty("box", out var box) || box.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (box.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("文字框 box 必须是对象 {x, y, w?, h?}");
        var x = NumOf(box, "x") ?? throw new InvalidOperationException("文字框 box 缺 x");
        var y = NumOf(box, "y") ?? throw new InvalidOperationException("文字框 box 缺 y");
        return new TextRender.TextFrame(x, y, NumOf(box, "w"), NumOf(box, "h"));
    }

    /// <summary>可选 bbox {x,y,w,h}（remove-split 的裁剪框兜底来源）；缺失 = null。</summary>
    static (int X, int Y, int W, int H)? BboxOf(JsonElement body)
    {
        if (!body.TryGetProperty("bbox", out var bbox) || bbox.ValueKind != JsonValueKind.Object) return null;
        return ((int)Math.Round(NumOf(bbox, "x") ?? 0), (int)Math.Round(NumOf(bbox, "y") ?? 0),
                (int)Math.Round(NumOf(bbox, "w") ?? 0), (int)Math.Round(NumOf(bbox, "h") ?? 0));
    }

    /// <summary>布尔字段：只认 JSON true/false；缺省/null = null（调用方决定默认值）。</summary>
    static bool? BoolOf(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    /// <summary>嵌套 JSON 对象字段（智能图层的 smartParams 原样带）；缺失/null/非对象 = null。</summary>
    static JsonNode? ObjectOf(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(v.GetRawText())
            : null;
}
