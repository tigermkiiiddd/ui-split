using System;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// 测试用 Provider。不需要 key,返回一张写有提示词的简单 PNG(纯色 + 文字渲染省略,
/// 先返回 1x1 像素 PNG 字节,足够打通链路)。延迟 500ms 模拟网络。
/// </summary>
public sealed class MockImageProvider : IImageProvider, IKeylessProvider
{
    public string Adapter => "mock";

    // 1x1 透明 PNG 的字节(固定常量)。
    static readonly byte[] OnePxPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    public async Task<ImageGenerateResult> GenerateAsync(
        ImageGenerateRequest request,
        Provider provider,
        ProviderModel model,
        ProviderSecret secret,
        CancellationToken ct = default)
    {
        await Task.Delay(500, ct);
        var images = new byte[request.Count][];
        for (var i = 0; i < request.Count; i++)
            images[i] = OnePxPng;
        return new ImageGenerateResult
        {
            Images = images,
            Seed = request.Seed ?? 42,
            RawProviderResponse = $"{{\"mock\":true,\"prompt\":\"{request.Prompt}\"}}",
        };
    }
}
