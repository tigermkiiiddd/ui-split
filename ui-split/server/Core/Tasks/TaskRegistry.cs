using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Media;
using SpritePipeline.Core.Providers;
using SpritePipeline.Core.Store;

namespace SpritePipeline.Core.Tasks;

/// <summary>
/// 任务调度。提交任务 → 立即返回 taskId(不阻塞) → 后台跑 Provider → 结果存 AssetStore。
/// 按任务显式选 providerId + modelId(二元组定位 provider 与模型,adapter 由 model.Adapter 解析);
/// 失败保持失败,不自动跨 Provider 回退(spec §4.1)。
///
/// 每一次请求都有持久化记录(IStudioStore):Submit 建草稿,状态迁移落盘,启动时 Restore 恢复。
/// 任务式通道(任务式图生图)拿到厂商 providerTaskId 立即落盘——后端重启后凭它续跑轮询,
/// 厂商侧任务不白跑。同步通道(一次性请求)请求随进程死,重启只能判失败。
/// 失败判定只以厂商服务器返回为准——不做任何本地超时(厂商没说失败就继续等);
/// HttpClient 也不设超时(Provider 内 Infinite)。单次传输异常(如 "The response ended
/// prematurely")不等于厂商失败:厂商侧任务仍在跑,轮询循环容忍重试;连续
/// MaxConsecutiveTransportErrors 次传输异常才按失败落记录(带原因)。
///
/// ui-split 只承载图片通道（同步快通道 + 任务式图生图）。视频/音频/本地批处理
/// （抠图/像素化/拆层/合成/SCAIL2 批量）任务路径随裁剪移除；Midjourney 后续动作随
/// apiframe 适配器一起不移植。老仓库的多进程租约机制（OwnerId/心跳/存活探测）随之简化：
/// 单进程子项目，Restore 对活跃记录直接续跑，不再判「别的进程还活着」。
/// </summary>
public sealed class TaskRegistry
{
    const string Module = "Tasks";

    readonly ConcurrentDictionary<string, GenerateTask> _tasks = new();
    readonly ProviderRegistry _providers;
    readonly AssetStore _assets;
    readonly IStudioStore _store;
    readonly ProviderConfigBundle? _config;
    readonly Server.EventHub? _events;
    int _activeCount;
    // 本地 GPU 独占闸门：本地 ComfyUI 任务串行化（云端任务不经过它）。
    readonly LocalGpuGate _localGpuGate = new();
    /// <summary>「等这批任务结束」的进程内等待表（taskId → TCS）：终态出口唤醒，见 WaitForCompletionAsync。</summary>
    readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _waiters = new();

    public TaskRegistry(ProviderRegistry providers, AssetStore assets, IStudioStore store,
        ProviderConfigBundle? config = null, Server.EventHub? events = null)
    {
        _providers = providers;
        _assets = assets;
        _store = store;
        _config = config;
        _events = events;
    }

    /// <summary>进行中(pending/running)的任务数——自杀守卫用:不为 0 时后端不得退出。</summary>
    public int ActiveCount => Volatile.Read(ref _activeCount);

    /// <summary>最后一个进行中任务进入终态时触发(自杀守卫挂这里重判)。</summary>
    public event Action? AllTasksSettled;

    /// <summary>
    /// 任务进入终态（done/failed/cancelled）且带记录时逐个触发（拆 UI 等按任务回推作业刷新的订阅方挂这里）。
    /// 订阅方异常在 <see cref="RaiseTaskSettled"/> 内隔离，不影响任务终态流程。
    /// </summary>
    public event Action<GenerateRecord>? TaskSettled;

    /// <summary>本地 GPU 独占闸门（本地 ComfyUI 任务串行；外部本地 GPU 调用经此共享同一把锁）。</summary>
    public LocalGpuGate LocalGpuGate => _localGpuGate;

    /// <summary>
    /// 后台起跑（闸门）：排队期间任务保持 pending（前端「排队中…」），拿到闸再跑；闸外直跑。
    ///   · 本地家族（ComfyUI）→ 本地 GPU 独占闸门；
    ///   · 魔搭图片任务（modelscope_image_task）→ 同一访客账号一把、限 1，整段任务（含拆图双链轮询）持有到终态，跨任务绝对串行；
    ///   · 其它云端 → 直跑。
    /// 排队期间被取消 → 落 Cancelled（复用「Pending 排队期间取消」口径）。
    /// （老仓库拿锁后的对端显存清理只服务 llama↔ComfyUI 跨家族争抢；ui-split 无 llama，同家族 ComfyUI 串行由闸门本身保证。）
    /// </summary>
    async Task RunGatedAsync(GenerateTask task, Provider provider, ProviderModel model, ProviderSecret? secret, Func<Task> run)
    {
        if (LocalVramArbiter.FamilyOf(provider) != LocalVramArbiter.Family.None)
            await RunUnderGateAsync(task, _localGpuGate.WaitAsync, _localGpuGate.Release, run);
        else
            await run();
    }

    async Task RunUnderGateAsync(GenerateTask task, Func<CancellationToken, Task> acquire, Action release, Func<Task> run)
    {
        try
        {
            await acquire(task.Cts.Token);
        }
        catch (OperationCanceledException) when (task.Cts.IsCancellationRequested)
        {
            MarkCancelled(task);
            return;
        }
        try
        {
            if (task.Cts.IsCancellationRequested)
            {
                MarkCancelled(task);
                return;
            }
            await run();
        }
        catch (OperationCanceledException) when (task.Cts.IsCancellationRequested)
        {
            MarkCancelled(task);
        }
        finally
        {
            release();
        }
    }

    public GenerateTask? Get(string taskId) => _tasks.TryGetValue(taskId, out var t) ? t : null;

    /// <summary>按 screen 列生成记录(新→旧),供"生成记录"查询。重启后含恢复的历史。</summary>
    public IReadOnlyList<GenerateRecord> List(string screenId)
        => _tasks.Values
            .Select(t => t.Record)
            .Where(r => r != null && r.ScreenId == screenId)
            .OrderByDescending(r => r!.CreatedAt)
            .Select(r => r!)
            .ToList();

    /// <summary>记录状态是否「还在跑」(未进终态)：pending/running/downloading。全系统判定活跃记录只认这里。</summary>
    public static bool IsActiveStatus(string? status) => status is "pending" or "running" or "downloading";

