using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// 文本/视觉 LLM Provider 统一接口。第三种生命周期:同步请求响应(无任务提交、无轮询),
/// 别硬套 IImageProvider/IVideoProvider。支撑提示词辅助(优化/分镜/反推/生成)。
/// </summary>
public interface ITextProvider
{
    /// <summary>协议适配器标识,如 "openai_chat"/"mock_text"。</summary>
    string Adapter { get; }

    /// <summary>按 Provider(baseUrl)+ 当前 Model(capabilities.vision 等)+ secret(从 .env 取)执行一次 chat 补全,返回模型输出文本。</summary>
    Task<string> ChatAsync(
        TextChatRequest request,
        Provider provider,
        ProviderModel model,
        ProviderSecret secret,
        CancellationToken ct = default);
}
