using System;
using System.Text.Json;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// RunningHub 错误响应的统一解读入口：对外报错只给厂商 <c>errorMessage</c> 这句人话（附短错误码），
/// 原始 JSON 全文只进 PipeLog。
///
/// 为什么不在异常消息里带原始响应（2026-11-12 实测）：前端失败行只有一行宽，
/// 整段 JSON 会把 errorMessage 挤到省略号之后——errorCode=812「余额不足」被截成 "...pl..."，等于没报错。
/// 四条链（图 / 视频 / 音乐 / 拆层）共用这里，禁止各自再拼一份错误文案。
/// </summary>
internal static class RunningHubError
{
    /// <summary>
    /// 把一段错误响应压成一行人话。
    /// <paramref name="prefix"/> 是环节名（「RunningHub 提交失败」/「RunningHub 图像拆层提交失败」）；
    /// <paramref name="httpStatus"/> 有就是 HTTP 层失败，附在环节名后面。
    /// 解析不出 errorMessage 时退回 errorCode + 原始响应截断——至少留一点原文，便于和日志对照。
    /// </summary>
    internal static string Describe(string prefix, string rawText, int? httpStatus = null)
    {
        var head = httpStatus.HasValue ? $"{prefix} HTTP {httpStatus.Value}" : prefix;

        string? code = null, msg = null;
        try
        {
            using var doc = JsonDocument.Parse(rawText);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                code = Text(doc.RootElement, "errorCode");
                msg = Text(doc.RootElement, "errorMessage");
            }
        }
        catch (JsonException)
        {
            // 非 JSON（网关 HTML 错误页 / 空体）——下面按「无 errorMessage」分支给原文。
        }

        var codeTag = string.IsNullOrEmpty(code) ? "" : $"（errorCode={code}）";
        if (!string.IsNullOrEmpty(msg))
            return $"{head}{codeTag}: {msg}";
        if (!string.IsNullOrEmpty(code))
            return $"{head}{codeTag}: 厂商未给出原因（原始响应: {PipeLog.Trunc(rawText, 300)}）";
        return $"{head}: {PipeLog.Trunc(rawText, 300)}";
    }

    /// <summary>读字符串属性；缺失 / null / 非字符串一律当空。</summary>
    static string? Text(JsonElement root, string name)
        => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    /// <summary>
    /// 协议异常/厂商没给 errorMessage 时的兜底文案：强行拼进来的原始响应一律截断，
    /// 全文在日志里能查（提交/轮询失败都先落 PipeLog），前端不吞整段 JSON。
    /// </summary>
    internal static string Snip(string rawText) => PipeLog.Trunc(rawText, 300);

    /// <summary>带原文的异常文案：<c>{prefix}（原始响应: …截断…）</c>。</summary>
    internal static string WithRaw(string prefix, string rawText) => $"{prefix}（原始响应: {Snip(rawText)}）";
}
