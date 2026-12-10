using System;

namespace SpritePipeline.Core.Gen;

/// <summary>
/// 变体资产登记表的一行。VariantId 形如 "scr_&lt;screenId&gt;/&lt;contentId&gt;/&lt;taskId&gt;/v0.png";
/// RelPath 是资产根（&lt;uiSplitRoot&gt;/.gen/assets）相对的物理文件路径。
/// 物理字节仍归 AssetStore 管(落 assets 文件夹),这里只登记元数据(媒体大类/字节数/创建时间)。
/// ui-split 只产图片——视频媒体元数据（VariantMediaMeta）随视频通道裁掉。
/// </summary>
public sealed class VariantEntry
{
    public string VariantId { get; set; } = "";
    public string ScreenId { get; set; } = "";
    public string RelPath { get; set; } = "";
    /// <summary>媒体大类:"images"。</summary>
    public string Media { get; set; } = "";
    public long Bytes { get; set; }
    public DateTime CreatedAt { get; set; }
}
