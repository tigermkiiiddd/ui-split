using System.Threading;
using System.Threading.Tasks;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// 后端宿主提供的参考图预处理能力。Core 只依赖接口，不依赖具体图像库。
/// 实现必须保持宽高比，不补边，并返回不超过 maxBytes 的新图片字节。
/// </summary>
public interface IReferenceImagePreprocessor
{
    Task<byte[]> ResizeToFitAsync(byte[] source, long maxBytes, CancellationToken ct = default);
}
