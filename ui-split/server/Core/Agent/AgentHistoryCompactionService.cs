using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Providers;

namespace SpritePipeline.Core.Agent;

/// <summary>
/// 会话历史压力压缩的唯一实现。
/// 全量摘要（可见回放整段进 marker，不保留尾部原始消息）、分批摘要和 append-only marker 都集中在这里；
/// 自动 80% 压力压缩与网关 400 兜底共用本服务。
/// </summary>
public sealed class AgentHistoryCompactionService
{
    readonly Func<ToolChatRequest, Provider, ProviderSecret, CancellationToken, Task<ToolChatResult>> _chat;

    public AgentHistoryCompactionService(
        Func<ToolChatRequest, Provider, ProviderSecret, CancellationToken, Task<ToolChatResult>> chat)
    {
        _chat = chat ?? throw new ArgumentNullException(nameof(chat));
    }

    /// <summary>一次压缩操作的输入。Messages/SourceIndexes 会在成功时被替换成回放视图。</summary>
    public sealed class Request
    {
        /// <summary>system 在 0，后续与 SourceIndexes 一一对应；列表由调用方持有。</summary>
        public List<ToolChatMessage> Messages { get; set; } = new();
        /// <summary>每条消息在 LlmLog 的绝对下标；合成的 TOOL_NOT_STARTED 为 -1。</summary>
        public List<int> SourceIndexes { get; set; } = new();
        public Provider Provider { get; set; } = new();
        public ProviderModel Model { get; set; } = new();
        public ProviderSecret Secret { get; set; } = new("", "");
        public int ContextLimit { get; set; }
        public double TokenScale { get; set; } = 1.0;
        /// <summary>当前 append-only LlmLog 的下一个绝对下标；全量压缩 marker 必须锚在这里。</summary>
        public int LlmLogNextIndex { get; set; } = -1;
        public int Step { get; set; }
        /// <summary>
        /// 成功摘要后把 marker 追加到权威 LlmLog，并返回该 marker 的绝对下标。
        /// 回调只有成功摘要后才会调用；摘要失败不得写 marker。
        /// </summary>
        public Func<AgentLlmMessage, int>? AppendMarker { get; set; }
        /// <summary>压缩后附加元信息注记（空串=不拼）。</summary>
        public string MetadataNote { get; set; } = "";
        public Action<ReActStep>? OnStep { get; set; }
        public string MarkerRunId { get; set; } = "";
    }

    public sealed class Result
    {
        public string Status { get; init; } = "nothing_to_compact";
        public int ShadowedMessages { get; init; }
        public string? Error { get; init; }
        public bool Compacted => Status == "compacted";
        public bool NothingToCompact => Status == "nothing_to_compact";
    }

    /// <summary>执行一次全量压力压缩。不会在摘要成功前改变输入列表或写入 marker。</summary>
    public async Task<Result> CompactAsync(Request request, CancellationToken ct = default)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (request.Messages.Count != request.SourceIndexes.Count)
            throw new ArgumentException("Messages 与 SourceIndexes 数量不一致", nameof(request));
        if (request.Messages.Count <= 1)
            return new Result();
        if (request.AppendMarker == null)
            throw new ArgumentException("AppendMarker required", nameof(request));

        var shadowBefore = request.LlmLogNextIndex >= 0
            ? request.LlmLogNextIndex
            : request.SourceIndexes.Where(i => i >= 0).DefaultIfEmpty(-1).Max() + 1;
        var scale = request.TokenScale > 0 ? request.TokenScale : 1.0;

        var transcript = new System.Text.StringBuilder();
        var inheritedVerbatim = "";
        var inheritedSkill = "";
        var inheritedSummary = "";
        for (var i = 1; i < request.Messages.Count; i++)
        {
            if (request.Messages[i].Role == "user"
                && AgentHistoryCompaction.ParseMarker(ContentAsString(request.Messages[i].Content)) is { } previous)
            {
                if (previous.VerbatimBlock.Length > 0) inheritedVerbatim = previous.VerbatimBlock;
                if (previous.SkillBlock.Length > 0) inheritedSkill = previous.SkillBlock;
                inheritedSummary = previous.Summary;
                continue;
            }
            transcript.Append(AgentHistoryCompaction.Render(request.Messages[i], request.SourceIndexes[i]));
        }

        if (transcript.Length == 0)
            return new Result();

