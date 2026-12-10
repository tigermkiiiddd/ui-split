using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Providers;
using ErrorText = SpritePipeline.Core.Logging.ErrorText;

namespace SpritePipeline.Core.Agent;

/// <summary>
/// 多模态 ReAct 循环（ui-split 裁剪版）：tool chat → 执行工具 → 追加结果 → 直至最终文本或步数上限。
/// 驱动模型 = 显式传入 / 设置页「默认文本模型」（唯一解析入口 ProviderModelResolver.ResolveConfiguredText），
/// 不再有硬编码兜底常量。消息序列由会话 LLM 日志（append-only）原样回放驱动，本轮新消息经 OnLlmAppend 落日志。
/// 无子代理 / 无压力压缩（会话短）：实测 usage 超上下文上限 = 明确报错指向开新会话（老口径）。
/// 工艺知识走 skill：目录（name+description）随 system 常驻，正文 activate_skill 现读，ref 细则 list/read_skill_ref。
/// 看图：工具把 data URI 排队，工具组闭合后追加为 image_url 多模态 user 消息（无图床）。
/// </summary>
public sealed class ReActRunner
{
    public const int DefaultMaxSteps = 99;

    /// <summary>网关错误伪装成答复（见 IsErrorArtifact）时，同一步最多重发次数。</summary>
    const int MaxArtifactRetries = 2;
    /// <summary>网关截断半截工具调用（HTTP 500 parse_error）的重发修补上限。</summary>
    const int MaxTruncRetries = 2;
    /// <summary>实测 prompt tokens 超过上下文上限此比例即触发全量压力压缩（marker 遮蔽）。</summary>
    internal const double CompactTriggerRatio = 0.8;
    /// <summary>网关 400（上下文超限被拒）时「压缩后重发」的兜底上限。</summary>
    const int MaxOverflowCompactions = 2;
    const string OutputLimitReasoningNotice =
        "[系统提示] 思考已达到单次输出上限。停止继续展开思考，直接给出最终答案。";
    const string OutputLimitContinuationPrompt =
        "[系统] 上一条 assistant 回复因单次输出上限被强制收束；已生成的思考与正文均已保留。"
        + "不要重新展开思考，直接给出最终答案，答案必须完整；若必须调用工具，只生成本次必需且能够完整结束的较小调用。";
    const string UserInterruptedReasoningNotice =
        "[系统提示] 用户主动中断了本轮输出——这大概率表示对当前思路或做法不满。保留此前已完成的思考与正文，停止当前展开；"
        + "下一轮先反思当前策略是否走偏、是否应该换思路，再按用户下一条要求行动，禁止不加反思地原样重推。";

    /// <summary>llama.cpp 等网关把「生成被中断于半截 tool_call JSON」包成 HTTP 500 的特征（parse_error + missing closing quote）。</summary>
    static bool IsToolCallTruncation(Exception ex) =>
        ex is InvalidOperationException ioe
        && ioe.Message.Contains("ToolChat HTTP 5", StringComparison.Ordinal)
        && ioe.Message.Contains("Failed to parse tool call arguments", StringComparison.Ordinal);

    /// <summary>网关 400 响应体里「上下文超限」类特征。各网关措辞不一（OpenAI/Anthropic/中转站）。</summary>
    static readonly string[] Overflow400Markers =
    {
        "maximum context length", "context length", "context window",
        "prompt is too long", "too many tokens", "token limit", "exceeds the context",
        "上下文长度", "上下文超", "超出上下文", "上下文过长", "输入过长", "超过长度", "超限",
    };

    /// <summary>网关 400 且响应体命中上下文超限特征 = 会话历史超限。ui-split 不做压缩：明确报错指向开新会话。</summary>
    static bool IsContextOverflow(Exception ex) =>
        ex is InvalidOperationException ioe
        && ioe.Message.Contains("ToolChat HTTP 400", StringComparison.Ordinal)
        && Overflow400Markers.Any(m => ioe.Message.Contains(m, StringComparison.OrdinalIgnoreCase));

    readonly OpenAiToolChatClient _chat;
    readonly AgentTools _tools;
    readonly ProviderConfigBundle _config;
    readonly string _systemPrompt;
    readonly object[] _toolsSchema;
    readonly int _maxSteps;
    readonly int _replyCharLimit;

    /// <summary>
    /// 本 run 的 env 视图工厂（宿主按请求装配；null = 直接用 bundle.Env）：
    /// 创空间多租户下宿主把「访客魔搭 token（OAuth）&gt; 手动会话键 &gt; .env」的组合视图交给这里
    /// （ModelScopeSessions.ComposeVisitorEnvAsync），agent 的文本模型调用按访客自己的 token 计费。
    /// 每 run 取一次（loop 前已 await），key 值不进日志。
    /// </summary>
    public Func<CancellationToken, Task<IReadOnlyDictionary<string, string>>>? EnvFactoryAsync { get; set; }

    /// <summary>Qwen3.8 专属回复纪律（软约束提示词）：该模型思考冗长、复读倾向强，命中时追加到 system prompt 末尾。</summary>
    internal const string Qwen38DisciplinePrompt =
        "【回复纪律】直接给结论或直接行动：禁止复述、转述、总结用户的问题和已经给出的上下文；禁止「让我来分析一下」「好的，我明白了」这类空泛开场。需要让用户知道下一步时，用一句事实性的进度说明，不重复上下文，也不把必要的工具调用说明当作空泛旁白。"
        + "思考只在必要处进行：每个决策点验证一遍关键假设即可，禁止对已确认的事项反复推敲，禁止换个说法重新推导同一结论。"
        + "方案失败时换思路，禁止以相同理由原样重试；证据已足够时立即给出最终答案或工具调用，不再补充多余解释。";

    internal static string Qwen38DisciplineSuffix(string? modelId) =>
        modelId != null && modelId.Contains("qwen3.8", StringComparison.OrdinalIgnoreCase)
            ? Qwen38DisciplinePrompt
            : "";

