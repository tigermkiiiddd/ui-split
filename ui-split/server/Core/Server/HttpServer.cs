using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SpritePipeline.Core.Server;

/// <summary>
/// HTTP 协议层:监听、把 HttpListenerContext 翻译成 ApiRequest、调 ApiRouter、写回 ApiResponse、
/// 吐静态文件。零业务逻辑。
/// 引擎无关(System.Net,不碰 Godot)。
/// </summary>
public sealed class HttpServer
{
    readonly int _port;
    readonly string _listenHost;
    readonly string _wwwRoot;
    readonly ApiRouter _router;
    HttpListener? _listener;
    CancellationTokenSource? _cts;
    Thread? _thread;

    public const string DefaultListenHost = "127.0.0.1";

    /// <param name="listenHost">
    /// 监听地址（口径见 <see cref="BuildPrefix"/>）：缺省 127.0.0.1 只收本机连接；0.0.0.0 收所有网卡（容器/云上用）。
    /// </param>
    public HttpServer(int port, string wwwRoot, ApiRouter router, string listenHost = DefaultListenHost)
    {
        _port = port;
        _listenHost = string.IsNullOrWhiteSpace(listenHost) ? DefaultListenHost : listenHost.Trim();
        _wwwRoot = wwwRoot;
        _router = router;
    }

    /// <summary>
    /// 把 <c>--listen</c> 的取值翻译成 HttpListener 前缀（平台口径）：
    /// 回环（127.0.0.1 / localhost）→ <c>http://127.0.0.1:port/</c>，任何平台都不需要特权，是默认值；
    /// 通配（0.0.0.0 / * / +）→ <c>http://+:port/</c>：Linux 上 HttpListener 直接接受、无需 root；
    /// Windows 上 http.sys 要求管理员或预先 <c>netsh http add urlacl</c>，启动失败由 <see cref="Start"/> 给出明确提示；
    /// 具体 IP 字面量 → <c>http://ip:port/</c>（IPv6 加方括号）。
    /// 其它写法（主机名等）直接拒绝——监听地址是宿主网络暴露面，不做猜测。
    /// </summary>
    public static string BuildPrefix(string listenHost, int port)
    {
        var host = string.IsNullOrWhiteSpace(listenHost) ? DefaultListenHost : listenHost.Trim();
        if (host is "127.0.0.1" or "localhost") return $"http://127.0.0.1:{port}/";
        if (host is "0.0.0.0" or "*" or "+") return $"http://+:{port}/";
        if (IPAddress.TryParse(host, out var ip))
            return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                ? $"http://[{ip}]:{port}/"
                : $"http://{ip}:{port}/";
        throw new ArgumentException($"--listen 只接受 127.0.0.1 / localhost / 0.0.0.0 或 IP 字面量，收到 '{listenHost}'");
    }

