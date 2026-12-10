using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// 每次尝试的诊断上下文：被动观察真实网络事件，不替换连接器、不额外解析域名或发探测请求。
/// AsyncLocal 仅关联异步网络事件，不承载项目或业务路由。退出后迟到事件不再落入下一次尝试。
/// </summary>
internal sealed class ToolChatRequestTrace : IDisposable
{
    static readonly AsyncLocal<ToolChatRequestTrace?> Current = new();
    static readonly NetworkListener Listener = new();
    readonly ToolChatRequestTrace? _previous;
    readonly CancellationToken _ct;
    readonly CancellationTokenRegistration _registration;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly HttpDiagnosticText _text;
    readonly string _prefix;
    readonly object _gate = new();
    bool _disposed;
    bool _responseReceived;
    string _phase = "await_headers";
    string _lastNetworkEvent = "none";
    long _firstLineMs = -1;
    long _lastLineMs = -1;
    long _lines;
    long _sseEvents;

    public ToolChatRequestTrace(string requestId, int attempt, int maxAttempts, HttpRequestMessage request,
        HttpMessageHandler handler, string apiKey, CancellationToken ct)
    {
        _ = Listener;
        _ct = ct;
        var route = DescribeRoute(handler, out var proxyAddress);
        _text = new HttpDiagnosticText(apiKey, request.RequestUri, proxyAddress);
        _prefix = $"requestId={requestId} attempt={attempt}/{maxAttempts}";
        _previous = Current.Value;
        Current.Value = this;
        Info($"请求诊断开始 endpoint={HttpDiagnosticText.Endpoint(request.RequestUri!)} {route} " +
             $"httpTimeout=infinite requestBytes={request.Content?.Headers.ContentLength} canCancel={Bool(ct.CanBeCanceled)}");
        _registration = ct.Register(() => Info("调用方取消已请求 " + Snapshot()));
    }

    static string DescribeRoute(HttpMessageHandler handler, out Uri? proxyAddress)
    {
        while (handler is DelegatingHandler { InnerHandler: not null } delegating) handler = delegating.InnerHandler;
        proxyAddress = null;
        var settings = handler switch
        {
            HttpClientHandler h => (Known: true, h.UseProxy, h.Proxy),
            SocketsHttpHandler h => (Known: true, h.UseProxy, h.Proxy),
            _ => (Known: false, UseProxy: false, Proxy: (IWebProxy?)null),
        };
        var handlerName = handler.GetType().Name;
        if (!settings.Known) return $"route=unknown handler={handlerName}";
        if (!settings.UseProxy) return $"route=direct proxy=none handler={handlerName}";
        if (settings.Proxy is WebProxy proxy)
        {
            proxyAddress = proxy.Address;
            return $"route=proxy-configured proxy={HttpDiagnosticText.Endpoint(proxy.Address?.AbsoluteUri)} " +
                   $"bypassLocal={Bool(proxy.BypassProxyOnLocal)} bypassRules={proxy.BypassList.Length} handler={handlerName}";
        }
        // 不调用系统/自定义代理的 GetProxy，避免为记录日志额外触发 PAC 或网络请求。
        return $"route={(settings.Proxy == null ? "system-proxy" : "custom-proxy")} handler={handlerName}";
    }

    public string Safe(string text) => _text.Diagnostic(text);
    public void Phase(string phase) { lock (_gate) _phase = phase; }

    public void Response(HttpResponseMessage response)
    {
        lock (_gate) { _responseReceived = true; _phase = "response_body"; }
        var headers = new StringBuilder();
        foreach (var name in new[] { "x-request-id", "request-id", "x-correlation-id", "cf-ray", "retry-after" })
            if (response.Headers.TryGetValues(name, out var values))
                headers.Append(' ').Append(name).Append('=').Append(OneLine(string.Join(",", values)));
        Info($"收到响应 httpStatus={(int)response.StatusCode} httpVersion={response.Version} " +
             $"responseReceived=true contentType={OneLine(response.Content.Headers.ContentType?.MediaType ?? "none")}" + headers);
    }

    public void Line(string? line)
    {
        if (line == null) return;
        lock (_gate)
        {
            _lines++;
            if (line.StartsWith("data:", StringComparison.Ordinal)) _sseEvents++;
            _lastLineMs = _clock.ElapsedMilliseconds;
            if (_firstLineMs >= 0) return;
            _firstLineMs = _lastLineMs;
        }
        Info("收到首行流数据 " + Snapshot());
    }

    public void Complete(string end) => Info($"请求诊断结束 end={end} " + Snapshot());

    public void Failure(Exception exception, bool retry, double retryAfterSeconds, string? rawPath = null)
    {
        var details = new StringBuilder();
        AppendException(details, exception, 0);
        var message = $"请求失败诊断 {_prefix} {Snapshot()} retry={Bool(retry)} retryAfterSeconds={retryAfterSeconds} raw={rawPath ?? "none"}\n{details}";
        if (retry || _ct.IsCancellationRequested) PipeLog.Warn("ToolChat", message);
        else PipeLog.Error("ToolChat", message);
    }