        var summaryContextLimit = request.ContextLimit > 0 ? request.ContextLimit : 4096;
        var outputBudget = Math.Max(1, Math.Min(summaryContextLimit / 4,
            request.Model.Capabilities.MaxOutputTokens > 0 ? request.Model.Capabilities.MaxOutputTokens : 4096));
        var summary = inheritedSummary;
        try
        {
            var offset = 0;
            var batch = 0;
            var batchOutputReserve = outputBudget * 2;
            var inputBudgetEst = (int)((summaryContextLimit - batchOutputReserve) / scale);
            while (offset < transcript.Length)
            {
                var (summaryMessages, consumed) = AgentHistoryCompaction.NextBatch(
                    transcript.ToString(), offset, summary, inputBudgetEst);
                var sum = await _chat(new ToolChatRequest
                {
                    Model = request.Model.Id,
                    Messages = summaryMessages,
                    MaxTokens = outputBudget,
                }, request.Provider, request.Secret, ct).ConfigureAwait(false);
                var defect = Defect(sum);
                if (defect != null)
                {
                    summaryMessages.Add(ReActRunner.CompleteInterruptedAssistant(
                        sum.Content, sum.ReasoningContent,
                        "[系统提示] 上一条回复无效：" + defect + "。停止展开思考，直接给出最终答案。"));
                    summaryMessages.Add(ToolChatMessage.User(
                        "[系统] 上一条摘要回复无效：" + defect + "。你是摘要器，没有工具，不要续做材料里的任务；" +
                        "不要重新展开思考，直接给出完整中文摘要，按规定的六个块，正文以【任务现场】开头。"));
                    PipeLog.Warn("ReAct", $"历史摘要批次 {batch + 1} 回复无效（{defect}），关思考强制续答一次");
                    sum = await _chat(new ToolChatRequest
                    {
                        Model = request.Model.Id,
                        Messages = summaryMessages,
                        MaxTokens = outputBudget,
                        ReasoningEffort = "none",
                    }, request.Provider, request.Secret, ct).ConfigureAwait(false);
                    defect = Defect(sum);
                }
                if (defect != null)
                {
                    var usable = !string.IsNullOrWhiteSpace(sum.Content)
                        && string.Equals(sum.FinishReason, "stop", StringComparison.OrdinalIgnoreCase)
                        && sum.ToolCalls is not { Count: > 0 };
                    var reasoning = sum.ReasoningContent ?? "";
                    PipeLog.Warn("ReAct",
                        $"历史摘要批次 {batch + 1} 补救后仍无效（{defect}）；content={sum.Content?.Length ?? 0} reasoning={reasoning.Length} " +
                        $"finish={sum.FinishReason}；思考末尾：{(reasoning.Length > 200 ? reasoning[^200..] : reasoning)}");
                    if (!usable) throw new InvalidOperationException("摘要两次均无效：" + defect);
                }
                summary = sum.Content!.Trim();
                offset += consumed;
                PipeLog.Info("ReAct", $"历史摘要批次 {++batch}，来源进度 {offset}/{transcript.Length} 字符");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            PipeLog.Warn("ReAct", $"压力压缩失败，未遮蔽原历史: {ex.Message}");
            return new Result { Status = "failed", Error = ex.Message };
        }

        var shadowed = request.Messages.Count - 1;
        var verbatimItems = AgentHistoryCompaction.ExtractUserVerbatim(request.Messages, request.SourceIndexes, request.Messages.Count);
        var skillItems = AgentHistoryCompaction.ExtractSkillUsage(request.Messages, request.Messages.Count);
        var marker = AgentHistoryCompaction.ComposeMarker(
            inheritedVerbatim, verbatimItems, inheritedSkill, skillItems, summary, request.MetadataNote);
        var markerEntry = new AgentLlmMessage
        {
            Role = "user",
            Content = marker,
            CompactionShadowBefore = shadowBefore,
            RunId = request.MarkerRunId,
        };

        var markerIndex = request.AppendMarker(markerEntry);
        request.Messages.RemoveRange(1, shadowed);
        request.SourceIndexes.RemoveRange(1, shadowed);
        request.Messages.Insert(1, ToolChatMessage.User(marker));
        request.SourceIndexes.Insert(1, markerIndex);
        PipeLog.Warn("ReAct", $"压力压缩（全量）：{shadowed} 条可见消息 → 摘要（{summary.Length} 字符）");
        request.OnStep?.Invoke(new ReActStep
        {
            Index = request.Step,
            Kind = "compact",
            Content = $"🗜 上下文已整体压缩（{shadowed} 条 → 摘要；用户原话已逐条原样保留在压缩记录中）",
        });
        return new Result
        {
            Status = "compacted",
            ShadowedMessages = shadowed,
        };
    }

    static string? Defect(ToolChatResult sum)
    {
        if (sum.ToolCalls is { Count: > 0 }) return "回复带了工具调用（摘要器没有工具）";
        if (string.Equals(sum.FinishReason, "length", StringComparison.OrdinalIgnoreCase)) return "达到单次输出上限";
        if (string.IsNullOrWhiteSpace(sum.Content))
            return $"只有思考、没有输出正文（finish={sum.FinishReason}，思考 {sum.ReasoningContent?.Length ?? 0} 字）";
        if (!string.Equals(sum.FinishReason, "stop", StringComparison.OrdinalIgnoreCase))
            return $"异常结束（finish={sum.FinishReason}）";
        var missing = AgentHistoryCompaction.MissingBlocks(sum.Content);
        return missing.Count > 0 ? "缺少块 " + string.Concat(missing) : null;
    }

    static string? ContentAsString(object? content)
        => content is string s ? s
            : content is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } je
                ? je.GetString()
                : null;
}