    /// <summary>
    /// 只列本 screen 还在跑的记录(新→旧)。供外部脚本/agent 查进度：不必为了筛几条在跑任务整份拉历史。
    /// </summary>
    public IReadOnlyList<GenerateRecord> ListActive(string screenId)
        => List(screenId).Where(r => IsActiveStatus(r.Status)).ToList();

    /// <summary>
    /// 分页列生成记录(新→旧)。offset/limit 为可选真分页:
    /// 记录面板海量历史(几百上千条)按页拉,避免一次全量 JSON 进出网。
    /// 缺参 = 全量(保持无参旧语义,其它消费者不受影响)。
    ///
    /// 首屏页(offset == 0)同时是前端会话态的唯一任务源(驱动元素生成态派生与完成产物入栈):
    /// 除按 CreatedAt 倒序的前 limit 条外,对窗口外(i >= limit)的记录一并补齐:
    ///   1) 全部活跃记录(pending/running/downloading)——批量排队不被挤出「生成中」盖层;
    ///   2) 每个 contentId 的最新一条记录——FIFO 批量任务在排头先跑完转 done/failed 时,
    ///      即便 CreatedAt 被队尾新任务挤出前 limit 条,也不会在终态瞬间从前端任务表消失导致丢图或丢报错;
    ///   3) 每个 contentId 的最新一条 done 记录——即使同 contentId 后续又有新任务失败/排队,
    ///      上一版已完成的产物仍能幂等补入。
    /// 返回 true=本页有数据(前端据此判断还有没有下一页)。
    /// </summary>
    public bool List(string screenId, int offset, int limit, out List<GenerateRecord> page)
    {
        var all = List(screenId);
        if (offset < 0) offset = 0;
        if (limit <= 0) limit = 50;
        if (offset > 0)
        {
            var slice = all.Skip(offset).Take(limit).ToList();
            page = slice;
            return slice.Count > 0;
        }

        var result = new List<GenerateRecord>(Math.Min(all.Count, limit));
        var seenLatest = new HashSet<string>(StringComparer.Ordinal);
        var seenDone = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < all.Count; i++)
        {
            var r = all[i];
            var hasContent = !string.IsNullOrEmpty(r.ContentId);
            var isLatestForContent = hasContent && seenLatest.Add(r.ContentId);
            var isLatestDoneForContent = hasContent && r.Status == "done" && seenDone.Add(r.ContentId);
            var isActive = IsActiveStatus(r.Status);
            if (i < limit || isActive || isLatestForContent || isLatestDoneForContent)
                result.Add(r);
        }
        page = result;
        return result.Count > 0;
    }

    /// <summary>该 adapter 是否有一次性图片 Provider Adapter(快通道)。</summary>
    public bool HasImageProvider(string adapter) => _providers.Find(adapter) != null;

    /// <summary>该 adapter 是否有任务式图片 Provider Adapter(任务通道)。</summary>
    public bool HasImageTaskProvider(string adapter) => _providers.FindImageTask(adapter) != null;

    /// <summary>
    /// 提交任务式图生图任务。立即返回 taskId,后台执行。
    /// 生命周期:SubmitAsync 拿 provider 任务 id → 轮询 PollAsync → 图片字节落 AssetStore(.png/.jpeg)。
    /// </summary>
    public string SubmitImageTask(
        Provider provider,
        ProviderModel model,
        ProviderSecret? secret,
        Providers.ImageTaskRequest request,
        string screenId,
        string contentId,
        string[] refVariantIds,
        IReadOnlyDictionary<string, JsonElement>? nodeParameters = null)
    {
        var task = NewTask(provider, model, "image", request.Model, request.Prompt, request.Aspect,
            // 任务式一次可出多图(n/num_images;无 NumImages 时为 1):记录初始张数用声明值,
            // 完成时 rec.Count = 实际产物数覆盖(见 MarkDone 前 ids.Count)。
            request.NumImages is > 1 ? request.NumImages.Value : 1,
            request.Seed, screenId, contentId, refVariantIds, request.Size,
            request.Width, request.Height, request.Quality, nodeParameters,
            layers: request.Layers);
        PipeLog.Info(Module, $"Submit {task.TaskId} provider={provider.ProviderId} adapter={model.Adapter} media=image(task) model={request.Model} refs={request.Refs.Length} prompt=\"{Truncate(request.Prompt, 80)}\"");
        _ = Task.Run(() => RunGatedAsync(task, provider, model, secret, () => RunImageTaskAsync(task, provider, model, secret, request, contentId)));
        return task.TaskId;
    }

    /// <summary>
    /// 提交「按任务角色」的图像任务（移除拆图 / UI 整图提取 / 表格重绘走这里）。
    /// 调用方已用 capabilities 校验过入参并解析出 provider/model（能力门控必须在它手里发生一次），
    /// 这里是唯一的提交体；带蒙版的任务在这里统一校验模型能力（§16 能力-实现强一致）。
    ///
    /// **两条通道在这里统一分派**（2026-11-26）：
    /// - adapter 是一次性（如 micu 的 `openai_image`：同步 HTTP 里直接返回图）→ 走 <see cref="RunAsync"/>；
    /// - adapter 是任务式（`*_image_task`：提交→轮询→取字节）→ 走 <see cref="RunImageTaskAsync"/>。
    ///
    /// 两条路都落到同一个 task 表、同一份产物表、同一个 taskId，调用方不用关心厂商是同步还是异步。
    /// </summary>
    public string SubmitImageTaskWithRole(
        Provider provider,
        ProviderModel model,
        string role,
        Providers.ImageTaskRequest request,
        string screenId,
        string contentId,
        string[] refVariantIds,
        IReadOnlyDictionary<string, JsonElement>? nodeParameters = null,
        ProviderSecret? secret = null)
    {
        if (request.Mask is { Length: > 0 } && !model.Capabilities.SupportsMaskLayer)
            throw new InvalidOperationException(
                $"任务角色 '{role}' 解析到的模型 '{model.Id}' 未声明 supportsMaskLayer，不能承载带蒙版的编辑任务");

        // secret 缺省 = bundle env（.env，自托管单用户现状）；拆图链 cloud 通道由提交服务解析
        // 访客凭据后显式传入（访客 token > 手动会话键，.env 回落在那里被禁）。
        var resolvedSecret = secret ?? (_config == null ? null : ProviderConfigLoader.ResolveSecret(provider, _config.Env));

        var task = NewTask(provider, model, "image", request.Model, request.Prompt, request.Aspect,
            request.NumImages is > 1 ? request.NumImages.Value : 1,
            request.Seed, screenId, contentId, refVariantIds, request.Size,
            request.Width, request.Height, request.Quality, nodeParameters,
            layers: request.Layers, role: role, cutoutPrompt: request.CutoutPrompt);

        // ① 一次性通道（同步厂商调用）：把 ImageTaskRequest 映射成本地生成请求。
        //    同步通道没有 mask/background/outputFormat 这些任务式专属字段——带 mask 的已在上面拦掉；
        //    透明底需求由调用方写进 Prompt（双写口径，见 UiSplitService）。
        if (HasImageProvider(model.Adapter))
        {
            var syncRequest = new Providers.ImageGenerateRequest
            {
                Prompt = request.Prompt,
                Refs = request.Refs,
                Layers = request.Layers,
                Model = request.Model,
                Aspect = request.Aspect,
                Size = request.Size,
                Width = request.Width,
                Height = request.Height,
                Count = request.NumImages is > 1 ? request.NumImages.Value : 1,
                Seed = request.Seed,
            };
            PipeLog.Info(Module,
                $"Submit {task.TaskId} role={role} provider={provider.ProviderId} adapter={model.Adapter} sync " +
                $"model={request.Model} refs={request.Refs.Length} prompt=\"{Truncate(request.Prompt, 80)}\"");
            _ = Task.Run(() => RunGatedAsync(task, provider, model, resolvedSecret, () =>
                RunAsync(task, provider, model, resolvedSecret, syncRequest, contentId)));
            return task.TaskId;
        }

        // ② 任务式通道（异步轮询）。
        if (!HasImageTaskProvider(model.Adapter))
            throw new InvalidOperationException(
                $"模型 '{model.Id}' 的 adapter '{model.Adapter}' 既不是一次性图片通道也不是任务式图片通道，无法提交");

        PipeLog.Info(Module,
            $"Submit {task.TaskId} role={role} provider={provider.ProviderId} adapter={model.Adapter} " +
            $"model={request.Model} refs={request.Refs.Length} prompt=\"{Truncate(request.Prompt, 80)}\"");
        _ = Task.Run(() => RunGatedAsync(task, provider, model, resolvedSecret, () =>
            RunImageTaskAsync(task, provider, model, resolvedSecret, request, contentId)));
        return task.TaskId;
    }

    /// <summary>
    /// 等一个任务到终态（done / failed / cancelled），或到时限先返回当前状态。
    /// 用于编辑器路由（它们对前端仍是同步语义）与 UI 拆分流水线。
    ///
    /// 语义要点：
    /// - **只等不取消**：超时返回 null（调用方自己查状态），不 Cancel 任务——任务已落库、有 taskId，
    ///   继续在后台跑才是对的。
    /// - 不用 <c>AllTasksSettled</c>：那是全局计数归零，多任务并行下会误唤醒。
    /// - 轮询间隔 150ms，终态出口有 TCS 时立即唤醒（见 MarkDone/MarkFailed/MarkCancelled 的 CompleteWaiters）。
    /// </summary>
    public async Task<GenerateTask?> WaitForCompletionAsync(string taskId, TimeSpan timeout, CancellationToken ct = default)
    {
        if (!_tasks.TryGetValue(taskId, out var task)) return null;
        if (IsTerminal(task)) return task;

        var tcs = _waiters.GetOrAdd(taskId, _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await tcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 超时或调用方取消：如实返回当前状态（仍在跑就返回非终态任务，由调用方判断）。
        }
        finally
        {
            _waiters.TryRemove(taskId, out _);
        }
        return _tasks.TryGetValue(taskId, out var latest) ? latest : task;
    }

    static bool IsTerminal(GenerateTask task)
        => task.Status is TaskStatus.Done or TaskStatus.Failed or TaskStatus.Cancelled;

    /// <summary>建任务 + 草稿记录(全部请求参数)并落盘——请求的持久化从这一刻开始。</summary>
    GenerateTask NewTask(
        Provider provider, ProviderModel model, string mediaKind, string? modelId, string? prompt, string? aspect,
        int count, int? seed, string screenId, string contentId, string[] refVariantIds,
        string? size = null, int? width = null, int? height = null, string? quality = null,
        IReadOnlyDictionary<string, JsonElement>? nodeParameters = null,
        Media.LayerSubmissionSet? layers = null,
        string? role = null,
        string? cutoutPrompt = null)
        => NewTask(provider.ProviderId, model.Adapter, mediaKind, modelId, prompt, aspect,
            count, seed, screenId, contentId, refVariantIds, size, width, height, quality,
            nodeParameters, layers, role, cutoutPrompt);

    /// <summary>建任务（字符串元数据；无厂商 Provider 对象时走这里）。</summary>
    GenerateTask NewTask(
        string providerId, string adapter, string mediaKind, string? modelId, string? prompt, string? aspect,
        int count, int? seed, string screenId, string contentId, string[] refVariantIds,
        string? size = null, int? width = null, int? height = null, string? quality = null,
        IReadOnlyDictionary<string, JsonElement>? nodeParameters = null,
        Media.LayerSubmissionSet? layers = null,
        string? role = null,
        string? cutoutPrompt = null)
    {
        // taskId 由共享库原子分配：序号只增不减，与本进程启停无关。
        string taskId;
        try
        {
            taskId = "task_" + _store.AllocateTaskSequence();
        }
        catch (Exception ex)
        {
            PipeLog.Error(Module, $"任务序号分配失败，拒绝提交（screenId={screenId} contentId={contentId}）: {ex.Message}", ex);
            throw new InvalidOperationException($"任务序号分配失败，无法提交任务: {ex.Message}", ex);
        }
        var task = new GenerateTask(taskId);
        task.AttachDraft(new GenerateRecord
        {
            TaskId = taskId,
            ScreenId = screenId,
            ContentId = contentId,
            Status = "pending",
            ProviderId = providerId,
            Adapter = adapter,
            MediaKind = mediaKind,
            Model = modelId ?? "",
            Role = role,
            Prompt = prompt ?? "",
            CutoutPrompt = cutoutPrompt,
            Aspect = aspect ?? "",
            Size = size ?? "",
            Width = width,
            Height = height,
            Quality = quality,
            Count = count,
            Seed = seed,
            RefVariantIds = refVariantIds,
            NodeParameters = nodeParameters == null
                ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                : nodeParameters.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.Ordinal),
            Layers = layers ?? Media.LayerSubmissionSet.Empty,
            CreatedAt = DateTime.UtcNow,
        });
        // 新建走 CreateTask（insert-only）：id 已存在即响亮失败，绝不覆盖那条既有记录，
        // 也不登记进内存任务表（否则会顶掉正在跑的同号任务）。
        try
        {
            _store.CreateTask(task.Record!);
        }
        catch (TaskIdConflictException ex)
        {
            PipeLog.Error(Module, $"任务 id 撞号，拒绝提交 {taskId}（screenId={screenId} contentId={contentId}）: {ex.Message}", ex);
            throw;
        }
        catch (Exception ex)
        {
            PipeLog.Error(Module, $"任务记录新建失败，拒绝提交 {taskId}: {ex.Message}", ex);
            throw new InvalidOperationException($"任务记录新建失败，无法提交任务: {ex.Message}", ex);
        }
        _tasks[taskId] = task;
        Interlocked.Increment(ref _activeCount);
        _events?.Publish("tasks", null, screenId, taskId: taskId);   // 唯一写入口写完即播(SSE)
        return task;
    }

    /// <summary>把 task 当前状态+记录落盘(记录缺失则跳过)。状态同步无条件做——Record.Status 始终与 TaskStatus 对齐;
    /// 落盘失败不拖死任务本身。</summary>
    void Persist(GenerateTask task)
    {
        var r = task.Record;
        if (r == null) return;
        r.Status = task.Status.ToString().ToLowerInvariant();
        try
        {
            _store.SaveTask(r);
        }
        catch (Exception ex)
        {
            PipeLog.Error(Module, $"记录落盘失败 {task.TaskId}: {ex.Message}", ex);
        }
    }

    /// <summary>任务进入终态的统一出口:维护 ActiveCount,归零时触发 AllTasksSettled(自杀守卫)。</summary>
    void Settle()
    {
        if (Interlocked.Decrement(ref _activeCount) == 0)
            AllTasksSettled?.Invoke();
    }

    /// <summary>Restore 的结果摘要(启动日志用)。</summary>
    public sealed record RestoreSummary(int Total, int Resumed, int Interrupted);

    /// <summary>
    /// 启动恢复:扫中央库(tasks 表)重建任务表。
    /// done/failed/cancelled 原样恢复可查。
    /// pending/running/downloading 分两种:
    ///   - 带 providerTaskId 的任务式通道:厂商侧任务还活着,
    ///     重建任务并重起后台轮询线程,凭持久化的 providerTaskId 直接续 PollAsync(重启续跑)。
    ///     downloading 中断的同此——重 poll 到 Succeeded 会重新进下载阶段,字节重取不丢。
    ///   - 无 providerTaskId(同步通道):请求已随进程死,永远等不到结果——明确标记中断失败
    ///     (不装死挂"生成中"骗人),并回写落盘。
    /// 续跑缺 provider/model/secret/adapter 的同样判失败,Error 写清原因。
    /// taskId 不在这里恢复计数：序号由共享库原子分配（IStudioStore.AllocateTaskSequence），与本进程启停无关。
    /// （老仓库按进程租约跳过「别的活进程正在跑」的记录；ui-split 单进程共享库，无此维度。）
    /// </summary>
    public RestoreSummary Restore()
    {
        var restored = 0;
        var resumed = 0;
        var interrupted = 0;
        foreach (var r in _store.LoadAllTasks())
        {
            var (wasResumed, wasInterrupted) = Adopt(r);
            if (wasResumed) resumed++;
            if (wasInterrupted) interrupted++;
            restored++;
        }
        var summary = new RestoreSummary(restored, resumed, interrupted);
        if (restored > 0)
            PipeLog.Info(Module, $"Restore: 共 {restored} 条记录，续跑 {resumed} 条，判失败 {interrupted} 条");
        return summary;
    }

    /// <summary>
    /// 工程恢复带回的任务记录（作业尝试的提示词 / 产物靠它显示）：库里已有同号记录则不动、返回 false；
    /// 否则落库并挂进任务表，走与启动恢复同一套分支（终态原样挂，未终态能续跑就续跑、否则判失败）。
    /// </summary>
    public bool AdoptRestored(GenerateRecord r)
    {
        try { _store.CreateTask(r); }
        catch (TaskIdConflictException) { return false; }
        Adopt(r);
        return true;
    }

    /// <summary>把一条记录挂进任务表（启动恢复与工程恢复共用）。返回 (是否续跑, 是否判失败)。</summary>
    (bool Resumed, bool Interrupted) Adopt(GenerateRecord r)
    {
        var task = new GenerateTask(r.TaskId);
        task.AttachDraft(r);
        var resumed = false;
        var interrupted = false;
        switch (r.Status)
        {
            case "done":
                task.MarkDone(r);
                break;
            case "cancelled":
                task.MarkCancelled();
                break;
            case "failed":
                task.MarkFailed(r.Error ?? "未知错误");
                break;
            default: // pending / running / downloading
                if (!string.IsNullOrEmpty(r.ProviderTaskId) && TryResume(task, r))
                {
                    resumed = true;
                }
                else
                {
                    interrupted = true;
                    if (string.IsNullOrEmpty(r.Error))
                    {
                        r.Error = string.IsNullOrEmpty(r.ProviderTaskId)
                            ? "后端重启，任务中断（同步通道请求已随进程丢失，请重新生成）"
                            : "后端重启，任务中断（厂商侧可能仍在跑，请重新生成）";
                    }
                    r.Status = "failed";
                    r.FinishedAt = DateTime.UtcNow;
                    task.MarkFailed(r.Error);
                    PipeLog.Info(Module, $"Restore: {r.TaskId} 判失败（{r.Error}）");
                    try { _store.SaveTask(r); } catch { }
                }
                break;
        }
        _tasks[r.TaskId] = task;
        return (resumed, interrupted);
    }

    /// <summary>
    /// 尝试重启续跑:按 record 重建 provider/model/secret/adapter,重起后台轮询线程。
    /// 前置条件不满足时把失败原因写进 r.Error 并返回 false(调用方按判失败落盘)。
    /// </summary>
    bool TryResume(GenerateTask task, GenerateRecord r)
    {
        if (_config == null)
        {
            r.Error = "后端重启续跑失败：Provider 配置不可用";
            return false;
        }
        var provider = _config.Providers.FirstOrDefault(p => p.ProviderId == r.ProviderId);
        if (provider == null)
        {
            r.Error = $"后端重启续跑失败：providers.json 里找不到 provider {r.ProviderId}";
            return false;
        }
        var model = provider.Models.FirstOrDefault(m => m.Id == r.Model);
        if (model == null)
        {
            r.Error = $"后端重启续跑失败：provider {r.ProviderId} 下找不到模型 {r.Model}";
            return false;
        }
        var secret = ProviderConfigLoader.ResolveSecret(provider, _config.Env);

        var imageProvider = _providers.FindImageTask(model.Adapter);
        if (imageProvider == null)
        {
            r.Error = $"后端重启续跑失败：无对应任务式图生图 Provider Adapter for adapter={model.Adapter}";
            return false;
        }
        if (secret == null && !string.IsNullOrEmpty(provider.KeyEnvVar))
        {
            r.Error = $"后端重启续跑失败：.env 缺 {provider.KeyEnvVar}";
            return false;
        }
        Interlocked.Increment(ref _activeCount);
        PipeLog.Info(Module, $"Restore: {r.TaskId} 重启续跑（providerTaskId={r.ProviderTaskId}）");
        // 续跑与正常提交同一条语义:过本地 GPU 闸门(本地家族排队;云端家族直跑,见 RunGatedAsync)。
        _ = Task.Run(() => RunGatedAsync(task, provider, model, secret, () =>
        {
            task.MarkRunning();
            return PollImageLoopAsync(task, imageProvider, provider, model, secret, r.ProviderTaskId!, resumed: true);
        }));
        return true;
    }

    async Task RunImageTaskAsync(GenerateTask task, Provider provider, ProviderModel model, ProviderSecret? secret,
        Providers.ImageTaskRequest request, string contentId)
    {
        task.MarkRunning();
        Persist(task);
        try
        {
            task.Cts.Token.ThrowIfCancellationRequested();

            var imageProvider = _providers.FindImageTask(model.Adapter);
            if (imageProvider == null) throw new InvalidOperationException($"无对应任务式图生图 Provider Adapter for adapter={model.Adapter}");
            // 声明了 keyEnvVar 的 provider 才校验 key;空 keyEnvVar = 免鉴权(如 mock/本地 provider)。
            if (secret == null && !string.IsNullOrEmpty(provider.KeyEnvVar)) throw new InvalidOperationException($"Provider {provider.ProviderId} 缺 API key(.env 未配 {provider.KeyEnvVar})");

            if (request.Refs.Length > model.Capabilities.MaxRefs)
                throw new InvalidOperationException($"参考图 {request.Refs.Length} 张超过上限 {model.Capabilities.MaxRefs}（模型 {model.Id}）");

            var providerTaskId = await imageProvider.SubmitAsync(request, provider, model, secret, task.Cts.Token);

            // 拿到厂商任务 id 立即落盘——后端重启后凭它续跑。
            task.Record!.ProviderTaskId = providerTaskId;
            Persist(task);
            PipeLog.Info(Module, $"{task.TaskId} 厂商任务已下发 providerTaskId={providerTaskId}");

            await PollImageLoopAsync(task, imageProvider, provider, model, secret, providerTaskId, resumed: false);
        }
        catch (OperationCanceledException) when (task.Cts.IsCancellationRequested)
        {
            MarkCancelled(task);
        }
        catch (Exception ex)
        {
            MarkFailed(task, ex);
        }
    }

    /// <summary>下载进度归零（进入 Downloading 相时调用；传输重试重下时 reporter 会从低值重新上报，同样归位）。</summary>
    void ResetDownloadProgress(GenerateTask task)
    {
        var rec = task.Record;
        if (rec == null) return;
        rec.DownloadReceivedBytes = 0;
        rec.DownloadTotalBytes = null;
    }

    /// <summary>
    /// 下载进度上报器（节流）：每 500ms 持久化 + SSE 广播（事件只带 id，前端失效回源拿进度字段），
    /// 后台日志按 25% 里程碑落行（完成时收尾一块必广播，100% 可见）。
    /// </summary>
    Action<long, long?> ProgressReporter(GenerateTask task, string providerTaskId)
    {
        long lastMs = -ProgressPublishIntervalMs;
        var reportedMilestone = 0;
        return (received, total) =>
        {
            var rec = task.Record;
            if (rec == null) return;
            var finished = total is > 0 && received >= total.Value;
            var now = Environment.TickCount64;
            if (!finished && now - lastMs < ProgressPublishIntervalMs) return;
            lastMs = now;
            rec.DownloadReceivedBytes = received;
            rec.DownloadTotalBytes = total;
            Persist(task);
            _events?.Publish("tasks", null, rec.ScreenId, taskId: task.TaskId);
            if (total is > 0)
            {
                var pct = (int)(received * 100 / total.Value);
                var milestone = Math.Min(pct / 25, 3);
                if (milestone > reportedMilestone)
                {
                    reportedMilestone = milestone;
                    PipeLog.Info(Module, $"{task.TaskId} 下载进度 {pct}%（{received / 1048576.0:F1}/{total.Value / 1048576.0:F1}MB） providerTaskId={providerTaskId}");
                }
            }
        };
    }

    /// <summary>轮询厂商任务式图生图直到终态(正常路径和重启续跑共用)。Succeeded 字节落 AssetStore(.png/.jpeg)。</summary>
    async Task PollImageLoopAsync(GenerateTask task, IImageTaskProvider imageProvider, Provider provider, ProviderModel model,
        ProviderSecret? secret, string providerTaskId, bool resumed)
    {
        ImageTaskPollResult? last = null;
        await PollUntilDoneAsync(
            task,
            providerTaskId,
            failFallback: "图生图失败(provider 未给出原因)",
            localTarget: LocalVramArbiter.FamilyOf(provider) != LocalVramArbiter.Family.None,
            pollOnce: async ct =>
            {
                last = await imageProvider.PollAsync(
                    providerTaskId, provider, model, secret ?? new ProviderSecret(provider.ProviderId, ""), ct);
                return new PollTick(last.Status, last.Error, last.CostAmount, last.CostUnit);
            },
            onPhase: status =>
            {
                // 厂商排队中:相位回同步成 Pending(前端显示「排队中…」),不再与「生成中」混为一谈。
                if (status == VideoPollStatus.Pending)
                    SyncPhase(task, TaskStatus.Pending, providerTaskId);
                else
                    SyncPhase(task, TaskStatus.Running, providerTaskId);
            },
            onSucceeded: async (ct, transportErrors) =>
            {
                var poll = last ?? throw new InvalidOperationException("图生图轮询成功但结果丢失");
                if (poll.DownloadBytes == null && poll.DownloadImages == null)
                    throw new InvalidOperationException("图生图成功但 provider 未给取字节回调");
                // 厂商已成功 ≠ 我们拿到图:进入下载阶段,置 Downloading 并广播(前端盖层「生成中」→「下载中」)。
                if (task.Status != TaskStatus.Downloading)
                {
                    task.MarkDownloading();
                    ResetDownloadProgress(task);
                    Persist(task);
                    _events?.Publish("tasks", null, task.Record?.ScreenId, taskId: task.TaskId);
                    PipeLog.Info(Module, $"{task.TaskId} 厂商已成功，开始取回产物字节（下载中） providerTaskId={providerTaskId}");
                }
                byte[][] images;
                try
                {
                    // 多产物(Midjourney grid 等)与单产物二选一:provider 按厂商协议真相二选一。
                    var progress = ProgressReporter(task, providerTaskId);
                    images = poll.DownloadImages != null
                        ? await poll.DownloadImages(ct, progress)
                        : new[] { await poll.DownloadBytes!(ct, progress) };
                    transportErrors.Value = 0;
                }
                catch (Exception ex) when (!task.Cts.IsCancellationRequested && IsTransientTransport(ex))
                {
                    // 下载传输抖动与轮询抖动同等容忍:重 poll 拿新回调重下(结果 URL 24h 有效)。
                    transportErrors.Value++;
                    PipeLog.Error(Module, $"{task.TaskId} 下载传输异常({transportErrors.Value}/{MaxConsecutiveTransportErrors}),重新取回 providerTaskId={providerTaskId}: {ex.Message}");
                    if (transportErrors.Value >= MaxConsecutiveTransportErrors)
                        throw new InvalidOperationException($"下载连续 {transportErrors.Value} 次传输异常,判定失败: {ex.Message}", ex);
                    return false; // 继续外层轮询
                }
                if (images is not { Length: > 0 } || images[0] is not { Length: > 0 })
                    throw new InvalidOperationException("图生图成功但字节为空");
                ct.ThrowIfCancellationRequested();
                var ext = string.IsNullOrEmpty(poll.OutputExt) ? "png" : poll.OutputExt;
                var rec = task.Record!;
                var resultIds = new VariantId[images.Length];
                for (var i = 0; i < images.Length; i++)
                {
                    var cleaned = CleanTransparent(task, i, images[i], ext);
                    resultIds[i] = _assets.Save(rec.ScreenId, rec.ContentId, task.TaskId, i, cleaned.Bytes, cleaned.Ext);
                }
                rec.ResultVariantIds = resultIds;
                // 完成时按实际产物数落记录(提交初期是请求张数 NumImages 的预估;厂商少给/多给以实收为准)。
                rec.Count = resultIds.Length;
                // 移除拆图回执的裁剪框落进记录（抠图产物就是这块那么大；拆 UI 落层与补图范围只认它，进程重启后也要在）。
                if (poll.CropRect is { } crop)
                {
                    rec.CropX = crop.x;
                    rec.CropY = crop.y;
                    rec.CropW = crop.w;
                    rec.CropH = crop.h;
                }
                if (poll.RemoveCropRect is { } removeCrop)
                {
                    rec.RemoveCropX = removeCrop.x;
                    rec.RemoveCropY = removeCrop.y;
                    rec.RemoveCropW = removeCrop.w;
                    rec.RemoveCropH = removeCrop.h;
                }
                ApplyCost(rec, poll.CostAmount, poll.CostUnit);
                rec.FinishedAt = DateTime.UtcNow;
                MarkDone(task, rec, resumed);
                return true;
            });
    }

    /// <summary>
    /// 任务式通道共用轮询壳。相位与产物由回调注入——禁止垫成统一 Provider。
    /// onSucceeded 返回 false = 继续外层轮询（如图下载传输抖动后重 poll）。
    /// </summary>
    async Task PollUntilDoneAsync(
        GenerateTask task,
        string providerTaskId,
        string failFallback,
        bool localTarget,
        Func<CancellationToken, Task<PollTick>> pollOnce,
        Action<VideoPollStatus>? onPhase,
        Func<CancellationToken, TransportErrorCounter, Task<bool>> onSucceeded)
    {
        try
        {
            // 轮询厂商任务,直到成图/失败/取消。无本地超时:厂商没说失败就继续等(以服务器返回为准)。
            // 间隔：云端起步 VideoPollInterval、每轮 ×1.5、封顶 VideoPollIntervalMax——慢任务不刷屏不打爆厂商。
            // 本地目标（localTarget=本机 ComfyUI 等）：固定 LocalPollInterval 不退避——本地任务在 GPU 闸门里串行，
            // 退避会把完成发现时间拖到数秒之后，整批累加。
            var polls = 0;
            var interval = localTarget ? LocalPollInterval : VideoPollInterval;
            var watch = Stopwatch.StartNew();
            var lastLogAt = TimeSpan.Zero;
            var transportErrors = new TransportErrorCounter();
            PipeLog.Info(Module, $"{task.TaskId} 开始轮询厂商任务 providerTaskId={providerTaskId} 间隔={(localTarget ? "本地固定" : "云端退避")}");
            for (;;)
            {
                await Task.Delay(interval, task.Cts.Token);

                PollTick tick;
                try
                {
                    tick = await pollOnce(task.Cts.Token);
                    transportErrors.Value = 0;
                }
                catch (Exception ex) when (!task.Cts.IsCancellationRequested && IsTransientTransport(ex))
                {
                    // 单次传输抖动不等于厂商失败:厂商侧任务仍在跑,记下继续等。
                    transportErrors.Value++;
                    PipeLog.Error(Module, $"{task.TaskId} 轮询传输异常({transportErrors.Value}/{MaxConsecutiveTransportErrors}),继续等待厂商任务 providerTaskId={providerTaskId}: {ex.Message}");
                    if (transportErrors.Value >= MaxConsecutiveTransportErrors)
                        throw new InvalidOperationException($"轮询连续 {transportErrors.Value} 次传输异常,判定失败: {ex.Message}", ex);
                    continue;
                }
                polls++;
                if (!localTarget)
                    interval = TimeSpan.FromTicks(Math.Min(interval.Ticks * 3 / 2, VideoPollIntervalMax.Ticks));
                if (watch.Elapsed - lastLogAt >= TimeSpan.FromMinutes(1))
                {
                    lastLogAt = watch.Elapsed;
                    PipeLog.Info(Module, $"{task.TaskId} 仍在等待厂商任务 providerTaskId={providerTaskId}（已轮询 {polls} 次，已等待 {(int)watch.Elapsed.TotalMinutes} 分钟）");
                }
                switch (tick.Status)
                {
                    case VideoPollStatus.Pending:
                    case VideoPollStatus.Running:
                        onPhase?.Invoke(tick.Status);
                        continue;
                    case VideoPollStatus.Failed:
                        ApplyCost(task.Record, tick.CostAmount, tick.CostUnit);
                        throw new InvalidOperationException(tick.Error ?? failFallback);
                    case VideoPollStatus.Succeeded:
                        if (await onSucceeded(task.Cts.Token, transportErrors))
                            return;
                        continue;
                }
            }
        }
        catch (OperationCanceledException) when (task.Cts.IsCancellationRequested)
        {
            MarkCancelled(task);
        }
        catch (Exception ex)
        {
            MarkFailed(task, ex);
        }
    }

    readonly record struct PollTick(VideoPollStatus Status, string? Error, decimal? CostAmount = null, string? CostUnit = null);

    static void ApplyCost(GenerateRecord? rec, decimal? amount, string? unit)
    {
        if (rec == null || amount == null) return;
        rec.CostAmount = amount;
        rec.CostUnit = unit;
    }

    sealed class TransportErrorCounter
    {
        public int Value;
    }

    // 轮询间隔/传输异常容忍上限做成 internal static:测试可压短,避免分钟级等待。
    internal static TimeSpan VideoPollInterval = TimeSpan.FromSeconds(2);

    /// <summary>轮询退避上限——起步间隔每轮 ×1.5,封顶到此值。</summary>
    internal static TimeSpan VideoPollIntervalMax = TimeSpan.FromSeconds(15);

    /// <summary>本地目标（本机 ComfyUI 等）的固定轮询间隔：不退避。回环查询廉价，500 ms 使完成被发现的滞后 ≤0.5 s。</summary>
    internal static TimeSpan LocalPollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>轮询连续传输异常容忍上限——单次网络抖动不判失败,连续超此数才落 Failed。</summary>
    internal static int MaxConsecutiveTransportErrors = 30;

    /// <summary>下载进度广播节流间隔——SSE 事件只带 id,前端收到才回源;过密会造成回源风暴。</summary>
    const int ProgressPublishIntervalMs = 500;

    /// <summary>传输层异常(连接中断/对端提前关流/非用户取消的传输夭折)——不等于厂商失败判定。</summary>
    static bool IsTransientTransport(Exception ex)
        => ex is System.Net.Http.HttpRequestException or System.IO.IOException or TaskCanceledException;

    public bool Cancel(string taskId)
    {
        if (!_tasks.TryGetValue(taskId, out var t)) return false;
        try { t.Cts.Cancel(); return true; } catch { return false; }
    }

    /// <summary>
    /// 失败记录手动重试（仅任务式通道）：凭持久化 providerTaskId 重挂轮询——查厂商同 id 任务状态，
    /// 已成功则重新取回产物字节。不重新生成、不产生新费用；同步通道/无 id/非失败态返回 false（reason 带原因）。
    /// 取消的记录不可重试（CTS 已废），只能重新生成。
    /// </summary>
    public bool Resume(string taskId, out string reason)
    {
        reason = "";
        if (!_tasks.TryGetValue(taskId, out var task)) { reason = "任务不存在"; return false; }
        if (task.Status != TaskStatus.Failed)
        {
            reason = task.Status == TaskStatus.Cancelled
                ? "已取消的记录不能重试（取消已销毁任务句柄），请用重新生成"
                : $"当前状态 {task.Status.ToString().ToLowerInvariant()} 不能重试（仅失败记录可重试）";
            return false;
        }
        var rec = task.Record;
        if (rec == null || string.IsNullOrEmpty(rec.ProviderTaskId))
        {
            reason = "该记录没有厂商任务 id（同步通道请求已死），无法重试，只能重新生成";
            return false;
        }
        rec.Status = "running";
        rec.Error = null;
        rec.FinishedAt = null;
        task.ResetForResume();
        if (TryResume(task, rec))
        {
            Persist(task);
            _events?.Publish("tasks", null, rec.ScreenId, taskId: taskId);
            PipeLog.Info(Module, $"{taskId} 手动重试:重挂轮询 providerTaskId={rec.ProviderTaskId}（不重新生成）");
            return true;
        }
        // 续跑前置条件不满足(配置/key/adapter 缺失):落回失败,原因写清
        rec.Status = "failed";
        rec.FinishedAt = DateTime.UtcNow;
        task.MarkFailed(rec.Error ?? "重试失败");
        Persist(task);
        reason = rec.Error ?? "重试失败";
        return false;
    }

    async Task RunAsync(GenerateTask task, Provider provider, ProviderModel model, ProviderSecret? secret,
        ImageGenerateRequest request, string contentId)
    {
        task.MarkRunning();
        Persist(task);
        try
        {
            // 起跑前先响应取消(取消可能发生在 Pending 排队期间)。
            task.Cts.Token.ThrowIfCancellationRequested();

            var imageProvider = _providers.Find(model.Adapter);
            if (imageProvider == null) throw new InvalidOperationException($"无对应 Provider Adapter for adapter={model.Adapter}");
            // 声明了 keyEnvVar 的 provider 才校验 key;空 keyEnvVar = 免鉴权(如 mock/本地 provider)。
            if (secret == null && !string.IsNullOrEmpty(provider.KeyEnvVar)) throw new InvalidOperationException($"Provider {provider.ProviderId} 缺 API key(.env 未配 {provider.KeyEnvVar})");

            if (request.Refs.Length > model.Capabilities.MaxRefs)
                throw new InvalidOperationException($"参考图 {request.Refs.Length} 张超过上限 {model.Capabilities.MaxRefs}（模型 {model.Id}）");

            // 快通道一次性请求:HttpClient 无超时(Provider Infinite),等多久由厂商服务器决定。
            var result = await imageProvider.GenerateAsync(request, provider, model, secret ?? new ProviderSecret(provider.ProviderId, ""), task.Cts.Token);

            // 取消发生在 Provider 返回后、落盘前:丢弃结果,不存变体。
            task.Cts.Token.ThrowIfCancellationRequested();

            var resultIds = new VariantId[result.Images.Length];
            for (var i = 0; i < result.Images.Length; i++)
            {
                var cleaned = CleanTransparent(task, i, result.Images[i], "png");
                resultIds[i] = _assets.Save(task.Record!.ScreenId, task.Record.ContentId, task.TaskId, i, cleaned.Bytes, cleaned.Ext);
            }

            var rec = task.Record!;
            rec.Seed = result.Seed ?? request.Seed;
            rec.ResultVariantIds = resultIds;
            rec.FinishedAt = DateTime.UtcNow;
            MarkDone(task, rec, resumed: false);
        }
        // 只有真实取消(用户点取消)才落 Cancelled;HttpClient 超时类假象不存在(Infinite),
        // 其余 OperationCanceledException(传输层夭折)落 Failed 并带原因——绝不静默吞成"已取消"。
        catch (OperationCanceledException) when (task.Cts.IsCancellationRequested)
        {
            MarkCancelled(task);
        }
        catch (Exception ex)
        {
            MarkFailed(task, ex);
        }
    }

    /// <summary>
    /// 带 alpha 的图像产物落盘前的统一清理（去不可见雾 + 修白边）。无 alpha / 无改动原样返回；
    /// 清理抛出的异常不吞，直接冒给任务（失败并带原因）。
    /// </summary>
    static (byte[] Bytes, string Ext) CleanTransparent(GenerateTask task, int index, byte[] bytes, string ext)
    {
        var cleaned = TransparentCleanup.ProcessEncoded(bytes, ext);
        if (cleaned.Changed && cleaned.Stats is { } s)
            PipeLog.Info(Module, $"{task.TaskId}#{index} 透明图清理：清不可见区域 {s.HazeClearedPx}px、描边修复 {s.FringeRepairedPx}px{(s.BodyFound ? "" : "（无实心主体，只清 alpha≤2）")}");
        return (cleaned.Bytes, cleaned.Ext);
    }

    /// <summary>把任务相位同步成厂商上报的相位(排队中/生成中):只在相位变化时落盘+广播,避免每 2s 刷盘刷 SSE。</summary>
    void SyncPhase(GenerateTask task, TaskStatus phase, string providerTaskId)
    {
        if (task.Status == phase) return;
        if (phase == TaskStatus.Pending) task.MarkPending();
        else if (phase == TaskStatus.Running) task.MarkRunning();
        else return;
        Persist(task);
        _events?.Publish("tasks", null, task.Record?.ScreenId, taskId: task.TaskId);
        PipeLog.Info(Module, $"{task.TaskId} 厂商相位 → {(phase == TaskStatus.Pending ? "排队中" : "生成中")} providerTaskId={providerTaskId}");
    }

    void MarkDone(GenerateTask task, GenerateRecord rec, bool resumed)
    {
        task.MarkDone(rec);
        Persist(task);
        _events?.Publish("tasks", null, rec.ScreenId, taskId: task.TaskId);
        RaiseTaskSettled(task.TaskId, rec);
        Settle();
        CompleteWaiters(task.TaskId);
        var elapsed = rec.FinishedAt.HasValue ? rec.FinishedAt.Value - rec.CreatedAt : TimeSpan.Zero;
        var cost = rec.CostAmount.HasValue
            ? $"，消耗 {rec.CostAmount.Value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} {rec.CostUnit ?? ""}".TrimEnd()
            : "";
        PipeLog.Info(Module, $"{task.TaskId} 完成{(resumed ? "（重启续跑）" : "")}，耗时 {elapsed.TotalSeconds:F1}s，产物 {rec.ResultVariantIds.Length} 个{cost}");
    }

    void MarkFailed(GenerateTask task, Exception ex)
    {
        // 外层 .NET 通用语没信息量，落盘/广播带内层链（断连/超时/SSL 真实原因）
        var msg = ErrorText.Chain(ex);
        if (task.Record != null) { task.Record.Error = msg; task.Record.FinishedAt = DateTime.UtcNow; }
        task.MarkFailed(msg);
        Persist(task);
        _events?.Publish("tasks", null, task.Record?.ScreenId, taskId: task.TaskId);
        RaiseTaskSettled(task.TaskId, task.Record);
        Settle();
        CompleteWaiters(task.TaskId);
        PipeLog.Error(Module, $"{task.TaskId} 失败: {ex.Message}", ex);
    }

    void MarkCancelled(GenerateTask task)
    {
        if (task.Record != null) task.Record.FinishedAt = DateTime.UtcNow;
        task.MarkCancelled();
        Persist(task);
        _events?.Publish("tasks", null, task.Record?.ScreenId, taskId: task.TaskId);
        RaiseTaskSettled(task.TaskId, task.Record);
        Settle();
        CompleteWaiters(task.TaskId);
        PipeLog.Info(Module, $"{task.TaskId} 已取消");
    }

    /// <summary>终态订阅方逐个调用；单个订阅方抛异常只记 ERROR 日志，不影响终态流程与其它订阅方。</summary>
    void RaiseTaskSettled(string taskId, GenerateRecord? rec)
    {
        var handler = TaskSettled;
        if (rec == null || handler == null) return;
        foreach (var d in handler.GetInvocationList())
        {
            try { ((Action<GenerateRecord>)d)(rec); }
            catch (Exception ex) { PipeLog.Error(Module, $"{taskId} 终态订阅方异常: {ex.Message}", ex); }
        }
    }

    /// <summary>唤醒等着这个任务的调用方（WaitForCompletionAsync）。没有等待者就什么都不做。</summary>
    void CompleteWaiters(string taskId)
    {
        if (_waiters.TryRemove(taskId, out var tcs))
            tcs.TrySetResult(true);
    }

    static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";
}
