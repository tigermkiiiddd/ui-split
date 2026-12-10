using System;
using System.Collections.Generic;
using System.Linq;
using SpritePipeline.Core.Canvases;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Providers;
using SpritePipeline.Core.Store;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 从零出图（agent 侧）：改画布尺寸 + 写/增量修 MOSS 结构化版面 + 按版面生成一屏 UI 图。
///
/// 归属口径（与「有图之后」的拆层链分开）：
/// - 这一支只负责把 <b>结构化版面（<see cref="MossLayoutDoc"/>）</b>变成一张图。版面存在 <c>screens.layout_json</c>；
/// - 图落地后由 <see cref="LandGeneratedVersion"/> 落成该 screen 的一个版本，之后走既有拆层链（ui_split_start 起）；
/// - 生成**不轮询**：提交即返回 taskId，终态由 <see cref="UiSplitTaskSettledNotifier"/> 联动落地（与拆层任务同一套终态机制）。
///
/// 单一形状（§2/§20）：版面只有强类型 <see cref="MossLayoutDoc"/> 一种形状（经 <see cref="ScreenLayout"/> 唯一读写）；
/// 生图簿记（任务号/产物/提交原文）另存 screens.gen_* 列。
/// 复用（§18 同一业务动作只有一套实现）：
/// - 画布尺寸的像素搬运 = <see cref="CanvasResize"/>；
/// - MOSS layout 的机械翻译 = <see cref="MossLayoutTranslator.ToModelJson"/>（提供方提交时单点调，不再把草稿 JSON 塞进 Prompt）；
/// - 生图提交 = <see cref="Tasks.TaskRegistry.SubmitImageTaskWithRole"/>（与 /api/screen/generate 同一条通道）。
/// </summary>
public sealed partial class UiSplitService
{
    const string GenerateModule = "UiSplitGenerate";
    /// <summary>画布尺寸改在草稿里时那一步的标签（编辑器里可撤销）。</summary>
    public const string ResizeCanvasStepLabel = "改画布尺寸";
    /// <summary>从零出图任务的角色标签（任务记录上的 role；终态落地只认生图簿记里的 taskId，不按角色分流）。</summary>
    public const string GenerateRole = "ui_generate";

    // ─────────────────────────── 画布尺寸 ───────────────────────────

    /// <summary>
    /// 改画布尺寸的结果。Scope = draft（改的是当前版本草稿，编辑器里可见、可撤销）/ layout（还没有图，只记生图意图）。
    /// </summary>
    public sealed record CanvasSizeResult(int Width, int Height, int Dx, int Dy, string Scope, string? VersionKey);

