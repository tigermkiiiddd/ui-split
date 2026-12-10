using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// 图片 Provider 统一接口。核心只认这个,各厂商实现各自翻译请求/响应。
/// </summary>
public interface IImageProvider
{
    /// <summary>协议适配器标识,如 "openai_image"/"seedream"/"mock"。</summary>
    string Adapter { get; }

    /// <summary>按 Provider(baseUrl)+ 当前 Model(adapter/capabilities)+ secret(从 .env 取)执行生成。</summary>
    Task<ImageGenerateResult> GenerateAsync(
        ImageGenerateRequest request,
        Provider provider,
        ProviderModel model,
        ProviderSecret secret,
        CancellationToken ct = default);
}
