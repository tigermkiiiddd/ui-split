using System;
using System.Collections.Generic;

namespace SpritePipeline.Core.Logging;

/// <summary>
/// 把异常压成一行用户可读的描述。.NET 传输层异常外层是通用废话
/// （"An error occurred while sending the request."），真实原因在 InnerException
/// （如 "The response ended prematurely"）——必须整条链带出来，否则 UI 上的报错无法定位。
/// </summary>
public static class ErrorText
{
    /// <summary>外层消息 + 逐层内层消息，用 " → " 连接；相邻重复去重。</summary>
    public static string Chain(Exception ex)
    {
        if (ex == null) return "未知错误";
        var parts = new List<string>();
        for (var cur = ex; cur != null; cur = cur.InnerException)
        {
            var msg = (cur.Message ?? "").Trim();
            if (msg.Length == 0) continue;
            if (parts.Count == 0 || parts[parts.Count - 1] != msg)
                parts.Add(msg);
        }
        return parts.Count == 0 ? ex.GetType().Name : string.Join(" → ", parts);
    }
}