    public ReActRunner(
        OpenAiToolChatClient chat,
        AgentTools tools,
        ProviderConfigBundle config,
        AgentRunConfig? runConfig = null,
        AgentSkillCatalog? skills = null)
    {
        _chat = chat ?? throw new ArgumentNullException(nameof(chat));
        _tools = tools ?? throw new ArgumentNullException(nameof(tools));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _maxSteps = runConfig?.MaxSteps > 0 ? runConfig.MaxSteps : DefaultMaxSteps;
        _replyCharLimit = runConfig?.ReplyCharLimit ?? 0;
        // skill 正文不进 system：Compose 只拼常驻底线 + 目录（name/description），
        // 工艺细则由 agent 自己 activate_skill / read_skill_ref 现读（前缀缓存稳定，按 run 装配一次）。
        _systemPrompt = AgentSystemPrompt.Compose(
            skills ?? new AgentSkillCatalog(Array.Empty<AgentSkill>()),
            runConfig?.ContentDirect ?? true);
        // 全部工具 schema 进程级缓存单例：每轮请求 tools 数组字节稳定，KV 前缀缓存友好。
        _toolsSchema = AgentToolSchema.Build();
    }

    public async Task<ReActResult> RunAsync(
        ReActRequest request,
        CancellationToken ct = default,
        Action<ReActStep>? onStep = null,
        Action<AgentTokenDelta>? onToken = null)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (string.IsNullOrWhiteSpace(request.ScreenId))
            throw new ArgumentException("screenId required", nameof(request));
        if (string.IsNullOrWhiteSpace(request.Message))
            throw new ArgumentException("message required", nameof(request));

