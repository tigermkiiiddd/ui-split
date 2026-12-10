using System;
using System.Net.Http;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// 按显式配置创建 HttpMessageHandler。空值直连；只有 "env" 才读代理环境变量。
/// 不隐式继承浏览器/系统代理，也不因诊断日志改变代理选择。
/// 本地端点（ComfyUI 127.0.0.1）不配 proxy 字段 = 直连。
/// </summary>
internal static class HttpProxyHandlerFactory
{
    /// <summary>全局默认构造（无 provider 上下文）：直连。</summary>
    public static HttpMessageHandler CreateHandler()
    {
        return CreateHandler(proxyUrl: null);
    }

    /// <summary>按 provider 的 Proxy 字段创建。
    /// proxyUrl 取值："env" = 读 HTTPS_PROXY/HTTP_PROXY 环境变量；
    /// "http://..." = 直接用该地址；空/null = 直连。</summary>
    public static HttpMessageHandler CreateHandler(string? proxyUrl)
    {
        var url = ResolveProxyUrl(proxyUrl);
        if (string.IsNullOrWhiteSpace(url))
            return DirectHandler();

        try
        {
            var handler = new HttpClientHandler
            {
                Proxy = new System.Net.WebProxy(url),
                UseProxy = true,
            };
            PipeLog.Info("HttpProxy", $"HttpClient 走代理 endpoint={HttpDiagnosticText.Endpoint(url)} source={(proxyUrl == "env" ? "env" : "explicit")}");
            return handler;
        }
        catch (Exception ex)
        {
            PipeLog.Warn("HttpProxy", $"代理配置失败 endpoint={HttpDiagnosticText.Endpoint(url)}，回退直连: type={ex.GetType().Name} hresult=0x{ex.HResult:X8}");
            return DirectHandler();
        }
    }

    /// <summary>直连必须显式禁代理：HttpClientHandler 默认 UseProxy=true 会拾取 Windows 系统代理，
    /// 把发往 127.0.0.1 本地端点（llama.cpp/ComfyUI）的请求劫持给代理，代理回 502 空响应体。</summary>
    static HttpClientHandler DirectHandler() => new() { UseProxy = false };

    /// <summary>"env" → 环境变量；URL 原样；空 → 空。</summary>
    static string? ResolveProxyUrl(string? proxyUrl)
    {
        if (string.IsNullOrWhiteSpace(proxyUrl)) return null;
        if (proxyUrl == "env")
        {
            return Environment.GetEnvironmentVariable("HTTPS_PROXY")
                   ?? Environment.GetEnvironmentVariable("HTTP_PROXY")
                   ?? Environment.GetEnvironmentVariable("https_proxy")
                   ?? Environment.GetEnvironmentVariable("http_proxy");
        }
        return proxyUrl;
    }
}
