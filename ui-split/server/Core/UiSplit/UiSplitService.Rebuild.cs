using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Providers;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 智能重建（用户定稿 2026-11-16，口径见 docs/devlog/2026-11-16-uisplit-recut-smart-rebuild.md）。
/// 重抠已采用元素 x、且它上方压着已采用元素（移除链）时：先按链顺序逐个移除（移除结果只进重建画面、不进待审、不改底图），
/// 得到重建画面，再对 x 提交一次抠图（输入 = 重建画面）。推进由任务终态回调驱动（<see cref="UiSplitTaskSettledNotifier"/> → <see cref="AdvanceRebuild"/>），不轮询。
/// 移除链非空时 x 必须单独提交，且调用方要给出链上每个元素的移除提示词（空 = 纯移除）。
/// </summary>
public sealed partial class UiSplitService
{
    /// <summary>元素是否为「重抠已采用元素」（采用记录带非空贴回范围）。</summary>
    static bool IsRecutElement(UiSplitElement e) => e.Accepted is { Rect: { W: > 0, H: > 0 } };

    /// <summary>
    /// 校验 Extract 的 rebuildRemovals（唯一判定）。返回本次要智能重建的移除链（空 = 普通抠图/重抠）。
    /// 未显式传入 rebuildRemovals（null 或空）：直接放行普通抠图/重抠，绝不因上方存在已采纳元素而强制走智能重建链。
    /// 显式传入非空 rebuildRemovals：必须存在可重建链、必须单独提交、元素集合必须与链完全一致（不缺、不多、不重复）。
    /// </summary>
    IReadOnlyList<UiSplitElement> ValidateRebuildRemovals(UiSplitJob job, IReadOnlyList<UiSplitElement> elements,
        int itemCount, IReadOnlyList<RebuildRemoval>? removals)
    {
        if (removals == null || removals.Count == 0)
            return Array.Empty<UiSplitElement>();

        var withChain = elements
            .Where(e => e.State == UiSplitJob.StateDone && IsRecutElement(e))
            .Select(e => (Element: e, Chain: RebuildChain(job, e)))
            .Where(p => p.Chain.Count > 0)
            .ToList();
        if (withChain.Count == 0)
            throw new InvalidOperationException(
                "rebuildRemovals 只用于智能重建（重抠已采用元素、且它上方压着已采用元素）；这次没有移除链，不要传它。");

        var (x, chain) = withChain[0];
        if (withChain.Count != 1 || itemCount != 1)
            throw new InvalidOperationException(
                $"智能重建必须单独提交：{x.Id}（{x.Name}）要智能重建，这次调用不能同时抠其它元素，请一个一个提交。");

        var expected = chain.Select(k => k.Id).ToHashSet(StringComparer.Ordinal);
        var given = removals.Select(r => r.ElementId).ToList();
        var matches = given.Count == expected.Count
                      && given.Distinct(StringComparer.Ordinal).Count() == given.Count
                      && expected.SetEquals(given);
        if (!matches)
        {
            var need = string.Join("、", chain.Select(k => $"{k.Id}（{k.Name}，z={k.Z}）"));
            var got = string.Join("、", given);
            throw new InvalidOperationException(
                $"这次重抠 {x.Id}（{x.Name}）是智能重建，需先按从上往下移除：{need}。" +
                $"请在同一次调用里用 rebuildRemovals 给出每个的移除提示词（可空=纯移除）；当前给出：{got}。");
        }
        return chain;
    }

    /// <summary>
    /// 智能重建的只读计划（HTTP/面板用）：重抠已采用元素 x 时，它上方压着的已采用元素（移除链，按执行顺序）；没有 = 空。
    /// </summary>
    public IReadOnlyList<UiSplitElement> RebuildPlan(UiSplitSnapshot snap, string elementId)
    {
        var x = snap.Job.Elements.FirstOrDefault(e => e.Id == elementId)
            ?? throw new InvalidOperationException($"元素不存在: {elementId}。{ElementsHint(snap.Job)}");
        if (x.State != UiSplitJob.StateDone || !IsRecutElement(x)) return Array.Empty<UiSplitElement>();
        return RebuildChain(snap.Job, x);
    }