    void AppendException(StringBuilder details, Exception ex, int depth)
    {
        details.Append($"exception[{depth}] type={ex.GetType().FullName} hresult=0x{ex.HResult:X8}");
        if (ex is HttpRequestException http)
            details.Append($" httpError={http.HttpRequestError} httpStatus={http.StatusCode?.ToString() ?? "none"}");
        if (ex is SocketException socket)
            details.Append($" socketError={socket.SocketErrorCode} nativeError={socket.NativeErrorCode} socketCode={socket.ErrorCode}");
        details.Append(" message=").AppendLine(Safe(ex.Message));
        if (ex.StackTrace != null) details.AppendLine(Safe(ex.StackTrace));
        if (ex is AggregateException aggregate)
            foreach (var inner in aggregate.InnerExceptions) AppendException(details, inner, depth + 1);
        else if (ex.InnerException != null) AppendException(details, ex.InnerException, depth + 1);
    }

    public string? Dump(string tag, string raw) => PipeLog.Dump(tag,
        $"{_prefix} {Snapshot()}\n{_text.RedactSecrets(raw)}");

    string Snapshot()
    {
        lock (_gate)
            return $"elapsedMs={_clock.ElapsedMilliseconds} phase={_phase} lastNetworkEvent={_lastNetworkEvent} " +
                   $"callerCanceled={Bool(_ct.IsCancellationRequested)} responseReceived={Bool(_responseReceived)} " +
                   $"lines={_lines} sseEvents={_sseEvents} firstLineMs={_firstLineMs} " +
                   $"lastLineAgoMs={(_lastLineMs < 0 ? -1 : _clock.ElapsedMilliseconds - _lastLineMs)}";
    }

    void Info(string message) => PipeLog.Info("ToolChat", $"{_prefix} elapsedMs={_clock.ElapsedMilliseconds} {Safe(message)}");
    static string Bool(bool value) => value ? "true" : "false";
    string OneLine(string text) => PipeLog.Trunc(Safe(text).Replace('\r', ' ').Replace('\n', ' '), 256);

    void NetworkEvent(EventWrittenEventArgs ev)
    {
        // 明确允许的字段；绝不枚举输出全部 payload（RequestStart 含 pathAndQuery）。
        string[]? fields = (ev.EventSource.Name, ev.EventName) switch
        {
            ("System.Net.NameResolution", "ResolutionStart") => new[] { "hostNameOrAddress" },
            ("System.Net.NameResolution", "ResolutionStop" or "ResolutionFailed") => Array.Empty<string>(),
            ("System.Net.Sockets", "ConnectStart") => new[] { "address" },
            ("System.Net.Sockets", "ConnectFailed") => new[] { "error" },
            ("System.Net.Sockets", "ConnectStop") => Array.Empty<string>(),
            ("System.Net.Security", "HandshakeStart") => new[] { "isServer", "targetHost" },
            ("System.Net.Security", "HandshakeStop") => new[] { "protocol" },
            ("System.Net.Security", "HandshakeFailed") => new[] { "isServer", "elapsedMilliseconds" },
            ("System.Net.Http", "ConnectionEstablished") => new[] { "connectionId", "host", "port", "remoteAddress", "versionMajor", "versionMinor" },
            ("System.Net.Http", "RequestLeftQueue") => new[] { "timeOnQueueMilliseconds" },
            ("System.Net.Http", "RequestHeadersStart") => new[] { "connectionId" },
            ("System.Net.Http", "RequestContentStop") => new[] { "contentLength" },
            ("System.Net.Http", "ResponseHeadersStop") => new[] { "statusCode" },
            ("System.Net.Http", "RequestHeadersStop" or "RequestContentStart" or "ResponseHeadersStart") => Array.Empty<string>(),
            _ => null,
        };
        if (fields == null) return;
        lock (_gate)
        {
            if (_disposed) return;
            _lastNetworkEvent = ev.EventName ?? "unknown";
            var data = new StringBuilder();
            foreach (var name in fields)
            {
                var index = ev.PayloadNames?.IndexOf(name) ?? -1;
                if (index < 0 || ev.Payload == null) continue;
                var value = Convert.ToString(ev.Payload[index], CultureInfo.InvariantCulture) ?? "";
                data.Append(' ').Append(name).Append('=').Append(OneLine(value));
                if (name == "address") data.Append(" peer=").Append(HttpDiagnosticText.SocketPeer(value));
            }
            Info($"网络阶段 source={ev.EventSource.Name} event={ev.EventName} activity={ev.ActivityId} {data}");
        }
    }

    public void Dispose()
    {
        _registration.Dispose();
        lock (_gate) _disposed = true;
        Current.Value = _previous;
    }

    sealed class NetworkListener : EventListener
    {
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name is "System.Net.Http" or "System.Net.Sockets" or "System.Net.NameResolution" or "System.Net.Security")
                EnableEvents(source, EventLevel.Informational, EventKeywords.None);
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            try { Current.Value?.NetworkEvent(eventData); }
            catch { /* 运行时事件变化或记录失败，均不能干扰网络请求。 */ }
        }
    }
}
