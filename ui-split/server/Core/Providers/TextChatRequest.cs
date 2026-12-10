using System.Collections.Generic;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// 一次文本/视觉 chat 请求。Action 让 Provider 可据此调参(如 temperature),
/// Mock 也据此产出确定性结果。
/// </summary>
public sealed class TextChatRequest
{
    /// <summary>"optimize" / "storyboard" / "describe"。</summary>
    public string Action { get; set; } = "";
    public string SystemPrompt { get; set; } = "";
    public string UserText { get; set; } = "";
    /// <summary>
    /// describe 用的单张参考图(向后兼容)。多图润色场景请改用 <see cref="Images"/>;
    /// Provider 发送时会把 Image 与 Images 合并成一串 image_url。
    /// </summary>
    public byte[]? Image { get; set; }
    /// <summary>Image 的扩展名("png"/"jpg"...),组 data URL 的 mime 用。</summary>
    public string ImageExt { get; set; } = "png";
    /// <summary>
    /// 多张参考图(润色附图用)。为 null/空时仅看 Image;非空时与 Image 合并发送。
    /// </summary>
    public IReadOnlyList<ImageInput>? Images { get; set; }
    /// <summary>模型 id(来自 providers.json 非秘密配置)。</summary>
    public string Model { get; set; } = "";
}

/// <summary>一张待发给视觉模型的图:字节 + 扩展名(组 data URL mime)。</summary>
public readonly record struct ImageInput(byte[] Bytes, string Ext);
