namespace SpritePipeline.Core.Providers;

using SpritePipeline.Core.Media;

/// <summary>统一生成请求。Provider 各自翻译成自己的 HTTP 请求。</summary>
public sealed class ImageGenerateRequest
{
    public string Prompt { get; set; } = "";
    /// <summary>参考图(0..N)。每个是图片字节(PNG)。Provider 自己决定怎么传(base64/URL/multipart)。</summary>
    public byte[][] Refs { get; set; } = System.Array.Empty<byte[]>();
    /// <summary>提交瞬间冻结的图层条件（mask / guidance），从参考节点的 layerDoc 读；Provider 无承载时由提交服务拒绝。</summary>
    public Media.LayerSubmissionSet Layers { get; set; } = Media.LayerSubmissionSet.Empty;
    public string Model { get; set; } = "";
    public string Aspect { get; set; } = "1:1";       // "1:1"/"3:4"/...
    /// <summary>分辨率档位/尺寸。Seedream 用 "2K"/"4K",OpenAI 用 "1024x1024"。空则 Provider 默认。</summary>
    public string Size { get; set; } = "";
    /// <summary>显式像素宽(覆盖 Size 档位)。Provider 支持 explicit size 时优先用(如 Atlas 编辑模式匹配原图尺寸)。</summary>
    public int? Width { get; set; }
    /// <summary>显式像素高。同 Width。</summary>
    public int? Height { get; set; }
    public int Count { get; set; } = 1;                 // 默认 1 张(用户拍板)
    /// <summary>种子全域 int32 口径(0..2147483647,Atlas 等云端厂商 seed 字段即 int32 上限)。null=厂商默认。</summary>
    public int? Seed { get; set; }
    /// <summary>额外参数(各 Provider 特有)。Key 由 Provider 解释。</summary>
    public System.Collections.Generic.Dictionary<string, string> Extra { get; set; } = new();
}