    /// <summary>
    /// 把 screen 的画布改成指定尺寸。宽高必须是 16 的整数倍（<see cref="CanvasResize.RequireMultiple16"/>：非法即拒、不取整）。
    /// - screen 有当前版本 → 改**那一版草稿**的画布（记一步草稿操作，人在编辑器里看得到、能撤销；收工时随版本落盘）；
    /// - 还没有任何版本（从零出图）→ 尺寸写进生图意图（<see cref="MossLayoutDoc"/> 的 width/height），生成落地后随之成为新版本的画布尺寸。
    /// </summary>
    public CanvasSizeResult ResizeCanvas(string screenId, int width, int height, string? anchorName, string actor)
    {
        CanvasResize.RequireMultiple16("width", width, "height", height);
        var anchor = CanvasResize.Anchor.Parse(anchorName)
            ?? throw new InvalidOperationException(
                "anchor 只能是 center（缺省）| top-left | top | top-right | left | right | bottom-left | bottom | bottom-right，" +
                $"收到 '{anchorName}'");
        if (width > CanvasResize.MaxCanvasSide || height > CanvasResize.MaxCanvasSide)
            throw new InvalidOperationException(
                $"画布单边上限 {CanvasResize.MaxCanvasSide}px，收到 {width}x{height}");

        var screen = _store.GetScreen(screenId)
            ?? throw new InvalidOperationException($"screen 不存在: '{screenId}'{ScreenNotFoundHint}");

        if (string.IsNullOrEmpty(screen.CurrentVersionId))
        {
            // 还没有图：画布尺寸属于「生图意图」。缩小画布不许裁掉已有元素（rect 必须落在新画布内）。
            var doc = ScreenLayout.Read(screen.LayoutJson);
            for (var i = 0; i < doc.Items.Count; i++)
            {
                var it = doc.Items[i];
                if (it.Rect.X < 0 || it.Rect.Y < 0 || it.Rect.Right > width || it.Rect.Bottom > height)
                    throw new InvalidOperationException(
                        $"改画布到 {width}x{height} 会裁掉 items[{i}]（id={it.Id}）「{it.Caption}」：rect ({it.Rect.X},{it.Rect.Y}) {it.Rect.W}x{it.Rect.H} 超出新画布。" +
                        "先把它挪回画布内，或选不小于它的尺寸");
            }
            doc = ScreenLayout.SetCanvas(doc, width, height);
            SaveScreenLayout(screenId, doc);
            PipeLog.Info(GenerateModule, $"canvas {width}x{height} (layout) screen={screenId} actor={actor}");
            return new CanvasSizeResult(width, height, 0, 0, "layout", null);
        }

        var key = new LayerDraftKey(screenId, screen.CurrentVersionId);
        _drafts.Open(key);
        var dx = 0;
        var dy = 0;
        RecordStepOn(key, screenId, actor, ResizeCanvasStepLabel, doc =>
        {
            var (resized, mx, my) = CanvasResize.Resize(doc, width, height, anchor);
            dx = mx;
            dy = my;
            return resized;
        });
        PipeLog.Info(GenerateModule,
            $"canvas {width}x{height} (draft) screen={screenId} version={screen.CurrentVersionId} " +
            $"anchor={anchorName ?? "center"} offset={dx},{dy} actor={actor}");
        return new CanvasSizeResult(width, height, dx, dy, "draft", key.VersionKey);
    }

    // ─────────────────────────── 版面读写与增量修 ───────────────────────────

    /// <summary>生图提交结果。TaskId 即停手：不轮询，完成后由终态联动落成版本。</summary>
    public sealed record GenerateSubmission(
        string TaskId, string ProviderId, string ModelId, int CanvasW, int CanvasH, int ItemCount);

    /// <summary>写版面结果：画布尺寸、条目数、规范化后的条目清单（含自动分配的稳定 id 与 rect），以及经 MOSS 机械翻译后的提示词字符数与超限提醒（超限不拒收、不截断，仅提醒）。</summary>
    public sealed record WriteLayoutResult(
        int CanvasW,
        int CanvasH,
        int ItemCount,
        IReadOnlyList<MossLayoutItem> Items,
        int CompiledChars,
        int PromptCharLimit,
        string? Warning);

    /// <summary>增量修版面结果：含变更前后坐标摘要（<see cref="Patch"/>）与 MOSS 翻译字符数/超限提醒。</summary>
    public sealed record PatchLayoutResult(
        LayoutPatchResult Patch,
        int CanvasW,
        int CanvasH,
        int ItemCount,
        int CompiledChars,
        int PromptCharLimit,
        string? Warning);

    /// <summary>
    /// 全量写版面（唯一全量写入口）：接收强类型 <see cref="MossLayoutDoc"/>，规范化并硬校验后落库 + 播 screens 事件。
    /// 按提交 MOSS 同一条翻译口径（<see cref="MossLayoutTranslator.ToModelJson"/>）测算编译后字符数：
    /// 超过 <see cref="ModelScopeImageTaskProvider.MossPromptCharLimit"/>（4000）不失败、不截断，只返回提醒。
    /// 与生图完全解耦：这里不提交任何任务。
    /// </summary>
    public WriteLayoutResult WriteLayout(string screenId, MossLayoutDoc doc, string actor)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (_store.GetScreen(screenId) == null)
            throw new InvalidOperationException($"screen 不存在: '{screenId}'{ScreenNotFoundHint}");

        var normalized = MossLayoutDoc.NormalizeAndValidate(doc);
        ValidateLayout(normalized);
        SaveScreenLayout(screenId, normalized);