    /// <summary>元素的智能重建视图（最近一条，面板用）；没有 = null。</summary>
    public object? RebuildViewOf(UiSplitJob job, UiSplitElement e)
    {
        var r = job.Rebuilds.LastOrDefault(x => x.ElementId == e.Id);
        if (r == null) return null;
        return new
        {
            id = r.Id,
            status = r.Status,
            error = r.Error,
            taskId = r.TaskId,
            steps = r.Steps.Select(s => new
            {
                elementId = s.ElementId,
                name = job.Elements.FirstOrDefault(x => x.Id == s.ElementId)?.Name ?? "",
                status = s.Status,
            }).ToList(),
        };
    }

    /// <summary>
    /// 发起智能重建：生成重建画面（素材取开工原图，见 <see cref="SmartRebuildInput"/>），登记作业记录，提交移除链第一步。
    /// 返回的 ExtractSubmission 带 RebuildId；x 的抠图要等整条链完成后由 <see cref="AdvanceRebuild"/> 提交。
    /// </summary>
    IReadOnlyList<ExtractSubmission> StartRebuild(UiSplitSnapshot snap, UiSplitElement x,
        ExtractItem item, IReadOnlyList<UiSplitElement> chain, IReadOnlyList<RebuildRemoval> removals,
        int growPx, double? removeCropExpand, double? cutoutCropExpand, string actor)
    {
        var job = snap.Job;
        if (_tasks == null || _providerConfig == null)
            throw new InvalidOperationException("任务通道未装配，无法智能重建" + DeployIssue);
        var (edProvider, edModel, edErr) = _providerConfig.ResolveForTask(EditorInpaintRole);
        if (edProvider == null || edModel == null)
            throw new InvalidOperationException(edErr ?? $"任务角色 '{EditorInpaintRole}' 未解析出模型");

        var byId = removals.ToDictionary(r => r.ElementId, StringComparer.Ordinal);
        var steps = new List<UiSplitRebuildStep>();
        foreach (var k in chain)
        {
            var prompt = string.IsNullOrWhiteSpace(byId[k.Id].RemovePrompt) ? null : byId[k.Id].RemovePrompt;
            if (prompt == null && !edModel.Capabilities.PromptOptional)
                throw new InvalidOperationException(
                    $"移除 {k.Id}（{k.Name}）需要移除提示词：当前移除模型不支持空提示词，请给出移除提示词。");
            steps.Add(new UiSplitRebuildStep { ElementId = k.Id, RemovePrompt = prompt, Status = "pending" });
        }

        var bgBytes = LoadVariantOrThrow(CurrentBackground(job), "底图");
        var canvasBytes = SmartRebuildInput(job, x, bgBytes, chain);
        var canvasVariant = SaveJobVariant(job, "uirb", canvasBytes).ToString();
        var rebuild = new UiSplitRebuild
        {
            Id = "rb_" + Guid.NewGuid().ToString("N")[..8],
            ElementId = x.Id,
            CutoutPrompt = item.Prompt ?? throw new InvalidOperationException($"元素 {x.Id} 缺抠图提示词"),
            RemovePrompt = item.RemovePrompt,
            RemoveCropExpand = removeCropExpand,
            CutoutCropExpand = cutoutCropExpand,
            MaskGrowPx = growPx,
            CanvasVariantId = canvasVariant,
            Steps = steps,
            Status = UiSplitRebuild.StatusRunning,
            At = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        };

        var firstTaskId = SubmitRebuildStep(job, rebuild, 0, canvasBytes, canvasVariant, edProvider, edModel);
        steps[0].Status = "running";
        steps[0].TaskId = firstTaskId;
        steps[0].InputVariantId = canvasVariant;
        Mutate(job.ScreenId, job.JobId, m =>
        {
            m.Rebuilds.Add(rebuild);
            return true;
        }, actor, "rebuild", x.Id, $"智能重建 {x.Id}：移除链 {string.Join("、", chain.Select(k => k.Id))}，首步任务 {firstTaskId}");
        PipeLog.Info(Module, $"智能重建 {job.JobId} {rebuild.Id}: 发起 {x.Id}（{x.Name}），移除链 {string.Join("、", chain.Select(k => k.Id))}");

        return new[]
        {
            new ExtractSubmission(x.Id, firstTaskId, canvasVariant, null, rebuild.Id, chain.Select(k => k.Id).ToList()),
        };
    }

