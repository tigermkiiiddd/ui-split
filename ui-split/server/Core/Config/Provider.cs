using System.Collections.Generic;

namespace SpritePipeline.Core.Config;

/// <summary>
/// Provider = 端点 + 凭证的非秘密定义(从 config/providers.json 反序列化)。
/// 含 baseUrl 但不含 key 本身;key 在 .env 里,keyEnvVar 指向 .env 中的变量名。
/// 模型挂在 Provider 下,可混挂生图/视频/文本模型;模型全局引用 = providerId + modelId 二元组。
/// </summary>
public sealed class Provider
{
    public string ProviderId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    /// <summary>可选:大体积请求(如米醋 4K)走的 slb 接入点;空 = 一律走 BaseUrl。</summary>
    public string SlbBaseUrl { get; set; } = "";
    public string KeyEnvVar { get; set; } = "";
    /// <summary>可选:该 provider 的 HTTP/HTTPS 代理地址(如 "http://127.0.0.1:&lt;port&gt;")。
    /// 空或未设 = 直连。后端独立进程不继承系统代理;境外端点(runapi.co / runninghub / openai 等)
    /// 需显式配代理才连得上。本地端点(ComfyUI 127.0.0.1)不配。</summary>
    public string Proxy { get; set; } = "";
    /// <summary>可选:随该 provider 每个请求发送的非秘密自定义头(如 opencode Go 网关要求的
    /// x-opencode-session 会话路由标识)。key 只存 .env,这里不允许放凭证。</summary>
    public Dictionary<string, string>? ExtraHeaders { get; set; }
    public ProviderModel[] Models { get; set; } = System.Array.Empty<ProviderModel>();
}
