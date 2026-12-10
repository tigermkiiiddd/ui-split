using System;
using System.Collections.Generic;
using System.Text.Json;
using SpritePipeline.Core.Store;
using SpritePipeline.Core.UiSplit;

namespace SpritePipeline.Core.Canvases;

/// <summary>
/// 草稿键：(screenId, versionKey)。
/// versionKey = screen 版本身份（screen_versions.version_key）。
/// 每个 (screen, 版本) 至多一份草稿，保存后草稿即丢弃；切指针 = 换了一份草稿（看不到别的版本的作业）。
/// ui-split 身份：老仓库 (projectId, canvasId, nodeId, versionKey, frameKey) 五元收敛成二元——
/// 序列帧草稿（frameKey）随序列帧通道不移植，键形状干净收干净。
/// </summary>
public sealed record LayerDraftKey(string ScreenId, string VersionKey);

/// <summary>
/// 草稿操作栈的一步。Doc 字段都是图层文档 JSON 字符串；文档里的像素都是引用（资产 id 或 draft-blob:&lt;hash&gt;），
/// 所以一步只存文档本身，不存像素。Seq 在同一草稿内单调递增、不复用（截断重做分支后也不回退）。
/// </summary>
public sealed record LayerDraftStep(
    long Seq,
    string Actor,
    string Label,
    string DocBefore,
    string DocAfter,
    DateTime At);

/// <summary>
/// 草稿领域对象。Cursor = 已应用的步数（0..Steps.Count）：Doc 恒等于 Cursor 处的文档——
/// Cursor=0 时为种子文档，否则为 Steps[Cursor-1].DocAfter。Revision 为跨进程 CAS 版本号（从 1 起，每次写 +1）。
/// Steps / Cursor 来自进程内存的操作栈（<see cref="LayerDraftHistory"/>），不落库；重启后为空栈、Cursor=0。
/// </summary>
public sealed record LayerDraft(
    LayerDraftKey Key,
    long Revision,
    string Doc,
    IReadOnlyList<LayerDraftStep> Steps,
    int Cursor,
    DateTime UpdatedAt);

/// <summary>
/// 草稿正文与存储行（<see cref="Store.LayerDraftRow"/>，列形状归 IStudioStore）之间的换装。
/// 存储行的 JSON 列是信封：<c>{"doc":&lt;图层文档&gt;,"session":&lt;会话状态|null&gt;}</c>——
/// 会话状态（参考线、参考图叠图等）随草稿正文一并落库，不占独立列（IStudioStore 只有这份 JSON 列）。
/// 操作栈不在行里（只在内存，见 <see cref="LayerDraftHistory"/>）。
/// </summary>
public static class LayerDraftRows
{
    /// <summary>领域对象 → 存储行（只落文档与 revision；操作栈不落库）。sessionJson null = 信封里省略。</summary>
    public static LayerDraftRow ToRecord(LayerDraft d, string? sessionJson)
    {
        var envelope = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["doc"] = JsonSerializer.Deserialize<JsonElement>(string.IsNullOrWhiteSpace(d.Doc) ? "null" : d.Doc),
            ["session"] = sessionJson == null
                ? null
                : JsonSerializer.Deserialize<JsonElement>(sessionJson),
        };
        return new LayerDraftRow
        {
            ScreenId = d.Key.ScreenId,
            VersionKey = d.Key.VersionKey,
            Revision = d.Revision,
            Json = JsonSerializer.Serialize(envelope, UiSplitJson.Opts),
            UpdatedAt = d.UpdatedAt.ToString("O"),
        };
    }

    /// <summary>存储行 → (文档, 会话)。坏信封 / 缺 doc = InvalidOperationException（正文损坏，不猜）。</summary>
    public static (string Doc, string? Session) Unwrap(LayerDraftRow row)
    {
        try
        {
            using var doc = JsonDocument.Parse(row.Json);
            if (!doc.RootElement.TryGetProperty("doc", out var docEl))
                throw new InvalidOperationException("草稿正文缺少 doc 字段");
            return (docEl.GetRawText(),
                doc.RootElement.TryGetProperty("session", out var ses) && ses.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                    ? ses.GetRawText()
                    : null);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"草稿正文损坏: {row.ScreenId}/{row.VersionKey}（{ex.Message}）");
        }
    }
}

/// <summary>草稿写操作的结果。Conflict 时 CurrentRevision 为服务端当前版本号，调用方据此重取后重试。</summary>
public enum LayerDraftOutcome
{
    /// <summary>写入成功（或读到的草稿）。</summary>
    Ok,
    /// <summary>撤销/重做在边界处，无事可做（草稿保持原样，不 bump revision）。</summary>
    NoChange,
    /// <summary>expectedRevision 与服务端不一致（有人先写了）。</summary>
    Conflict,
    /// <summary>该键没有草稿。</summary>
    NotFound,
}

public sealed record LayerDraftResult(LayerDraftOutcome Outcome, LayerDraft? Draft, long CurrentRevision = 0);