    /// <summary>
    /// 终态回调（任务属于某个智能重建的移除步时调用）：成功 → 把这一步的移除并入重建画面，再推进下一步或提交 x 的抠图；
    /// 失败/取消/记录丢失 → 作业记 failed，x 不提交。推进一律走 Mutate（CAS），与其它写入口同一套。
    /// </summary>
    public void AdvanceRebuild(string screenId, string jobId, string taskId)
    {
        var snap = FindById(screenId, jobId);
        if (snap == null) return;
        var rebuild = snap.Job.Rebuilds.FirstOrDefault(r =>
            r.Status == UiSplitRebuild.StatusRunning && r.Steps.Any(s => s.TaskId == taskId));
        if (rebuild == null) return;
        var index = rebuild.Steps.FindIndex(s => s.TaskId == taskId);
        try
        {
            AdvanceRebuildStep(screenId, snap.Job, rebuild, index);
        }
        catch (Exception ex)
        {
            PipeLog.Error(Module, $"智能重建 {rebuild.Id} 推进失败（步骤 {rebuild.Steps[index].ElementId}）: {ex.Message}", ex);
            FailRebuild(screenId, jobId, rebuild.Id, $"推进失败：{ex.Message}");
        }
    }

    void AdvanceRebuildStep(string screenId, UiSplitJob job, UiSplitRebuild rebuild, int index)
    {
        var step = rebuild.Steps[index];
        var rec = _tasks?.Get(step.TaskId ?? "")?.Record;
        if (rec == null)
        {
            FailRebuild(screenId, job.JobId, rebuild.Id, $"步骤 {step.ElementId} 的任务 {step.TaskId} 记录丢失");
            return;
        }
        if (rec.Status != "done")
        {
            FailRebuild(screenId, job.JobId, rebuild.Id,
                $"步骤 {step.ElementId} 的移除任务未成功（{rec.Status}{(string.IsNullOrEmpty(rec.Error) ? "" : "：" + rec.Error)}）");
            return;
        }
        if (rec.ResultVariantIds.Length == 0)
        {
            FailRebuild(screenId, job.JobId, rebuild.Id, $"步骤 {step.ElementId} 的移除任务完成但没有产物");
            return;
        }

        var canvasBytes = LoadVariantOrThrow(rebuild.CanvasVariantId, "智能重建画面");
        var inputBytes = LoadVariantOrThrow(
            step.InputVariantId ?? throw new InvalidOperationException($"智能重建步骤 {step.ElementId} 缺输入画面记录"),
            "智能重建步骤输入");
        var resultBytes = LoadVariantOrThrow(rec.ResultVariantIds[0].ToString(), "智能重建步骤结果");
        var element = job.Elements.First(e => e.Id == step.ElementId);
        var box = BoxOf(element.Bbox);
        // 与局部编辑采用同一规则（三方比较：画面仍等于这一步的输入才搬），走 GH_CropRestore 扩展+羽化口径避免框边硬切。
        var shape = PasteShape.Of(box, element.Shape == BboxMask.ShapeEllipse, CropRestoreOf(), rebuild.MaskGrowPx);
        var pasted = BackgroundPatch.PasteChanged(canvasBytes, inputBytes, resultBytes,
            shape.Shape.Inflate(shape.Reach), shape.Weight, threeWay: true);
        // 移除结果相对输入没改动 = 这一步没把元素移掉；带着它去抠下层只会抠出脏东西，如实失败（§20，不静默继续）。
        if (pasted.Changed == null)
        {
            FailRebuild(screenId, job.JobId, rebuild.Id,
                $"步骤 {step.ElementId}（{element.Name}）的移除结果相对输入没有改动，元素没被移掉；请调整移除提示词后重新发起");
            return;
        }
        var canvasVariant = SaveJobVariant(job, "uirb", pasted.Image).ToString();
        var canvasNow = pasted.Image;
        PipeLog.Info(Module,
            $"智能重建 {job.JobId} {rebuild.Id}: 步骤 {index + 1}/{rebuild.Steps.Count} {step.ElementId} 完成，画面已刷新");

        var next = index + 1;
        if (next < rebuild.Steps.Count)
        {
            var (edProvider, edModel, edErr) = _providerConfig!.ResolveForTask(EditorInpaintRole);
            if (edProvider == null || edModel == null)
                throw new InvalidOperationException(edErr ?? $"任务角色 '{EditorInpaintRole}' 未解析出模型");
            var nextTaskId = SubmitRebuildStep(job, rebuild, next, canvasNow, canvasVariant, edProvider, edModel);
            Mutate(screenId, job.JobId, m =>
            {
                var r = m.Rebuilds.FirstOrDefault(x => x.Id == rebuild.Id);
                if (r == null || r.Status != UiSplitRebuild.StatusRunning) return false;
                r.Steps[index].Status = "done";
                r.Steps[next].Status = "running";
                r.Steps[next].TaskId = nextTaskId;
                r.Steps[next].InputVariantId = canvasVariant;
                r.CanvasVariantId = canvasVariant;
                return true;
            }, "system", "rebuild-step", null, $"智能重建 {rebuild.Id}：{step.ElementId} 已移除，下一步 {rebuild.Steps[next].ElementId}（任务 {nextTaskId}）");
            return;
        }

        // 最后一步完成：对 x 提交抠图，输入 = 最终重建画面；登记 x 的尝试（与 extract 同口径）。
        var (provider, model, err) = _providerConfig!.ResolveForTask(RemoveSplitRole);
        if (provider == null || model == null)
            throw new InvalidOperationException(err ?? $"任务角色 '{RemoveSplitRole}' 未解析出模型");
        var x = job.Elements.First(e => e.Id == rebuild.ElementId);
        var xBox = BoxOf(x.Bbox);
        var request = BuildRemoveSplitRequest(job, x, xBox, rebuild.MaskGrowPx, rebuild.CutoutPrompt, rebuild.RemovePrompt,
            model, canvasNow, ReadDims(canvasNow), CropRestoreOf(), rebuild.RemoveCropExpand, rebuild.CutoutCropExpand);
        var cutoutTaskId = _tasks!.SubmitImageTaskWithRole(provider, model, RemoveSplitRole, request,
            job.ScreenId, job.ScreenId, new[] { canvasVariant },
            secret: SplitSecretFor(provider, job));
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        Mutate(screenId, job.JobId, m =>
        {
            var r = m.Rebuilds.FirstOrDefault(rb => rb.Id == rebuild.Id);
            if (r == null || r.Status != UiSplitRebuild.StatusRunning) return false;
            var e = m.Elements.First(el => el.Id == x.Id);
            e.Attempts.Add(new UiSplitAttempt
            {
                Seq = e.Attempts.Count + 1,
                Op = "extract",
                TaskId = cutoutTaskId,
                MaskGrowPx = rebuild.MaskGrowPx,
                FrameAtSubmit = BoxToBbox(xBox),
                ShapeAtSubmit = x.Shape,
                RemoveCropExpand = rebuild.RemoveCropExpand,
                CutoutCropExpand = rebuild.CutoutCropExpand,
                SourceVariantId = canvasVariant,
                At = now,
                Note = Trunc(rebuild.CutoutPrompt, 80),
            });
            r.Steps[index].Status = "done";
            r.CanvasVariantId = canvasVariant;
            r.TaskId = cutoutTaskId;
            r.Status = UiSplitRebuild.StatusSubmitted;
            return true;
        }, "system", "rebuild-cutout", x.Id, $"智能重建 {x.Id} 移除链完成，抠图任务 {cutoutTaskId}");
        PipeLog.Info(Module, $"智能重建 {job.JobId} {rebuild.Id}: 移除链完成，已提交 {x.Id} 的抠图 {cutoutTaskId}");
    }

