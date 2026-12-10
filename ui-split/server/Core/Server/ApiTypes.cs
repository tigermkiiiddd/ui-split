using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SpritePipeline.Core.Server;

/// <summary>路由 handler 收到的请求抽象。可测、不绑 HttpListener。</summary>
public sealed class ApiRequest
{
    public string Path { get; set; } = "";
    public string Method { get; set; } = "";
    public string Query { get; set; } = "";              // 原始 query string(不含 ?)
    public string Body { get; set; } = "";               // 请求体字符串(已读)
    /// <summary>二进制请求体（Content-Type: application/octet-stream 时读取，素材上传用）；否则为 null。</summary>
    public byte[]? RawBody { get; set; }
    /// <summary>二进制请求体超过 HttpServer.MaxRawBodyBytes：未读入内存，路由应回 413。</summary>
    public bool RawBodyTooLarge { get; set; }
    public string BodyContentType { get; set; } = "";
    /// <summary>原始请求头（如 If-None-Match）。</summary>
    public Dictionary<string, string> Headers { get; set; } = new();
}

/// <summary>handler 通过此对象写响应。</summary>
public sealed class ApiResponse
{
    public int Status { get; set; } = 200;
    public string ContentType { get; set; } = "application/json; charset=utf-8";
    public byte[]? BodyBytes { get; set; }
    public string? BodyText { get; set; }                 // BodyBytes 为空时用
    /// <summary>附加响应头（ETag/Cache-Control 等）。</summary>
    public Dictionary<string, string>? Headers { get; set; }
    /// <summary>ETag（与 IfNoneMatch 比对，命中则 304 不传 body）。</summary>
    public string? ETag { get; set; }
    /// <summary>协商验证：若为 304 时 HttpServer 收到 If-None-Match 与此一致 → 304。</summary>
    public string? IfNoneMatch { get; set; }
    /// <summary>
    /// 流式应答(SSE):设置后 HttpServer 先写状态/headers(chunked,无 ContentLength),
    /// 再回调持续写流;回调返回后由 HttpServer 关流。与 BodyText/BodyBytes 互斥。
    /// 参数 = (响应输出流, 服务端关停 token);客户端断开表现为写流抛 IOException,回调自行捕获收尾。
    /// </summary>
    public Func<Stream, CancellationToken, Task>? StreamBody { get; set; }
    /// <summary>
    /// 本机文件直出（大视频预览）：HttpServer 按 Range 流式读盘，不整文件进内存。
    /// 与 BodyText/BodyBytes/StreamBody 互斥。
    /// </summary>
    public string? FileBodyPath { get; set; }
}

/// <summary>路由 handler 签名。</summary>
public delegate Task<ApiResponse> ApiHandler(ApiRequest req, CancellationToken ct);