        // 模型解析唯一入口：显式 request.ProviderId/ModelId 优先，缺省 = 设置页默认文本模型；无兜底常量。
        var (provider, model, gateErr) = _config.ResolveConfiguredText(request.ProviderId, request.ModelId);
        if (gateErr != null)
            return Fail(gateErr);
        return await RunCoreAsync(request, provider!, model!, ct, onStep, onToken);
    }

    async Task<ReActResult> RunCoreAsync(
        ReActRequest request, Provider provider, ProviderModel model,
        CancellationToken ct = default,
        Action<ReActStep>? onStep = null,
        Action<AgentTokenDelta>? onToken = null)
    {
        // 凭据解析顺序（创空间多租户）：访客魔搭 token（OAuth）> 手动会话键 > .env——工厂由宿主按请求装配，
        // 每 run 取一次；未装配 = 纯 .env（自托管零变化）。
        IReadOnlyDictionary<string, string> env;
        try
        {
            env = EnvFactoryAsync != null
                ? await EnvFactoryAsync(ct)
                : _config.Env;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            PipeLog.Error("ReAct", $"凭据解析失败: {ex.Message}");
            return Fail(ex.Message);
        }

        var (secret, secretErr) = ResolveSecret(provider, env);
        if (secretErr != null)
            return Fail(secretErr);

        _tools.ScreenId = request.ScreenId;
        _tools.RunId = request.RunId;
        _tools.InlineNodeMedia = true;

        var maxSteps = request.MaxSteps > 0 ? request.MaxSteps : _maxSteps;
        // 消息序列 = system + 会话 LLM 日志原样回放（与上一轮请求前缀一致，KV 缓存可续），
        // 本轮新增消息继续追加。禁止在此重建/裁剪/摘要历史（append-only）。
        var messages = new List<ToolChatMessage>
        {
            ToolChatMessage.System(_systemPrompt + Qwen38DisciplineSuffix(model.Id)),
        };
        var absIdx = new List<int> { -1 };
        var historyList = request.LlmHistory ?? new List<AgentLlmMessage>();
        var historySources = request.LlmHistorySources;
        for (var i = 0; i < historyList.Count; i++)
        {
            messages.Add(FromLog(SanitizeLogEntry(historyList[i])));
            absIdx.Add(historySources != null && i < historySources.Count ? historySources[i] : i);
        }
        var newLlm = 0;
        void TrackOnly(AgentLlmMessage entry)   // 落 LLM 轨但不进本轮 messages（终稿）
        {
            entry.RunId = request.RunId;
            newLlm++;
            request.OnLlmAppend?.Invoke(entry);
        }
        void AddMsg(ToolChatMessage m, AgentLlmMessage entry)   // 进本轮 messages + 落 LLM 轨
        {
            var srcIndex = request.LlmLogBaseCount + newLlm;
            messages.Add(m);
            absIdx.Add(srcIndex);
            TrackOnly(entry);
        }
        if (request.AppendUserTurn)
        {
            AddMsg(ToolChatMessage.User(request.Message), ToLog(ToolChatMessage.User(request.Message), request.UserDisplayId));
        }

        var steps = new List<ReActStep>();
        var swAll = Stopwatch.StartNew();
        var artifactRetries = 0;
        var outputLimitContinuationPending = false;
        var forceDirectAnswer = false;
        var extraContinuationSteps = 0;
        // 最近一次 LLM 调用上报的 usage（最新一次调用即完整前缀的口径；流式含 usage chunk 才有）
        ToolChatUsage? latestUsage = null;
        long? lastRealPrompt = request.LastRealPromptTokens;
        var tokenScale = 1.0;
        string? compactionFailure = null;
        var reasoningEffort = ResolveReasoningEffort(request.ReasoningEffort, model.Capabilities.ReasoningEffort, model.Capabilities.ReasoningEffortOptions);
        PipeLog.Info("ReAct", $"开始 screen={request.ScreenId} model={provider.ProviderId}/{model.Id} maxSteps={maxSteps} reasoning={reasoningEffort ?? "off"}");

        void Emit(ReActStep step)
        {
            steps.Add(step);
            try { onStep?.Invoke(step); }
            catch (Exception ex) { PipeLog.Warn("ReAct", $"onStep 回调异常: {ex.Message}"); }
        }

        void EmitToken(AgentTokenDelta delta)
        {
            try { onToken?.Invoke(delta); }
            catch (Exception ex) { PipeLog.Warn("ReAct", $"onToken 回调异常: {ex.Message}"); }
        }

        var compactionService = new AgentHistoryCompactionService(
            (compactRequest, compactProvider, compactSecret, compactCt) =>
                _chat.ChatStreamingAsync(compactRequest, compactProvider.BaseUrl, compactSecret.ApiKey, _ => { }, compactCt, null, compactProvider.ExtraHeaders));

        async Task<bool> TryCompactHistoryAsync(int ctxLimit, int step, CancellationToken compactCt)
        {
            compactionFailure = null;
            var result = await compactionService.CompactAsync(new AgentHistoryCompactionService.Request
            {
                Messages = messages,
                SourceIndexes = absIdx,
                Provider = provider!,
                Model = model!,
                Secret = secret!,
                ContextLimit = ctxLimit,
                TokenScale = tokenScale,
                LlmLogNextIndex = request.LlmLogBaseCount + newLlm,
                Step = step,
                MarkerRunId = request.RunId ?? "",
                AppendMarker = entry =>
                {
                    var sourceIndex = request.LlmLogBaseCount + newLlm;
                    TrackOnly(entry);
                    return sourceIndex;
                },
                OnStep = Emit,
            }, compactCt);
            if (result.Compacted)
            {
                lastRealPrompt = null;
                return true;
            }
            compactionFailure = result.Error;
            return false;
        }

        var truncRetries = 0;
        var overflowCompactions = 0;
        for (var step = 1; step <= maxSteps + extraContinuationSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            // 压力压缩：API 实测 usage 超过上限 80% 即全量压缩为 append-only marker，原始历史不删改。
            var ctxLimit = model.Capabilities.MaxContextTokens;
            if (ctxLimit > 0 && lastRealPrompt is long measuredPrompt && measuredPrompt > ctxLimit * CompactTriggerRatio)
            {
                if (!await TryCompactHistoryAsync(ctxLimit, step, ct))
                {
                    PipeLog.Error("ReAct", $"step={step} 实测 prompt={measuredPrompt} 超过压缩线且压缩未完成");
                    return new ReActResult
                    {
                        Ok = false,
                        Error = compactionFailure == null
                            ? $"会话历史已超过压缩线（{measuredPrompt}/{ctxLimit} tokens），但没有可用的压缩结果。原始历史已完整保留，请新建会话继续。"
                            : $"会话历史需要压缩，但自动压缩未完成（{compactionFailure}）。原始历史已完整保留，请重跑继续。",
                        Steps = steps,
                        Usage = latestUsage,
                    };
                }
            }
            var sw = Stopwatch.StartNew();
            ToolChatResult chat;
            // 提到 try 外：中断时 catch 需要读已流出的半截内容（保留进展示轨）
            var contentAcc = new StringBuilder();
            var reasoningAcc = new StringBuilder();
            try
            {
                chat = await _chat.ChatStreamingAsync(new ToolChatRequest
                {
                    Model = model.Id,
                    Messages = messages,
                    Tools = _toolsSchema,
                    ToolChoice = "auto",
                    MaxTokens = model.Capabilities.MaxOutputTokens > 0
                        ? model.Capabilities.MaxOutputTokens
                        : null,
                    // llama.cpp 明确认 reasoning_effort=none；其它 OpenAI 兼容网关未必接受该枚举，
                    // 仍靠紧随其后的系统提示要求直接作答。
                    ReasoningEffort = forceDirectAnswer ? "none" : reasoningEffort,
                }, provider.BaseUrl, secret!.ApiKey, delta =>
                {
                    if (!string.IsNullOrEmpty(delta.ContentDelta))
                        contentAcc.Append(delta.ContentDelta);
                    if (!string.IsNullOrEmpty(delta.ReasoningDelta))
                        reasoningAcc.Append(delta.ReasoningDelta);
                    EmitToken(new AgentTokenDelta
                    {
                        Step = step,
                        ContentDelta = delta.ContentDelta,
                        ReasoningDelta = delta.ReasoningDelta,
                    });
                }, ct, attemptNo =>
                {
                    // 断流自动重发的第 2+ 次尝试：作废该步已漏出的半截增量——
                    // 流外信号让前端清空重计，本地累计器同步清空（防止"无正文尝试"把残骸回填成 Content）；
                    // 同时透出可见提示，重试对用户不静默
                    if (attemptNo > 1)
                    {
                        contentAcc.Clear();
                        reasoningAcc.Clear();
                        EmitToken(new AgentTokenDelta
                        {
                            Step = step,
                            ResetStream = true,
                            Notice = $"连接中断，第 {attemptNo - 1} 次自动重试中……（此前半截内容已作废）",
                        });
                    }
                }, provider.ExtraHeaders);
                if (chat.Usage != null)
                {
                    latestUsage = chat.Usage;
                    try { request.OnUsage?.Invoke(chat.Usage, model.Capabilities.MaxContextTokens); }
                    catch (Exception ex) { PipeLog.Warn("ReAct", $"usage 回调异常: {ex.Message}"); }
                    // 实测锚点按步刷新：本次 usage.prompt_tokens = 本发完整前缀的真实大小
                    lastRealPrompt = chat.Usage.PromptTokens;
                    var estPrompt = EstimatePromptTokens(messages);
                    if (estPrompt > 0 && chat.Usage.PromptTokens > 0)
                        tokenScale = Math.Clamp((double)chat.Usage.PromptTokens / estPrompt, 0.5, 6.0);
                }
                // 把流式累计结果回填（防 provider 不按规范在 delta 里给全量）
                if (string.IsNullOrEmpty(chat.Content) && contentAcc.Length > 0)
                    chat.Content = contentAcc.ToString();
                if (string.IsNullOrEmpty(chat.ReasoningContent) && reasoningAcc.Length > 0)
                    chat.ReasoningContent = reasoningAcc.ToString();
                // 防御网：取消即取消。provider 形态各异，取消竞态下仍可能正常返回；
                // 若放行，纯思考半截（正文空）会被当成「空答复」重发（半截思考丢弃），
                // 半截正文会被当成完整终稿。就势抛给下方取消修补通道按中断保留。
                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 用户中断：真实流出的正文/思考补齐思考边界后同时保留到展示轨与 LLM 轨；
                // 半截 tool_call 参数仍不落轨（回放会毒化历史），[系统] user 注记由宿主补。
                PipeLog.Warn("ReAct", $"step={step} 运行被中断（流式中断于半截回复，content={contentAcc.Length} 字符）");
                ToolChatMessage? partial = null;
                if (contentAcc.Length > 0 || reasoningAcc.Length > 0)
                {
                    partial = CompleteInterruptedAssistant(
                        contentAcc.Length > 0 ? contentAcc.ToString() : null,
                        reasoningAcc.Length > 0 ? reasoningAcc.ToString() : null,
                        UserInterruptedReasoningNotice);
                    TrackOnly(ToLog(partial, null));
                }
                return new ReActResult
                {
                    Ok = false,
                    Cancelled = true,
                    PartialContent = partial?.Content as string,
                    PartialReasoning = partial?.ReasoningContent,
                    Steps = steps,
                };
            }
            catch (Exception ex) when (IsToolCallTruncation(ex) && truncRetries < MaxTruncRetries)
            {
                // 网关把「生成被中断于半截 tool_call JSON」包成 HTTP 500：按中断修补——重发本步
                // 让模型重新生成（与空答复/网关伪装答复同一重发口径），不按失败终局。
                truncRetries++;
                PipeLog.Warn("ReAct", $"step={step} 网关截断工具调用参数，重发本步 attempt={truncRetries}/{MaxTruncRetries}: {Trunc(ex.Message, 140)}");
                step--;
                continue;
            }
            catch (Exception ex) when (IsToolCallTruncation(ex))
            {
                return new ReActResult
                {
                    Ok = false,
                    Cancelled = true,
                    Error = "生成超出单次回复上限，工具调用参数被截断（已自动重发 " + MaxTruncRetries + " 次未果）",
                    Steps = steps,
                };
            }
            catch (Exception ex) when (IsContextOverflow(ex) && overflowCompactions < MaxOverflowCompactions)
            {
                // 网关 400（上下文超限被拒）：就地全量压力压缩后重发本步。
                overflowCompactions++;
                PipeLog.Warn("ReAct", $"step={step} 网关 400 上下文超限，压力压缩后重发 attempt={overflowCompactions}/{MaxOverflowCompactions}: {Trunc(ex.Message, 160)}");
                if (await TryCompactHistoryAsync(ctxLimit, step, ct))
                {
                    step--;
                    continue;
                }
                PipeLog.Error("ReAct", $"step={step} 网关 400 且压缩不出空间: {Trunc(ex.Message, 160)}");
                return new ReActResult
                {
                    Ok = false,
                    Error = ErrorText.Chain(ex) + "（会话超上下文且压缩不出空间，请新建会话继续）",
                    Steps = steps,
                    Usage = latestUsage,
                };
            }
            catch (Exception ex) when (IsContextOverflow(ex))
            {
                PipeLog.Error("ReAct", $"step={step} 网关 400 上下文超限（已达压缩重发上限）: {Trunc(ex.Message, 160)}");
                return new ReActResult
                {
                    Ok = false,
                    Error = ErrorText.Chain(ex) + "（会话超上下文：历史已完整保留，请新建会话继续）",
                    Steps = steps,
                    Usage = latestUsage,
                };
            }
            catch (Exception ex)
            {
                PipeLog.Error("ReAct", $"LLM 调用失败 step={step}: {ex.Message}", ex);
                return new ReActResult
                {
                    Ok = false,
                    // 外层 .NET 通用语没信息量，必须带内层链（断连/超时/SSL 真实原因）
                    Error = ErrorText.Chain(ex),
                    Steps = steps,
                };
            }

            PipeLog.Info("ReAct",
                $"step={step} finish={chat.FinishReason} tools={chat.ToolCalls.Count} contentLen={chat.Content?.Length ?? 0} reasoningLen={chat.ReasoningContent?.Length ?? 0} {sw.ElapsedMilliseconds}ms");
            if (chat.Usage != null)
                PipeLog.Info("ReAct",
                    $"step={step} usage prompt={chat.Usage.PromptTokens} completion={chat.Usage.CompletionTokens} cached={chat.Usage.CachedTokens} reasoningTokens={chat.Usage.ReasoningTokens}");

            if (string.Equals(chat.FinishReason, "length", StringComparison.OrdinalIgnoreCase))
            {
                // 单次输出上限不是上下文上限。保留真实的半截 assistant，补齐 reasoning/<think>
                // 边界，再注入 user 角色系统提示，下一轮关闭 reasoning 强制直接完成答案。
                var partial = CompleteInterruptedAssistant(chat.Content, chat.ReasoningContent, OutputLimitReasoningNotice);
                AddMsg(partial, ToLog(partial, null));
                Emit(new ReActStep
                {
                    Index = step,
                    Kind = "thought",
                    Content = partial.Content as string,
                    Reasoning = partial.ReasoningContent,
                    FinishReason = chat.FinishReason,
                    UsagePromptTokens = chat.Usage?.PromptTokens,
                    UsageCompletionTokens = chat.Usage?.CompletionTokens,
                    UsageCachedTokens = chat.Usage?.CachedTokens,
                });
                if (outputLimitContinuationPending)
                {
                    PipeLog.Error("ReAct", $"step={step} 强制直接续答仍达到单次输出上限");
                    return new ReActResult
                    {
                        Ok = false,
                        Error = "模型连续两次达到单次输出上限；已生成的思考与正文均已保留。",
                        Steps = steps,
                        Usage = chat.Usage ?? latestUsage,
                    };
                }
                AddMsg(ToolChatMessage.User(OutputLimitContinuationPrompt), new AgentLlmMessage
                {
                    Role = "user",
                    Content = OutputLimitContinuationPrompt,
                });
                outputLimitContinuationPending = true;
                forceDirectAnswer = true;
                extraContinuationSteps++;
                PipeLog.Warn("ReAct", $"step={step} 单次输出达到上限，已保留半截并强制续答一次");
                continue;
            }
            outputLimitContinuationPending = false;
            forceDirectAnswer = false;

            // 网关把上游读流错误伪装成 assistant 文本（HTTP 200 + finish=stop）：重发本步，不当作答复。
            // 空答复（无 tool_calls 且 content 全空）同理——多为网关/模型抖动，空 assistant 落历史会污染回放。
            if (chat.ToolCalls.Count == 0 && (IsErrorArtifact(chat.Content) || string.IsNullOrWhiteSpace(chat.Content)))
            {
                var empty = !IsErrorArtifact(chat.Content);
                if (artifactRetries < MaxArtifactRetries)
                {
                    artifactRetries++;
                    PipeLog.Warn("ReAct", empty
                        ? $"step={step} 模型返回空答复，重发本步 attempt={artifactRetries}/{MaxArtifactRetries}"
                        : $"step={step} 网关错误伪装成答复（{Trunc(chat.Content ?? "", 80)}），重发本步 attempt={artifactRetries}/{MaxArtifactRetries}");
                    step--;
                    continue;
                }
                if (empty)
                {
                    PipeLog.Error("ReAct", $"step={step} 模型连续返回空答复，重试 {MaxArtifactRetries} 次耗尽");
                    return new ReActResult
                    {
                        Ok = false,
                        Error = $"模型连续返回空答复（已自动重试 {MaxArtifactRetries} 次，请稍后重发）",
                        Steps = steps,
                    };
                }
                PipeLog.Error("ReAct", $"step={step} 网关错误伪装成答复，重试 {MaxArtifactRetries} 次耗尽: {Trunc(chat.Content ?? "", 120)}");
                return new ReActResult
                {
                    Ok = false,
                    Error = $"模型网关异常：{(chat.Content ?? "").Trim()}（已自动重试 {MaxArtifactRetries} 次，请稍后重发）",
                    Steps = steps,
                };
            }

            if (chat.ToolCalls.Count == 0)
            {
                var reply = chat.Content?.Trim() ?? "";
                if (_replyCharLimit > 0 && reply.Length > _replyCharLimit)
                {
                    // 回帖截断是展示轨口径：LLM 轨存全文（append-only），展示卡带截断注记。
                    TrackOnly(new AgentLlmMessage { Role = "assistant", Content = reply });
                    var shown = reply[.._replyCharLimit] + "…";
                    Emit(new ReActStep
                    {
                        Index = step,
                        Kind = "final",
                        Content = shown,
                        Reasoning = chat.ReasoningContent,
                        FinishReason = chat.FinishReason,
                        UsagePromptTokens = chat.Usage?.PromptTokens,
                        UsageCompletionTokens = chat.Usage?.CompletionTokens,
                        UsageCachedTokens = chat.Usage?.CachedTokens,
                    });
                    PipeLog.Info("ReAct", $"完成 steps={step} total={swAll.ElapsedMilliseconds}ms（回帖 {reply.Length} 字符截断至 {_replyCharLimit}）");
                    return new ReActResult
                    {
                        Ok = true,
                        Reply = shown,
                        ReasoningContent = chat.ReasoningContent,
                        Steps = steps,
                        Usage = chat.Usage ?? latestUsage,
                    };
                }
                // 终稿入日志（不进本轮 messages——本轮已结束；下一轮回放时即在前缀里）
                TrackOnly(new AgentLlmMessage { Role = "assistant", Content = reply });
                Emit(new ReActStep
                {
                    Index = step,
                    Kind = "final",
                    Content = reply,
                    Reasoning = chat.ReasoningContent,
                    FinishReason = chat.FinishReason,
                    UsagePromptTokens = chat.Usage?.PromptTokens,
                    UsageCompletionTokens = chat.Usage?.CompletionTokens,
                    UsageCachedTokens = chat.Usage?.CachedTokens,
                });
                PipeLog.Info("ReAct", $"完成 steps={step} total={swAll.ElapsedMilliseconds}ms");
                return new ReActResult
                {
                    Ok = true,
                    Reply = reply,
                    ReasoningContent = chat.ReasoningContent,
                    Steps = steps,
                    Usage = chat.Usage ?? latestUsage,
                };
            }

            var askCall = chat.ToolCalls.FirstOrDefault(tc => tc.Name == "ask_user");
            // assistant 在 tool_calls 前带的说明文字 / 本轮思考都要透出来（各自落盘成卡）。
            // ask_user 轮不豁免：说明文字（为什么问、看到了什么）是用户理解提问面板的前提。
            if (!string.IsNullOrWhiteSpace(chat.Content) || !string.IsNullOrWhiteSpace(chat.ReasoningContent))
            {
                Emit(new ReActStep
                {
                    Index = step,
                    Kind = "thought",
                    Content = chat.Content?.Trim(),
                    Reasoning = chat.ReasoningContent,
                    FinishReason = chat.FinishReason,
                    UsagePromptTokens = chat.Usage?.PromptTokens,
                    UsageCompletionTokens = chat.Usage?.CompletionTokens,
                    UsageCachedTokens = chat.Usage?.CachedTokens,
                });
            }

            // 写入把关：生成被切断时网关可能流出半截参数 JSON，落轨前先闭合修补——
            // 坏参数一旦入轨，之后每轮回放都被网关校验打回（会话锁死）。修不好以 "{}" 顶位保格式完整。
            foreach (var tc in chat.ToolCalls)
            {
                if (JsonRepair.IsValid(tc.Arguments)) continue;
                var before = tc.Arguments;
                tc.Arguments = JsonRepair.CloseTruncated(tc.Arguments) ?? "{}";
                PipeLog.Warn("ReAct", $"tool_call 参数残缺已修补 name={tc.Name} {before?.Length ?? 0} → {tc.Arguments.Length} 字符");
            }

            // thinking 模式网关（deepseek 等）要求带 tool_calls 的 assistant 必须把 reasoning_content 原样回传，否则 400；
            // 内存消息与 LLM 日志同步保真，回放时才不丢。
            var assistantMsg = ToolChatMessage.Assistant(chat.Content, chat.ToolCalls);
            assistantMsg.ReasoningContent = chat.ReasoningContent;
            AddMsg(assistantMsg, new AgentLlmMessage
            {
                Role = "assistant",
                Content = chat.Content,
                ReasoningContent = chat.ReasoningContent,
                ToolCalls = chat.ToolCalls is { Count: > 0 } ? new List<ToolCallDto>(chat.ToolCalls) : null,
            });
            // ask_user 是硬交互边界：一份 questions[] 承载本批全部问题；同轮任何其它工具
            //（含第二个 ask_user）都不执行。
            // 仍为被拦截的调用补 tool 结果，保证 LLM 日志里的 tool_call 组完整，下一轮可原样回放。
            AgentAskPrompt? pendingAsk = null;
            // 看图附图消息暂存到工具组闭合后统一落——网关要求 assistant 的全部 tool 结果
            // 连续紧跟（中间插 user 即 400 insufficient tool messages），多调用轮里不能现场插。
            var deferredAttaches = new List<List<object>>();
            var toolIdx = -1;
            foreach (var tc in chat.ToolCalls)
            {
                toolIdx++;
                if (ct.IsCancellationRequested)
                    ct.ThrowIfCancellationRequested();
                PipeLog.Info("ReAct", $"执行工具 step={step} name={tc.Name} id={tc.Id}");
                string resultText;
                if (askCall != null && tc.Id != askCall.Id)
                {
                    resultText = "{\"ok\":false,\"error\":\"TOOL_NOT_STARTED: ask_user 必须单独调用；本轮其他工具已被运行时拦截\"}";
                    PipeLog.Warn("ReAct", $"ask_user 同轮工具被拦截 name={tc.Name} id={tc.Id}");
                }
                else try
                {
                    resultText = await _tools.ExecuteAsync(tc.Name, tc.Arguments, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // 工具执行中被中断：assistant+tool_call 可能已入 LLM 轨（装载时 TOOL_NOT_STARTED
                    // 机制兜底补结果），运行按中断终局返回，不按异常炸掉。
                    return new ReActResult
                    {
                        Ok = false,
                        Cancelled = true,
                        Steps = steps,
                        Usage = latestUsage,
                    };
                }
                catch (Exception ex)
                {
                    resultText = $"{{\"ok\":false,\"error\":{JsonEscape(ex.Message)}}}";
                    PipeLog.Error("ReAct", $"工具异常 name={tc.Name}: {ex.Message}", ex);
                }

                Emit(new ReActStep
                {
                    Index = step,
                    Kind = "tool",
                    ToolName = tc.Name,
                    ToolCallId = tc.Id,
                    Arguments = tc.Arguments,
                    Result = Trunc(resultText, 2000),
                    FinishReason = chat.FinishReason,
                });
                AddMsg(ToolChatMessage.Tool(tc.Id, resultText), new AgentLlmMessage { Role = "tool", Content = resultText, ToolCallId = tc.Id });
                if (tc.Name == "ask_user" && (askCall == null || tc.Id == askCall.Id))
                    pendingAsk = TryParseAskResult(resultText);
                // 看图类工具（ui_split_view）把要给模型看的图排进 AgentTools 的待送队列；
                // 这里**每个工具调用后都取一次**，工具组闭合后统一追加 image_url 多模态消息。
                var pendingMedia = _tools.DrainPendingMedia();
                if (pendingMedia.Length > 0)
                {
                    var marker = $"（上面 {pendingMedia.Length} 张图是刚才 {tc.Name} 里看图工具返回的画面，按调用顺序排列，请查看后继续。）";
                    var mediaParts = new List<object>
                    {
                        new Dictionary<string, object> { ["type"] = "text", ["text"] = marker },
                    };
                    mediaParts.AddRange(pendingMedia);
                    PipeLog.Info("ReAct", $"step={step} {tc.Name} 附图: {pendingMedia.Length} 张");
                    deferredAttaches.Add(mediaParts);
                }
            }
            // 工具组已闭合（全部 tool 结果连续紧跟 assistant），附图消息此刻落队尾。
            foreach (var parts in deferredAttaches)
                AddMsg(ToolChatMessage.UserMultimodal(parts), new AgentLlmMessage { Role = "user", Content = parts });
            if (pendingAsk != null)
            {
                var reply = $"请完成以下 {pendingAsk.Questions.Count} 个问题。";
                // ask_user 的工具组已经完整落轨；补一条 assistant 提示作为下一轮批量回答的直接语境。
                TrackOnly(new AgentLlmMessage { Role = "assistant", Content = reply });
                Emit(new ReActStep
                {
                    Index = step,
                    Kind = "final",
                    Content = reply,
                    Reasoning = chat.ReasoningContent,
                    FinishReason = chat.FinishReason,
                    UsagePromptTokens = chat.Usage?.PromptTokens,
                    UsageCompletionTokens = chat.Usage?.CompletionTokens,
                    UsageCachedTokens = chat.Usage?.CachedTokens,
                });
                PipeLog.Info("ReAct", $"ask_user 暂停 steps={step} questions={pendingAsk.Questions.Count} total={swAll.ElapsedMilliseconds}ms");
                return new ReActResult
                {
                    Ok = true,
                    Reply = reply,
                    ReasoningContent = chat.ReasoningContent,
                    Ask = pendingAsk,
                    Steps = steps,
                    Usage = chat.Usage ?? latestUsage,
                };
            }
        }

        PipeLog.Warn("ReAct", $"达到 maxSteps={maxSteps} total={swAll.ElapsedMilliseconds}ms");
        return new ReActResult
        {
            Ok = false,
            Error = $"达到最大步数 {maxSteps}，未得到最终答复",
            Steps = steps,
        };
    }

    /// <summary>只接受 AgentTools 校验后的 ask_user 成功结果；失败结果留给模型下一步自行修正。</summary>
    static AgentAskPrompt? TryParseAskResult(string resultText)
    {
        try
        {
            var ask = JsonSerializer.Deserialize<AgentAskPrompt>(resultText, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            });
            return ask != null
                && ask.Questions != null
                && ask.Questions.Count > 0
                && ask.Questions.All(q => !string.IsNullOrWhiteSpace(q.Question)
                    && q.Options != null
                    && q.Options.Count is >= 2 and <= 4)
                    ? ask
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 解析本轮 reasoning_effort：requestOverride=null 用模型默认；
    /// "none"/"off"/空串强制关闭；其它值原样下发。
    /// options 非空时（模型声明支持档位，升序）：解析值不在表内则夹到最近档（同距取高档）。
    /// </summary>
    internal static string? ResolveReasoningEffort(string? requestOverride, string? modelDefault, IReadOnlyList<string>? options = null)
    {
        var resolved = ResolveRawEffort(requestOverride, modelDefault);
        if (resolved is not { } v || options is not { Count: > 0 })
            return resolved;

        // 精确命中（不区分大小写，返回表内写法）
        var hit = options.FirstOrDefault(o => string.Equals(o, v, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(hit)) return hit;
        return ClampEffort(v, options);
    }

    static string? ResolveRawEffort(string? requestOverride, string? modelDefault)
    {
        if (requestOverride == null)
            return string.IsNullOrWhiteSpace(modelDefault) ? null : modelDefault.Trim();
        var v = requestOverride.Trim();
        if (v.Length == 0
            || string.Equals(v, "none", StringComparison.OrdinalIgnoreCase)
            || string.Equals(v, "off", StringComparison.OrdinalIgnoreCase)
            || string.Equals(v, "关闭", StringComparison.OrdinalIgnoreCase))
            return null;
        return v;
    }

    /// <summary>全局档位序（升低）：low &lt; medium &lt; high &lt; xhigh。同距取高档——推理宁高勿低。</summary>
    static readonly string[] EffortRank = { "low", "medium", "high", "xhigh" };

    static string ClampEffort(string v, IReadOnlyList<string> options)
    {
        var rank = Array.IndexOf(EffortRank, v.ToLowerInvariant());
        if (rank < 0) return options[0]; // 表外冷词（如 minimal）→ 最低档
        int best = 0, bestDist = int.MaxValue;
        for (var i = 0; i < options.Count; i++)
        {
            var r = Array.IndexOf(EffortRank, options[i].ToLowerInvariant());
            if (r < 0) continue;
            // 距离相同取更高档：升序遍历下用 >= 让高档覆盖低档
            var dist = Math.Abs(r - rank);
            if (dist <= bestDist) { bestDist = dist; best = i; }
        }
        return options[best];
    }

    (ProviderSecret? secret, string? err) ResolveSecret(Provider provider, IReadOnlyDictionary<string, string> env)
    {
        var secret = ProviderConfigLoader.ResolveSecret(provider, env);
        if (secret == null || string.IsNullOrEmpty(secret.ApiKey))
            return (null, $"Provider '{provider.ProviderId}' 未配置 API key（{provider.KeyEnvVar}）：请登录魔搭账号或在设置页「使用我的 Key」保存你自己的 token，或自托管时配置 {provider.KeyEnvVar}");
        return (secret, null);
    }

    /// <summary>
    /// 识别网关把上游读流错误伪装成 assistant 文本的响应（HTTP 200 + finish=stop）。
    /// 命中视为传输失败，不当作答复。
    /// </summary>
    internal static bool IsErrorArtifact(string? content)
    {
        var c = content?.Trim();
        if (string.IsNullOrEmpty(c)) return false;
        return c.StartsWith("[read stream:", StringComparison.OrdinalIgnoreCase)
            || c.Contains("unexpected EOF", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>从会话日志条目原样重建 LLM 消息（保真回放，不改内容）。</summary>
    internal static ToolChatMessage FromLog(AgentLlmMessage m) => new()
    {
        Role = m.Role,
        Content = m.Content,
        ReasoningContent = m.ReasoningContent,
        ToolCallId = m.ToolCallId,
        ToolCalls = m.ToolCalls is { Count: > 0 } ? new List<ToolCallDto>(m.ToolCalls) : null,
    };

    /// <summary>
    /// 回放视图修补：历史 assistant 条目的 tool_call 参数若为残缺 JSON（生成被切断时落轨的半截），
    /// 闭合补全后回放——存储不动（append-only）。修不好的以 "{}" 顶位，保 assistant/tool_call/tool
    /// 三元组格式完整，避免网关对历史参数校验 500 锁死会话。
    /// </summary>
    internal static AgentLlmMessage SanitizeLogEntry(AgentLlmMessage m)
    {
        if (m.ToolCalls is not { Count: > 0 }) return m;
        List<ToolCallDto>? fixedList = null;
        for (var i = 0; i < m.ToolCalls.Count; i++)
        {
            var tc = m.ToolCalls[i];
            if (JsonRepair.IsValid(tc.Arguments)) continue;
            var repaired = JsonRepair.CloseTruncated(tc.Arguments) ?? "{}";
            PipeLog.Warn("ReAct", $"回放修补：历史 tool_call 参数残缺 name={tc.Name} {tc.Arguments?.Length ?? 0} → {repaired.Length} 字符");
            fixedList ??= new List<ToolCallDto>(m.ToolCalls);
            fixedList[i] = new ToolCallDto { Id = tc.Id, Name = tc.Name, Arguments = repaired };
        }
        if (fixedList == null) return m;
        return new AgentLlmMessage
        {
            Role = m.Role,
            Content = m.Content,
            ReasoningContent = m.ReasoningContent,
            ToolCallId = m.ToolCallId,
            ToolCalls = fixedList,
            DisplayId = m.DisplayId,
        };
    }

    /// <summary>把 LLM 消息原样存为会话日志条目。</summary>
    static AgentLlmMessage ToLog(ToolChatMessage m, string? displayId) => new()
    {
        Role = m.Role,
        Content = m.Content,
        ReasoningContent = m.ReasoningContent,
        ToolCallId = m.ToolCallId,
        ToolCalls = m.ToolCalls is { Count: > 0 } ? new List<ToolCallDto>(m.ToolCalls) : null,
        DisplayId = displayId,
    };

    /// <summary>
    /// 把被输出上限或用户停止打断的真实 assistant 片段变成可安全回放的完整消息。
    /// reasoning_content 本身由 chat template 包在 think 边界中；若 provider 把 think 标签混进
    /// content，则只补缺失的闭合标签，不改写已生成正文。
    /// </summary>
    internal static ToolChatMessage CompleteInterruptedAssistant(
        string? content, string? reasoningContent, string notice)
    {
        var fixedContent = CloseOpenThinkTags(content, notice, out var noticeInContent);
        string? fixedReasoning = reasoningContent;
        if (!noticeInContent)
        {
            fixedReasoning = string.IsNullOrWhiteSpace(reasoningContent)
                ? notice
                : CloseOpenThinkTags(reasoningContent!.TrimEnd() + "\n" + notice, "", out _);
        }
        return new ToolChatMessage
        {
            Role = "assistant",
            Content = fixedContent ?? "",
            ReasoningContent = fixedReasoning,
        };
    }

    static string? CloseOpenThinkTags(string? text, string notice, out bool noticeInserted)
    {
        noticeInserted = false;
        if (string.IsNullOrEmpty(text)) return text;
        var opened = CountOccurrences(text, "<think>");
        var closed = CountOccurrences(text, "</think>");
        var missing = opened - closed;
        if (missing <= 0) return text;
        noticeInserted = !string.IsNullOrEmpty(notice);
        var sb = new StringBuilder(text.TrimEnd());
        if (!string.IsNullOrEmpty(notice)) sb.Append('\n').Append(notice);
        for (var i = 0; i < missing; i++) sb.Append("\n</think>");
        return sb.ToString();
    }

    static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var i = 0; (i = text.IndexOf(value, i, StringComparison.OrdinalIgnoreCase)) >= 0; i += value.Length)
            count++;
        return count;
    }

    internal static int EstimatePromptTokens(IReadOnlyList<ToolChatMessage> messages)
    {
        long chars = 0;
        foreach (var m in messages)
        {
            chars += EstimateContentChars(m.Content);
            chars += m.ReasoningContent?.Length ?? 0;
            if (m.ToolCalls != null)
                foreach (var tc in m.ToolCalls)
                    chars += (tc.Name?.Length ?? 0) + (tc.Arguments?.Length ?? 0);
        }
        return (int)(chars / 3);
    }

    static long EstimateContentChars(object? content)
    {
        if (content == null) return 0;
        if (content is string s) return s.Length;
        try { return JsonSerializer.Serialize(content).Length; }
        catch { return 256; }
    }

    static ReActResult Fail(string error) => new()
    {
        Ok = false,
        Error = error,
        Steps = new List<ReActStep>(),
    };

    static string Trunc(string s, int max)
        => string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "…";

    static string JsonEscape(string s)
        => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}

public sealed class ReActRequest
{
    /// <summary>本轮 run 挂的界面 id（工具游标与上下文）。</summary>
    public string ScreenId { get; set; } = "";
    public string Message { get; set; } = "";
    public string? ProviderId { get; set; }
    public string? ModelId { get; set; }
    public int MaxSteps { get; set; }
    /// <summary>
    /// 会话 LLM 消息日志（截至上一轮的全部消息，原样回放作本轮请求前缀）。
    /// null/空 = 首轮。rerun（SkipAppend）时日志末尾已含本轮 user 条目。
    /// </summary>
    public List<AgentLlmMessage>? LlmHistory { get; set; }
    /// <summary>与 LlmHistory 一一对应的 LlmLog 绝对下标（压缩 marker 锚定用）。</summary>
    public List<int>? LlmHistorySources { get; set; }
    /// <summary>本轮开始前 LlmLog 总条数（用于计算新追加条目的绝对下标）。</summary>
    public int LlmLogBaseCount { get; set; }
    /// <summary>true=把 Message 构造成 user 消息追加进请求并落日志（常规轮）；
    /// false=日志末尾已是本轮 user 条目（rerun，不再重复追加）。</summary>
    public bool AppendUserTurn { get; set; } = true;
    /// <summary>本轮 user 条目对应的展示消息 id（会话截断按 user 锚点对位两轨日志）。</summary>
    public string? UserDisplayId { get; set; }
    /// <summary>本轮 runId（落日志排查用）。</summary>
    public string? RunId { get; set; }
    /// <summary>每追加一条 LLM 消息回调一次（宿主落 append-only 会话日志）。</summary>
    public Action<AgentLlmMessage>? OnLlmAppend { get; set; }
    /// <summary>每次主 ReAct LLM API 返回真实 usage 时回调。第二个参数是该模型上下文上限。</summary>
    public Action<ToolChatUsage, int>? OnUsage { get; set; }
    /// <summary>会话上一发成功请求的实测 prompt tokens（API usage，跨 turn 继承）：超上下文上限即明确报错。</summary>
    public long? LastRealPromptTokens { get; set; }
    /// <summary>
    /// 覆盖模型 capabilities.reasoningEffort。
    /// null = 用模型配置；"off" = 强制关闭（请求体不带 reasoning_effort）；
    /// 其它值（none/low/medium/high）原样下发。
    /// </summary>
    public string? ReasoningEffort { get; set; }
}

public sealed class ReActResult
{
    public bool Ok { get; set; }
    /// <summary>运行被中断（用户取消/前端断开/网关截断半截工具调用）：半截正文/思考补齐边界后保留。</summary>
    public bool Cancelled { get; set; }
    /// <summary>中断时已流出的半截正文（展示轨与 LLM 轨保留；半截 tool_call 不在此列）。</summary>
    public string? PartialContent { get; set; }
    /// <summary>中断时已流出的半截思考（已追加中断提示并补齐思考边界）。</summary>
    public string? PartialReasoning { get; set; }
    public string? Reply { get; set; }
    /// <summary>模型思考过程（ reasoning_content ）。</summary>
    public string? ReasoningContent { get; set; }
    public string? Error { get; set; }
    /// <summary>ask_user 正常终止本轮时携带；宿主持久化并交给前端渲染。</summary>
    public AgentAskPrompt? Ask { get; set; }
    public List<ReActStep> Steps { get; set; } = new();
    /// <summary>最新一次 LLM 调用上报的 usage（该调用即完整前缀口径；provider 不给则 null）。</summary>
    public ToolChatUsage? Usage { get; set; }
}

public sealed class ReActStep
{
    public int Index { get; set; }
    /// <summary>tool | final | thought</summary>
    public string Kind { get; set; } = "";
    public string? ToolName { get; set; }
    public string? ToolCallId { get; set; }
    public string? Arguments { get; set; }
    public string? Result { get; set; }
    public string? Content { get; set; }
    /// <summary>该步的思考过程（reasoning_content）。</summary>
    public string? Reasoning { get; set; }
    public string? FinishReason { get; set; }
    /// <summary>该步对应 LLM 调用的输入 token 数（thought/final 步有；tool 步是本地执行无 usage）。</summary>
    public long? UsagePromptTokens { get; set; }
    public long? UsageCompletionTokens { get; set; }
    /// <summary>前缀缓存命中 token 数（OpenAI 系 prompt_tokens_details.cached_tokens / DeepSeek 系 prompt_cache_hit_tokens）。</summary>
    public long? UsageCachedTokens { get; set; }
}

/// <summary>LLM 响应的 token 增量（content / thinking；ReAct 循环内每次调用都发）。</summary>
public sealed class AgentTokenDelta
{
    /// <summary>该增量属于第几步（前端按 step 分卡流式渲染，不再聚合成一张气泡）。</summary>
    public int Step { get; set; }
    public string? ContentDelta { get; set; }
    public string? ReasoningDelta { get; set; }
    /// <summary>true=该步此前漏出的流式增量全部作废（传输断连自动重发所致）：
    /// 接收方先清空该步累计再重新追加，只认最新一次尝试的完整生成。</summary>
    public bool ResetStream { get; set; }
    /// <summary>给眼睛看的过程提示（如断流自动重试），随流式通道直发展示卡，不进保真日志。</summary>
    public string? Notice { get; set; }
}