        var (compiledChars, limit, warning) = MeasureCompiledPrompt(normalized, screenId, actor);
        PipeLog.Info(GenerateModule,
            $"layout screen={screenId} canvas={normalized.Width}x{normalized.Height} items={normalized.Items.Count} compiledChars={compiledChars} actor={actor}");
        return new WriteLayoutResult(normalized.Width, normalized.Height, normalized.Items.Count, normalized.Items, compiledChars, limit, warning);
    }

    /// <summary>
    /// 增量修版面（支持 add / update / move / remove / reorder / canvas / summary / style / vertical / characters）：
    /// 读当前 <see cref="MossLayoutDoc"/> → <see cref="MossLayoutDoc.ApplyPatch"/>（内调 <see cref="BoxTransformOps.Apply"/>）
    /// → 硬校验并落库 → 用 <see cref="MossLayoutTranslator.ToModelJson"/> 测算字符数与 4000 字符提醒 → 返回含变更前后坐标摘要的结构化结果。
    /// </summary>
    public PatchLayoutResult PatchLayout(string screenId, LayoutPatchOps ops, string actor)
    {
        ArgumentNullException.ThrowIfNull(ops);
        var screen = _store.GetScreen(screenId)
            ?? throw new InvalidOperationException($"screen 不存在: '{screenId}'{ScreenNotFoundHint}");

        var current = ScreenLayout.Read(screen.LayoutJson);
        var patch = MossLayoutDoc.ApplyPatch(current, ops);
        ValidateLayout(patch.Doc);
        SaveScreenLayout(screenId, patch.Doc);

        var (compiledChars, limit, warning) = MeasureCompiledPrompt(patch.Doc, screenId, actor);
        PipeLog.Info(GenerateModule,
            $"patchLayout screen={screenId} canvas={patch.Doc.Width}x{patch.Doc.Height} items={patch.Doc.Items.Count} " +
            $"compiledChars={compiledChars} actor={actor} summary={patch.SummaryText}");
        return new PatchLayoutResult(
            patch,
            patch.Doc.Width,
            patch.Doc.Height,
            patch.Doc.Items.Count,
            compiledChars,
            limit,
            warning);
    }

    (int CompiledChars, int PromptCharLimit, string? Warning) MeasureCompiledPrompt(
        MossLayoutDoc doc, string screenId, string actor)
    {
        // 按提交给 MOSS 同一条机械翻译口径测字符数（只用于提醒，不改写落库原文、超限不拒收）。
        var compiled = MossLayoutTranslator.ToModelJson(
            doc,
            MossLayoutPresetCatalog.Get(_fontRoot ?? ""),
            doc.Width,
            doc.Height);
        const int limit = MossLayoutTranslator.MossPromptCharLimit;
        var compiledChars = compiled.Length;
        string? warning = null;
        if (compiledChars > limit)
        {
            warning = $"MOSS 编译后提示词共 {compiledChars} 字符，超过建议上限 {limit} 字符（超出 {compiledChars - limit} 字符）。" +
                      "版面已正常保存（不会失败、不会截断），但出图时可能被厂商截断或拒收——建议精简冗余描述后重写，或先告知用户再决定是否直接出图。";
            PipeLog.Warn(GenerateModule,
                $"layout prompt over limit screen={screenId} compiledChars={compiledChars} limit={limit} actor={actor}");
        }
        return (compiledChars, limit, warning);
    }

    /// <summary>
    /// 版面硬校验（写版面、增量修版面与提交生图共用，唯一判据）：
    /// 画布 width/height 必须是 16 的倍数且 &gt;0；summary.caption 非空；items 至少一条；
    /// 每条经过 <see cref="MossLayoutDoc.NormalizeAndValidate"/> 校验（唯一 id、合法 label、text 类带非空 text、rect 宽高 ≥1），
    /// 且每条 caption 非空、rect 完整落在画布内（左上原点）。
    /// 不做静默修正——不合法直接拒绝并说明差在哪。
    /// </summary>
    public static void ValidateLayout(MossLayoutDoc doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var normalized = MossLayoutDoc.NormalizeAndValidate(doc);
        if (normalized.Width <= 0 || normalized.Height <= 0)
            throw new InvalidOperationException("画布尺寸还没定：版面的 width/height 必须给（16 的倍数）");
        CanvasResize.RequireMultiple16("画布宽", normalized.Width, "画布高", normalized.Height);
        if (string.IsNullOrWhiteSpace(normalized.Summary.Caption))
            throw new InvalidOperationException("summary.caption 为空：整张图的连贯描述必填（写这张界面整体是什么、什么风格，生图靠它定整体画面）");
        if (normalized.Items.Count == 0)
            throw new InvalidOperationException("版面是空的：items 至少要有一条（label + caption + rect）");
        for (var i = 0; i < normalized.Items.Count; i++)
        {
            var item = normalized.Items[i];
            var name = $"items[{i}]";
            if (string.IsNullOrWhiteSpace(item.Caption))
                throw new InvalidOperationException($"{name} 的 caption 为空：写这一块长什么样（生图靠它知道该画成什么）");
            if (item.Label == "text" && string.IsNullOrEmpty(item.Text))
                throw new InvalidOperationException($"{name} 是 text 类，必须带非空 text（要渲染的逐字原文）");
            var r = item.Rect;
            if (r.X < 0 || r.Y < 0 || r.W < 1 || r.H < 1)
                throw new InvalidOperationException(
                    $"{name} 的 rect 非法（x={r.X}, y={r.Y}, w={r.W}, h={r.H}）：宽高必须 ≥1，坐标不能为负");
            if (r.Right > normalized.Width || r.Bottom > normalized.Height)
                throw new InvalidOperationException(
                    $"{name} 的 rect 超出画布：({r.X},{r.Y}) {r.W}x{r.H}，右下角到 ({r.Right},{r.Bottom})，" +
                    $"画布只有 {normalized.Width}x{normalized.Height}。先用 ui_split_canvas_size 把画布调到容得下全部元素（16 的倍数），或修正 rect（左上原点）");
        }
    }

    // ─────────────────────────── 生图 ───────────────────────────

    /// <summary>
    /// 按界面上当前的版面生成一屏 UI 图：读 screen 已存的 <see cref="MossLayoutDoc"/> → 校验 → 传 <c>Layout = doc</c> 提交图模型，返回 taskId。
    /// **只读版面、不写版面**：版面只由 <see cref="WriteLayout"/> / <see cref="PatchLayout"/> 写；没有版面直接拒绝。
    /// **rect 超出画布边界直接拒绝**（框在画布外 = 坐标参照系错了）。
    /// </summary>
    public GenerateSubmission Generate(string screenId, string? providerId, string? modelId, int? seed, int? count,
        string actor)
    {
        var screen = _store.GetScreen(screenId)
            ?? throw new InvalidOperationException($"screen 不存在: '{screenId}'{ScreenNotFoundHint}");
        if (_tasks == null || _providerConfig == null || _assets == null)
            throw new InvalidOperationException("任务通道未装配，无法提交生图任务" + DeployIssue);

        var doc = ScreenLayout.Read(screen.LayoutJson);
        if (doc.Items.Count == 0)
            throw new InvalidOperationException("界面上还没有版面：先用 ui_split_layout 把框写到画布上（用户确认后再出图）");
        if (doc.Width <= 0 || doc.Height <= 0)
            throw new InvalidOperationException("画布尺寸还没定：先用 ui_split_canvas_size 或 ui_split_layout 设画布（16 的倍数）");
        ValidateLayout(doc);

        var (provider, model, resolveErr) = _providerConfig.ResolveForRole(providerId, modelId, GenerateRole, "image", "按版面出图");
        if (provider == null || model == null)
            throw new InvalidOperationException(resolveErr ?? "没有可用的 image 模型");

        // 留档快照 = 落库结构化版面原文；提交请求走强类型 Layout = doc（MOSS Provider 单点翻译，不再塞草稿 JSON 进 Prompt）。
        var layoutJson = ScreenLayout.Serialize(doc);
        var n = Math.Max(1, count ?? 1);
        var request = new ImageTaskRequest
        {
            Prompt = doc.Summary.Caption ?? "",
            Layout = doc,
            Refs = Array.Empty<byte[]>(),
            Model = model.Id,
            // 画幅比例与显式像素尺寸都按画布给：出图尺寸与 rect 的参照系必须是同一张画布。
            Aspect = AspectOf(doc.Width, doc.Height),
            Width = doc.Width,
            Height = doc.Height,
            NumImages = n > 1 ? n : null,
            Seed = seed,
        };
        // 凭据：bundle env（.env，运营者自己的 key；本地版无访客凭据层，见 SecretFor）。
        var secret = SecretFor(provider, _providerConfig);
        var taskId = _tasks.SubmitImageTaskWithRole(provider, model, GenerateRole, request, screenId, screenId,
            Array.Empty<string>(), nodeParameters: null, secret: secret);

        // 提交成功后才记簿记（等着落地的任务号、提交原文留档）。版面本身不动。
        var gen = _store.GetScreenGenerateState(screenId) ?? ScreenGenerateState.None;
        _store.SetScreenGenerateState(screenId, gen with { TaskId = taskId, SubmittedJson = layoutJson });

        PipeLog.Info(GenerateModule,
            $"generate screen={screenId} task={taskId} model={provider.ProviderId}/{model.Id} " +
            $"canvas={doc.Width}x{doc.Height} items={doc.Items.Count} actor={actor}");
        return new GenerateSubmission(taskId, provider.ProviderId, model.Id, doc.Width, doc.Height, doc.Items.Count);
    }

    /// <summary>宽高 → 最简画幅比（提示词侧说明用；出图尺寸以显式 Width/Height 为准）。</summary>
    internal static string AspectOf(int w, int h)
    {
        static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);
        var g = Gcd(w, h);
        return g <= 0 ? "1:1" : $"{w / g}:{h / g}";
    }

    /// <summary>
    /// 生成任务终态落地（由 <see cref="UiSplitTaskSettledNotifier"/> 调）：把成功的生图结果落成该 screen 的一个新版本，
    /// 之后 ui_split_start 就能在这一版上开工。只认生图簿记里记着的那个 taskId（不是本次提交的任务一律不管）。
    /// 返回落下的版本键；不是生图任务 / 未成功 / 已落地 = null。
    /// </summary>
    public string? LandGeneratedVersion(string screenId, string taskId)
    {
        var screen = _store.GetScreen(screenId);
        if (screen == null) return null;
        var gen = _store.GetScreenGenerateState(screenId) ?? ScreenGenerateState.None;
        if (!string.Equals(gen.TaskId, taskId, StringComparison.Ordinal)) return null;
        var rec = _tasks?.Get(taskId)?.Record;
        if (rec == null) return null;
        if (!string.Equals(rec.Status, "done", StringComparison.Ordinal)) return null;
        if (rec.ResultVariantIds.Length == 0) return null;
        var variantId = rec.ResultVariantIds[0].ToString();

        // 已落地过（同一任务重放）：版本表里已有这个代表图就不再新增一行。
        if (_store.ListVersions(screenId).Any(v => string.Equals(v.VariantId, variantId, StringComparison.Ordinal)))
            return null;

        var bytes = LoadVariantOrThrow(variantId, "生成结果");
        var dims = ReadDims(bytes);
        var now = DateTime.UtcNow.ToString("o");
        var versionKey = "v" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..6];
        // LayerDoc 留空：草稿 open 时按代表图种出单层「底图」，画布尺寸取版本行的 Width/Height（尺寸口径唯一）。
        _store.SaveVersion(new Store.VersionRow(screenId, versionKey, variantId, LayerDoc: null, dims.W, dims.H, now));
        if (!_store.SetCurrentVersion(screenId, versionKey, now))
            throw new InvalidOperationException($"生成结果落地失败：写版本指针失败 screen={screenId}");

        // 落地只写版本，不动 layout_json（版面是用户意图，§20）。
        _store.SetScreenGenerateState(screenId, gen with
        {
            TaskId = null,
            VariantId = variantId,
            VersionKey = versionKey,
        });
        // 播 screens 事件：前端据此重取界面、装进新版本（不播则画布永远看不到生成结果）。
        _events?.Publish("screens", null, screenId);

        PipeLog.Info(GenerateModule,
            $"generate landed screen={screenId} task={taskId} version={versionKey} variant={variantId} size={dims.W}x{dims.H}");
        return versionKey;
    }

    /// <summary>
    /// 版面 JSON 写库（唯一写口）：落库 + 播 screens 事件（前端舞台与 MOSS JSON 面板按事件回源）。
    /// </summary>
    void SaveScreenLayout(string screenId, MossLayoutDoc doc)
    {
        if (!_store.SetScreenLayout(screenId, ScreenLayout.Serialize(doc), DateTime.UtcNow.ToString("o")))
            throw new InvalidOperationException($"写生图版面失败（screen 不存在）: '{screenId}'{ScreenNotFoundHint}");
        _events?.Publish("screens", null, screenId);
    }
}