    void FailRebuild(string screenId, string jobId, string rebuildId, string error)
    {
        PipeLog.Error(Module, $"智能重建 {rebuildId} 失败: {error}");
        Mutate(screenId, jobId, m =>
        {
            var r = m.Rebuilds.FirstOrDefault(x => x.Id == rebuildId);
            if (r == null || r.Status != UiSplitRebuild.StatusRunning) return false;
            r.Status = UiSplitRebuild.StatusFailed;
            r.Error = error;
            foreach (var s in r.Steps.Where(s => s.Status == "running")) s.Status = "failed";
            return true;
        }, "system", "rebuild-fail", null, error);
    }

    /// <summary>提交移除链上一步：一步 = 对该元素做一次编辑器移除（与局部编辑同一份请求构建），不登记为元素尝试、不进待审。</summary>
    string SubmitRebuildStep(UiSplitJob job, UiSplitRebuild rebuild, int index,
        byte[] canvasBytes, string canvasVariantId, Provider provider, ProviderModel model)
    {
        var step = rebuild.Steps[index];
        var element = job.Elements.First(e => e.Id == step.ElementId);
        // 遮罩外扩与抠图同口径（rebuild.MaskGrowPx）：元素的发光/阴影常超出自身框，只按框移除会留边。
        var request = BuildEditorInpaintRequest(job, BoxOf(element.Bbox), rebuild.MaskGrowPx, element.Shape, element.Id,
            canvasBytes, step.RemovePrompt, model, null, null);
        var taskId = _tasks!.SubmitImageTaskWithRole(provider, model, EditorInpaintRole, request,
            job.ScreenId, job.ScreenId, new[] { canvasVariantId },
            secret: SplitSecretFor(provider, job));
        PipeLog.Info(Module,
            $"智能重建 {job.JobId} {rebuild.Id}: 第 {index + 1}/{rebuild.Steps.Count} 步移除 {element.Id}（{element.Name}）→ 任务 {taskId}");
        return taskId;
    }

