namespace SpritePipeline.Core.Config;

/// <summary>
/// 模型级参考图传输能力。只描述供应商接口，不改变图片字节。
/// Base64 阈值决定何时内联；越界且支持上传时，整组改走供应商上传 URL。
/// </summary>
public sealed class ReferenceImageTransportCapabilities
{
    public bool SupportsBase64 { get; set; }
    public bool SupportsUpload { get; set; }
    /// <summary>允许内联 Base64 的最多参考图数。</summary>
    public int Base64MaxRefs { get; set; }
    /// <summary>允许内联 Base64 的单张原始字节上限。</summary>
    public long Base64MaxBytesPerRef { get; set; }
    /// <summary>整组 data URI 的估算编码字节上限（含 MIME 前缀）。</summary>
    public long Base64MaxEncodedBytes { get; set; }
    /// <summary>模型接受的单张图片字节硬上限；0 = 供应商未声明。</summary>
    public long MaxBytesPerRef { get; set; }
    /// <summary>超过 MaxBytesPerRef 时是否先保持宽高比缩小，再进行传输策略选择。</summary>
    public bool ResizeOversized { get; set; }
}
