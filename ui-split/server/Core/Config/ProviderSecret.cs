namespace SpritePipeline.Core.Config;

/// <summary>
/// 从 .env 取出的 API key 运行期对象。永不序列化、永不进前端/履历/日志。
/// </summary>
public sealed class ProviderSecret
{
    public ProviderSecret(string providerId, string apiKey)
    {
        ProviderId = providerId;
        ApiKey = apiKey;
    }
    public string ProviderId { get; }
    public string ApiKey { get; }
}