    /// <summary>
    /// 编辑器移除/局部编辑的请求构建（唯一实现：局部编辑 <see cref="Edit"/> 与智能重建的移除步共用，§18）。
    /// 遮罩 = 目标框（按形状）外扩 maskGrowPx 后、挖掉不相交邻居的工作流遮罩；目标框本身永不挖。
    /// 局部编辑传 0（只编辑框住的范围）；智能重建的移除步传抠图同口径的外扩。
    /// </summary>
    ImageTaskRequest BuildEditorInpaintRequest(UiSplitJob job, BboxMask.Box mine, int maskGrowPx, string shape, string? elementId,
        byte[] bgBytes, string? prompt, ProviderModel model, int? steps, int? seed)
    {
        if (maskGrowPx < 0) throw new InvalidOperationException($"遮罩外扩像素不能为负: {maskGrowPx}");
        var dims = ReadDims(bgBytes);
        return new ImageTaskRequest
        {
            Prompt = prompt ?? "",
            Refs = new[] { bgBytes },
            // 同样挖邻居（不相交的元素框，外扩工作流内部扩张量），目标框本身永不挖。
            Mask = BboxMask.RenderCarved(dims.W, dims.H, mine.Inflate(maskGrowPx), shape, mine,
                NeighbourBoxes(job, elementId ?? ""),
                PasteShape.Of(mine, shape == BboxMask.ShapeEllipse, CropRestoreOf(), maskGrowPx).Reach),
            Model = model.Id,
            MaxSampleEdge = model.Capabilities.MaxSampleEdgeDefault ?? 2048,
            ColorRestore = model.Capabilities.ColorRestoreDefault ?? 1.0,
            MaskFill = model.Capabilities.MaskFillDefault ?? true,
            Steps = steps ?? model.Capabilities.StepsDefault ?? 9,
            Seed = seed,
        };
    }

    /// <summary>
    /// 抠图（remove_split）的请求构建（唯一实现：Extract 与智能重建的最后一步共用）。
    /// 遮罩按元素形状并向外扩 growPx；挖掉不相交邻居的框（外扩工作流内部扩张量），本元素自身框永不挖。
    /// </summary>
    ImageTaskRequest BuildRemoveSplitRequest(UiSplitJob job, UiSplitElement element, BboxMask.Box box, int growPx,
        string? cutoutPrompt, string? removePrompt, ProviderModel model, byte[] inputBytes, (int W, int H) dims,
        CropRestoreMask cropMask, double? removeCropExpand, double? cutoutCropExpand)
        => new ImageTaskRequest
        {
            // 移除提示词：空=纯移除；非空=按描述重画这块（工作流 ifElse 切分支）。
            Prompt = string.IsNullOrWhiteSpace(removePrompt) ? "" : removePrompt,
            // 抠图提示词已由 ValidateExtractPrompts 保证非空，原样记录（不替换成兜底词）。
            CutoutPrompt = cutoutPrompt,
            Refs = new[] { inputBytes },
            // 遮罩按元素形状并向外扩 growPx：圆形元素是外扩后的内切椭圆；外扩的那圈交给工作流抹干净。
            Mask = BboxMask.RenderCarved(dims.W, dims.H, box.Inflate(growPx), element.Shape, box,
                NeighbourBoxes(job, element.Id), PasteShapeOf(element, cropMask, growPx).Reach),
            Model = model.Id,
            MaxSampleEdge = model.Capabilities.MaxSampleEdgeDefault ?? 2048,
            ColorRestore = model.Capabilities.ColorRestoreDefault ?? 1.0,
            MaskFill = model.Capabilities.MaskFillDefault ?? true,
            Steps = model.Capabilities.StepsDefault ?? 9,
            RemoveCropExpand = removeCropExpand,
            CutoutCropExpand = cutoutCropExpand,
        };
}