    public void Start()
    {
        if (_listener != null) return;
        _cts = new CancellationTokenSource();
        _listener = new HttpListener();
        _listener.Prefixes.Add(BuildPrefix(_listenHost, _port));
        try
        {
            _listener.Start();
        }
        catch (HttpListenerException ex) when (OperatingSystem.IsWindows() && _listenHost != DefaultListenHost && _listenHost != "localhost")
        {
            // Windows http.sys 的通配/非回环前缀需要管理员或 URL ACL：把原因和解法写进错误，别只抛 Win32 码。
            throw new InvalidOperationException(
                $"监听 {_listenHost}:{_port} 失败（{ex.Message}）。Windows 上非回环监听需要管理员权限，" +
                $"或先执行 netsh http add urlacl url=http://+:{_port}/ user=<用户>；仅本机访问去掉 --listen 即可。", ex);
        }
        _thread = new Thread(ListenLoop) { IsBackground = true, Name = "SpritePipelineHttp" };
        _thread.Start();
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _listener?.Close(); } catch { }
        _listener = null;
        _cts = null;
    }

    void ListenLoop()
    {
        var token = _cts!.Token;
        while (!token.IsCancellationRequested && _listener is { IsListening: true })
        {
            HttpListenerContext ctx;
            try { ctx = _listener.GetContext(); }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }
            _ = Task.Run(() => HandleRequest(ctx, token), token);
        }
    }

    async Task HandleRequest(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (path == "/") path = "/index.html";
            var method = (ctx.Request.HttpMethod ?? "GET").ToUpperInvariant();
            var isApiPath = path.StartsWith("/api/", StringComparison.Ordinal) || path.StartsWith("/notify/", StringComparison.Ordinal);

            // CORS / CSRF 收口（公开部署前审计）：
            // - 有 Origin 的请求必须命中白名单（同源 / 反代同源 / 本机 vite 开发端口 / 显式配置），否则 403；
            //   命中才回显 Access-Control-Allow-Origin，不再一律 ACAO *。
            // - 浏览器发起的写请求必须带 X-Requested-With：HTML 表单等简单请求发不出自定义头，
            //   等同强制预检。非浏览器客户端（Godot 适配器 / MCP relay 的 HttpClient）不带
            //   Origin / Sec-Fetch-*，不受影响。
            var origin = ctx.Request.Headers["Origin"];
            var secFetchSite = ctx.Request.Headers["Sec-Fetch-Site"];
            var secFetchMode = ctx.Request.Headers["Sec-Fetch-Mode"];
            string? allowOrigin = null;
            if (!string.IsNullOrEmpty(origin))
            {
                if (!IsAllowedOrigin(ctx.Request, origin))
                {
                    WriteResponse(ctx.Response, new ApiResponse
                    {
                        Status = 403,
                        ContentType = "application/json; charset=utf-8",
                        BodyText = "{\"error\":\"origin not allowed\"}",
                    });
                    return;
                }
                allowOrigin = origin;
                ctx.Response.Headers["Access-Control-Allow-Origin"] = allowOrigin;
                ctx.Response.Headers["Vary"] = "Origin";
            }

            // 跨站请求一律拒（顶层导航除外：用户从外链点进本应用是正常操作）。
            if (string.Equals(secFetchSite, "cross-site", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(secFetchMode, "navigate", StringComparison.OrdinalIgnoreCase))
            {
                WriteResponse(ctx.Response, new ApiResponse
                {
                    Status = 403,
                    ContentType = "application/json; charset=utf-8",
                    BodyText = "{\"error\":\"cross-site request rejected\"}",
                });
                return;
            }

            // CORS 预检：只对白名单 Origin 回显允许的方法/头；其它一律拒。
            if (method == "OPTIONS" && isApiPath)
            {
                if (allowOrigin == null)
                {
                    WriteResponse(ctx.Response, new ApiResponse
                    {
                        Status = 403,
                        ContentType = "application/json; charset=utf-8",
                        BodyText = "{\"error\":\"origin not allowed\"}",
                    });
                    return;
                }
                ctx.Response.StatusCode = 204;
                ctx.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, PATCH, DELETE, OPTIONS";
                var requestedHeaders = ctx.Request.Headers["Access-Control-Request-Headers"];
                ctx.Response.Headers["Access-Control-Allow-Headers"] = string.IsNullOrEmpty(requestedHeaders)
                    ? "Content-Type, X-Requested-With, X-File-Name"
                    : requestedHeaders;
                ctx.Response.Headers["Access-Control-Max-Age"] = "600";
                ctx.Response.ContentLength64 = 0;
                ctx.Response.OutputStream.Close();
                return;
            }

            if (IsWriteMethod(method))
            {
                // 浏览器发起的写请求一律要求自定义头（简单请求发不出它）。
                if (IsBrowserInitiated(ctx.Request) && string.IsNullOrEmpty(ctx.Request.Headers["X-Requested-With"]))
                {
                    WriteResponse(ctx.Response, new ApiResponse
                    {
                        Status = 403,
                        ContentType = "application/json; charset=utf-8",
                        BodyText = "{\"error\":\"missing X-Requested-With\"}",
                    });
                    return;
                }
            }

            // /api/* 走业务路由;/notify/* 是 Godot 适配器→后端的统一通知通道(spec §15),
            // 也走路由(挂在 IpcRouter 上,只监听 ipcPort)。
            if (isApiPath)
            {
                var req = ToApiRequest(ctx);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var res = await _router.DispatchAsync(req, ct);
                if (res == null)
                    res = new ApiResponse { Status = 404, ContentType = "application/json; charset=utf-8", BodyText = "{\"error\":\"unknown api\",\"path\":\"" + path + "\"}" };
                // 访问日志:每个 API 请求一行(方法 路径 状态 耗时)。SSE 长连接(/api/events)跳过——
                // 连接存活期不定,在这里打点只有噪声。
                if (res.StreamBody == null)
                    Logging.PipeLog.Info("Http", $"{req.Method} {path}{(string.IsNullOrEmpty(req.Query) ? "" : "?" + req.Query)} → {(int)res.Status} {sw.ElapsedMilliseconds}ms");
                if (!string.IsNullOrEmpty(res.FileBodyPath))
                    await WriteFileResponse(ctx, res, ct);              // 本机大文件：Range 流式，不整进内存
                else if (res.StreamBody != null)
                    await WriteStreamResponse(ctx.Response, res, ct);   // SSE 等流式应答:回调接管输出流
                else
                    WriteResponse(ctx.Response, res);
                return;
            }

            ServeStatic(ctx, path);
        }
        catch (Exception ex)
        {
            Logging.PipeLog.Error("Http", $"500 path={ctx.Request.Url?.AbsolutePath}: {ex.Message}", ex);
            try { WriteResponse(ctx.Response, new ApiResponse { Status = 500, BodyText = ex.Message }); }
            catch { }
        }
    }

    /// <summary>
    /// 二进制请求体（Content-Type: application/octet-stream，目前只有素材上传用）的单次上限（字节）。
    /// 超限不读体、标 <see cref="ApiRequest.RawBodyTooLarge"/>，由路由回 413。
    /// </summary>
    public long MaxRawBodyBytes { get; set; } = 200L * 1024 * 1024;

    ApiRequest ToApiRequest(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        string body = "";
        byte[]? rawBody = null;
        var tooLarge = false;
        var isRaw = (req.ContentType ?? "").StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase);
        if (req.HasEntityBody && isRaw)
        {
            if (req.ContentLength64 > MaxRawBodyBytes) tooLarge = true;
            else rawBody = ReadRawBody(req.InputStream, MaxRawBodyBytes, out tooLarge);
        }
        else if (req.HasEntityBody && req.ContentLength64 > 0)
        {
            using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
            body = reader.ReadToEnd();
        }
        return new ApiRequest
        {
            Path = req.Url?.AbsolutePath ?? "/",
            Method = req.HttpMethod?.ToUpperInvariant() ?? "GET",
            Query = req.Url?.Query?.TrimStart('?') ?? "",
            Body = body,
            RawBody = rawBody,
            RawBodyTooLarge = tooLarge,
            BodyContentType = req.ContentType ?? "",
            Headers = ToHeaderMap(req),
        };
    }

    /// <summary>读满二进制体，但最多读到 limit+1 字节：分块传输（无 Content-Length）也逃不掉上限。</summary>
    static byte[] ReadRawBody(Stream input, long limit, out bool tooLarge)
    {
        using var ms = new MemoryStream();
        var buf = new byte[64 * 1024];
        long total = 0;
        int n;
        while ((n = input.Read(buf, 0, buf.Length)) > 0)
        {
            total += n;
            if (total > limit) { tooLarge = true; return Array.Empty<byte>(); }
            ms.Write(buf, 0, n);
        }
        tooLarge = false;
        return ms.ToArray();
    }

    /// <summary>HttpListener 请求头 → 字典（只拷贝需要的条件头 / 上传文件名头，避免大体积重复拷贝）。</summary>
    static Dictionary<string, string> ToHeaderMap(HttpListenerRequest req)
    {
        var map = new Dictionary<string, string>();
        string? Pick(string key)
        {
            var v = req.Headers[key];
            return string.IsNullOrEmpty(v) ? null : v;
        }
        var inm = Pick("If-None-Match");
        if (inm != null) map["If-None-Match"] = inm;
        // 上传原始文件名（客户端 URL 编码后的 ASCII 串）：路由只取扩展名，不进路径。
        var fileName = Pick("X-File-Name");
        if (fileName != null) map["X-File-Name"] = fileName;
        return map;
    }

    /// <summary>本机文件直出：支持 Range（视频 seek），按块拷贝，不把整文件读进内存。</summary>
    static async Task WriteFileResponse(HttpListenerContext ctx, ApiResponse api, CancellationToken ct)
    {
        var abs = api.FileBodyPath!;
        var res = ctx.Response;
        if (!File.Exists(abs))
        {
            WriteResponse(res, new ApiResponse { Status = 404, ContentType = "text/plain; charset=utf-8", BodyText = "file not found" });
            return;
        }

        long length;
        try { length = new FileInfo(abs).Length; }
        catch (Exception ex)
        {
            WriteResponse(res, new ApiResponse { Status = 500, ContentType = "text/plain; charset=utf-8", BodyText = ex.Message });
            return;
        }

        long start = 0;
        long end = length - 1;
        var rangeHeader = ctx.Request.Headers["Range"];
        var partial = false;
        if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) && length > 0)
        {
            var spec = rangeHeader["bytes=".Length..];
            var dash = spec.IndexOf('-');
            if (dash >= 0)
            {
                var startStr = spec[..dash];
                var endStr = spec[(dash + 1)..];
                if (long.TryParse(startStr, out var s)) start = s;
                if (long.TryParse(endStr, out var e) && e >= start) end = Math.Min(e, length - 1);
                else end = length - 1;
                if (start < 0 || start >= length)
                {
                    res.StatusCode = 416;
                    res.Headers["Content-Range"] = $"bytes */{length}";
                    res.ContentLength64 = 0;
                    res.OutputStream.Close();
                    return;
                }
                partial = true;
            }
        }

        var count = end - start + 1;
        res.StatusCode = partial ? 206 : 200;
        res.ContentType = api.ContentType;
        res.Headers["Accept-Ranges"] = "bytes";
        // 附加头（素材下载的 Content-Disposition 等）：与 WriteResponse 同口径。
        if (api.Headers != null)
            foreach (var kv in api.Headers) res.Headers[kv.Key] = kv.Value;
        // 缓存策略:入口 index.html 不缓存(每次前端更新浏览器立即拿到新界面,免强刷);
        // assets 下带内容 hash 的文件可长缓存(hash 变=URL 变,不会拿到旧资源)。
        res.Headers["Cache-Control"] = Path.GetFileName(abs) == "index.html"
            ? "no-cache"
            : "public, max-age=31536000, immutable";
        if (partial) res.Headers["Content-Range"] = $"bytes {start}-{end}/{length}";
        res.ContentLength64 = count;

        try
        {
            await using var fs = new FileStream(abs, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (start > 0) fs.Seek(start, SeekOrigin.Begin);
            var buf = new byte[64 * 1024];
            long left = count;
            while (left > 0)
            {
                ct.ThrowIfCancellationRequested();
                var toRead = (int)Math.Min(buf.Length, left);
                var n = await fs.ReadAsync(buf.AsMemory(0, toRead), ct);
                if (n <= 0) break;
                await res.OutputStream.WriteAsync(buf.AsMemory(0, n), ct);
                left -= n;
            }
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException)
        {
            // 客户端中途断开（含 HttpListenerException 64「网络名不再可用」）：
            // 图片/文件还在写、浏览器侧已放弃加载（切画布/换 src/刷新），属正常噪声不计错误
        }
        catch (OperationCanceledException) { /* 关停 */ }
        finally
        {
            try { res.OutputStream.Close(); } catch { }
        }
    }

    /// <summary>写方法（需要 CSRF 防护的那一类）。</summary>
    static bool IsWriteMethod(string method) => method is "POST" or "PUT" or "PATCH" or "DELETE";

    /// <summary>浏览器发起的请求（带 Origin 或 Sec-Fetch-*）；非浏览器客户端（Godot 适配器 / MCP relay）不带。</summary>
    static bool IsBrowserInitiated(HttpListenerRequest req)
        => !string.IsNullOrEmpty(req.Headers["Origin"])
        || !string.IsNullOrEmpty(req.Headers["Sec-Fetch-Site"])
        || !string.IsNullOrEmpty(req.Headers["Sec-Fetch-Mode"]);

    /// <summary>
    /// CORS 白名单：① 同源（Origin 的 authority == 请求 Host）；② 浏览器自报 Sec-Fetch-Site: same-origin
    /// （反向代理改写 Host 时仍成立，且该头是禁止伪造的）；③ 本机 vite 开发端口（5173 主产品 / 5174 ui-split）；
    /// ④ 环境变量 <c>SPRITE_PIPELINE_CORS_ORIGINS</c> 显式追加（逗号分隔的完整 origin）。
    /// 其余一律拒——不因"反正是本地工具"就放开任意站点，公开部署时后端不再回 ACAO *。
    /// </summary>
    static bool IsAllowedOrigin(HttpListenerRequest req, string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        // 显式配置优先（部署侧唯一可调的放行口）。
        var configured = Environment.GetEnvironmentVariable("SPRITE_PIPELINE_CORS_ORIGINS");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            foreach (var item in configured.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (string.Equals(NormalizeOrigin(item), NormalizeOrigin(origin), StringComparison.OrdinalIgnoreCase))
                    return true;
        }
        // 浏览器声明同源（反代改写 Host 也成立；Sec-Fetch-* 由浏览器写入、页面脚本无法伪造）。
        if (string.Equals(req.Headers["Sec-Fetch-Site"], "same-origin", StringComparison.OrdinalIgnoreCase))
            return true;
        var host = req.Headers["Host"];
        if (!string.IsNullOrEmpty(host) && string.Equals(uri.Authority, host, StringComparison.OrdinalIgnoreCase))
            return true;
        return uri.Host is "127.0.0.1" or "localhost" or "::1" && uri.Port is 5173 or 5174;
    }

    /// <summary>origin 归一：scheme://authority（去尾部斜杠、小写）——白名单比对口径唯一。</summary>
    static string NormalizeOrigin(string origin)
    {
        var trimmed = (origin ?? "").Trim().TrimEnd('/');
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            ? uri.Scheme.ToLowerInvariant() + "://" + uri.Authority.ToLowerInvariant()
            : trimmed.ToLowerInvariant();
    }

    /// <summary>流式应答(SSE):写状态/headers 后 chunked 持续输出,回调返回(或客户端断开抛异常)后关流。</summary>
    static async Task WriteStreamResponse(HttpListenerResponse res, ApiResponse api, CancellationToken ct)
    {
        res.StatusCode = api.Status;
        res.ContentType = api.ContentType;
        res.SendChunked = true;
        if (api.Headers != null)
            foreach (var kv in api.Headers) res.Headers[kv.Key] = kv.Value;
        try
        {
            await api.StreamBody!(res.OutputStream, ct);
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException)
        {
            // 客户端断开（含 HttpListenerException 64），正常收尾不打 500
        }
        finally
        {
            try { res.OutputStream.Close(); } catch { }
        }
    }

    static void WriteResponse(HttpListenerResponse res, ApiResponse api)
    {
        res.StatusCode = api.Status;
        res.ContentType = api.ContentType;
        if (api.Headers != null)
            foreach (var kv in api.Headers)
                res.Headers[kv.Key] = kv.Value;
        if (api.ETag != null)
        {
            res.Headers["ETag"] = api.ETag;
            // If-None-Match 命中 → 304，不传 body（浏览器本地缓存直接复用，省 ffmpeg/IO）
            if (!string.IsNullOrEmpty(api.IfNoneMatch) && api.IfNoneMatch.Trim() == api.ETag)
            {
                res.StatusCode = 304;
                res.ContentLength64 = 0;
                res.OutputStream.Close();
                return;
            }
        }
        byte[] bytes;
        if (api.BodyBytes != null) bytes = api.BodyBytes;
        else bytes = Encoding.UTF8.GetBytes(api.BodyText ?? "");
        res.ContentLength64 = bytes.LongLength;
        res.OutputStream.Write(bytes, 0, bytes.Length);
        res.OutputStream.Close();
    }

    void ServeStatic(HttpListenerContext ctx, string urlPath)
    {
        // 路径穿越收口（公开部署前审计）：URL 可带盘符（/C:/Users/x/.env）——
        // Path.Combine 遇到绝对路径会直接返回它，只挡 ".." 不够。
        // 先拒绝含 ':' / '\' / NUL 的段（盘符、UNC、盘符相对写法都进不来），
        // 再 GetFullPath 归一化，最后断言结果仍在 wwwRoot 之下（含 wwwRoot 本身）；
        // 符号链接等任何逃逸都在最后一道前缀断言被挡住。
        var rawSegs = urlPath.TrimStart('/').Split('/');
        if (rawSegs.Any(s => s.IndexOfAny(new[] { '\\', ':', '\0' }) >= 0))
        {
            WriteResponse(ctx.Response, new ApiResponse { Status = 404, ContentType = "text/plain; charset=utf-8", BodyText = "not found" });
            return;
        }
        var rel = string.Join(Path.DirectorySeparatorChar, rawSegs);
        if (rel.Contains("..", StringComparison.Ordinal))
        {
            WriteResponse(ctx.Response, new ApiResponse { Status = 400, ContentType = "text/plain; charset=utf-8", BodyText = "bad path" });
            return;
        }
        string abs;
        string rootFull;
        try
        {
            rootFull = Path.GetFullPath(_wwwRoot);
            abs = Path.GetFullPath(Path.Combine(rootFull, rel));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            WriteResponse(ctx.Response, new ApiResponse { Status = 404, ContentType = "text/plain; charset=utf-8", BodyText = "not found" });
            return;
        }
        var rootPrefix = rootFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!abs.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(abs, rootFull, StringComparison.OrdinalIgnoreCase))
        {
            WriteResponse(ctx.Response, new ApiResponse { Status = 404, ContentType = "text/plain; charset=utf-8", BodyText = "not found" });
            return;
        }
        if (!File.Exists(abs))
        {
            WriteResponse(ctx.Response, new ApiResponse { Status = 404, ContentType = "text/plain; charset=utf-8", BodyText = "not found" });
            return;
        }
        var acceptGzip = (ctx.Request.Headers["Accept-Encoding"] ?? "").Contains("gzip", StringComparison.OrdinalIgnoreCase);
        var served = StaticFileCache.Load(abs, urlPath, acceptGzip);
        var headers = new Dictionary<string, string> { ["Cache-Control"] = served.CacheControl, ["Vary"] = "Accept-Encoding" };
        if (served.Gzipped) headers["Content-Encoding"] = "gzip";
        WriteResponse(ctx.Response, new ApiResponse { Status = 200, ContentType = served.ContentType, BodyBytes = served.Body, Headers = headers });
    }

    /// <summary>从 query string 取单个参数值,缺省返回 defaultVal。</summary>
    public static string QueryParam(string query, string key, string defaultVal = "")
    {
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq < 0) continue;
            var k = pair[..eq];
            var v = pair[(eq + 1)..];
            if (k == key) return Uri.UnescapeDataString(v);
        }
        return defaultVal;
    }
}
