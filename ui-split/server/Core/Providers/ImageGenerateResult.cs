namespace SpritePipeline.Core.Providers;

/// <summary>统一生成响应。Count 张图 + 可选履历字段(seed 等)。</summary>
public sealed class ImageGenerateResult
{
    /// <summary>生成的图片字节(PNG)。长度 == request.Count。</summary>
    public byte[][] Images { get; set; } = System.Array.Empty<byte[]>();
    public int? Seed { get; set; }
    public string? RawProviderResponse { get; set; }   // 调试用,不含 secret
}
